using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using WaPlatform.Api;
using WaPlatform.Api.Auth;
using WaPlatform.Api.Data;
using WaPlatform.Api.Services;
using WaPlatform.Api.WhatsApp;

var isCli = Cli.IsCommand(args);
var builder = WebApplication.CreateBuilder(isCli ? [] : args);

// Local secrets (git-ignored). Environment variables are re-added after it so they still win in production.
builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

builder.Services.AddSingleton<WorkerStartDelay>();
builder.Services.AddSingleton<WebhookWakeup>();
builder.Services.AddSingleton<SendWakeup>();
builder.Services.AddSingleton<ChangeFeed>();
builder.Services.AddSingleton<LiveUpdatesInterceptor>();
builder.Services.AddDbContext<AppDbContext>((sp, o) => o
    .UseSqlServer(builder.Configuration.GetConnectionString("Default"))
    .AddInterceptors(sp.GetRequiredService<LiveUpdatesInterceptor>()));
builder.Services.AddDataProtection().SetApplicationName("WaPlatform").PersistKeysToDbContext<AppDbContext>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuditService>();
builder.Services.AddAppAuth(builder.Configuration, builder.Environment);
builder.Services.AddControllers();
builder.Services.Configure<WhatsAppOptions>(builder.Configuration.GetSection("WhatsApp"));
builder.Services.AddHttpClient<WhatsAppClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<MessageService>();
builder.Services.AddScoped<TemplateSyncService>();
builder.Services.Configure<WaPlatform.Api.Chatbot.ChatbotOptions>(builder.Configuration.GetSection("Chatbot"));
builder.Services.AddSingleton<WaPlatform.Api.Chatbot.ChatbotQueue>();
builder.Services.AddHttpClient(WaPlatform.Api.Chatbot.ChatbotRelay.HttpClientName);
if (!isCli)
{
    builder.Services.AddHostedService<SendWorker>();
    builder.Services.AddHostedService<WebhookProcessor>();
    builder.Services.AddHostedService<WaPlatform.Api.Chatbot.ChatbotRelay>();
    builder.Services.AddHostedService<MaintenanceService>();
}

// /api/v1 (other hospital systems) authenticates with X-Api-Key instead of the session cookie.
builder.Services.AddAuthentication()
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, null);
builder.Services.AddRateLimiter(o => o.AddPolicy(ApiKeyHandler.SchemeName, ctx =>
    System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        ctx.Request.Headers[ApiKeyHandler.Header].ToString() is { Length: > 0 } key ? key : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1) })));

// The browser normally reaches the API through the Next.js server (same origin), but allow the
// frontend's origin directly as well, with cookies.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

var app = builder.Build();

if (isCli)
    return await Cli.RunAsync(app.Services, args);

// On the VPS the database is only reachable from inside the server, so the pipeline can't run
// "migrate" itself: the new container applies pending migrations before it reports ready, and
// the blue/green switch only happens once it has. Off unless Database:MigrateOnStartup is true.
if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
    if (pending.Count > 0)
    {
        app.Logger.LogInformation("Applying migrations: {Migrations}", string.Join(", ", pending));
        await db.Database.MigrateAsync();
    }
}

// The app runs behind the Next.js server / a reverse proxy; trust its X-Forwarded-* headers
// (loopback proxies only, by default) so audit logs record the real client IP.
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
});
app.UseTrustedProxyClientIp(builder.Configuration["Proxy:Secret"]);

// No HTTPS redirect or HSTS here: nginx on the VPS terminates TLS, redirects port 80 and sends HSTS.

var missingWhatsApp = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WhatsAppOptions>>().Value
    .MissingSettings().ToList();
if (missingWhatsApp.Count > 0)
    app.Logger.LogWarning("WhatsApp settings missing: {Missing}. Sending and/or webhooks will not work.",
        string.Join(", ", missingWhatsApp));

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseRequirePasswordChange();
app.UseAuthorization();

app.MapControllers();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
// Ready = the process is up and the database answers. The VPS deploy waits for this before it
// sends the new version any traffic.
app.MapGet("/api/health/ready", async (AppDbContext db, CancellationToken ct) =>
{
    try
    {
        return await db.Database.CanConnectAsync(ct)
            ? Results.Ok(new { status = "ready" })
            : Results.Json(new { status = "database unavailable" }, statusCode: 503);
    }
    catch (Exception) when (!ct.IsCancellationRequested)
    {
        return Results.Json(new { status = "database unavailable" }, statusCode: 503);
    }
}).AllowAnonymous();

// Template button target: https://<api>/chat (default number) or /chat/{number}, optional ?text=.
// Forwards to a WhatsApp chat; only ever to wa.me, so it can't be used as an open redirect.
app.MapGet("/chat/{number?}", (string? number, string? text, Microsoft.Extensions.Options.IOptionsMonitor<WhatsAppOptions> o) =>
{
    var digits = PhoneNumbers.Normalize(number ?? o.CurrentValue.ChatNumber, o.CurrentValue.DefaultCountryCode);
    if (digits is null) return Results.NotFound();
    var url = $"https://wa.me/{digits}";
    if (!string.IsNullOrWhiteSpace(text)) url += "?text=" + Uri.EscapeDataString(text.Length > 1000 ? text[..1000] : text);
    return Results.Redirect(url);
}).AllowAnonymous();

// Public pages required by Meta for the app (Privacy Policy URL, Terms of Service URL).
foreach (var page in new[] { "privacy", "terms" })
{
    var path = Path.Combine(app.Environment.ContentRootPath, "Legal", $"{page}.html");
    app.MapGet($"/{page}", () => Results.File(path, "text/html; charset=utf-8")).AllowAnonymous();
}

await app.RunAsync();
return 0;
