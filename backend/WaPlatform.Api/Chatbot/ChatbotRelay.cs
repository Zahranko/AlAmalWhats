using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WaPlatform.Api.Data;
using WaPlatform.Api.Domain;
using WaPlatform.Api.Services;

namespace WaPlatform.Api.Chatbot;

/// <summary>An incoming message for the bot. Referral = Meta's click-to-WhatsApp ad info, when present.</summary>
public sealed record ChatbotItem(long MessageId, JsonNode? Referral);

/// <summary>
/// In-memory hand-off from WebhookProcessor to ChatbotRelay. Deliberately not persisted: a message
/// still waiting when the process stops gets no bot reply (staff still see it in the inbox), which is
/// better than a late answer after a restart.
/// </summary>
public sealed class ChatbotQueue
{
    private readonly Channel<ChatbotItem> channel = Channel.CreateBounded<ChatbotItem>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public void Enqueue(ChatbotItem item) => channel.Writer.TryWrite(item);
    public IAsyncEnumerable<ChatbotItem> ReadAllAsync(CancellationToken ct) => channel.Reader.ReadAllAsync(ct);
}

/// <summary>
/// Sends each incoming customer message to the AI chatbot and queues its answer as a reply
/// (source "bot"), one message at a time so a customer's messages are answered in order.
/// </summary>
public class ChatbotRelay(ChatbotQueue queue, IServiceScopeFactory scopes, IHttpClientFactory http,
    IOptionsMonitor<ChatbotOptions> options, ILogger<ChatbotRelay> log) : BackgroundService
{
    public const string HttpClientName = "chatbot";

    private sealed record BotReply(string? Reply);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var item in queue.ReadAllAsync(ct))
        {
            try { await HandleAsync(item, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Chatbot relay failed for message {Id}.", item.MessageId);
            }
        }
    }

    private async Task HandleAsync(ChatbotItem item, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.Enabled || string.IsNullOrWhiteSpace(o.Url) || string.IsNullOrWhiteSpace(o.Secret)) return;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messages = scope.ServiceProvider.GetRequiredService<MessageService>();

        var inbound = await db.Messages.Include(m => m.Customer)
            .FirstOrDefaultAsync(m => m.Id == item.MessageId && m.Direction == MessageDirections.In, ct);
        var customer = inbound?.Customer;
        if (inbound is null || customer is null || customer.OptedOut) return;
        if ((o.OnlyTestPhones || o.TestPhones.Length > 0) && !o.TestPhones.Contains(customer.Phone)) return;
        if (DateTime.UtcNow - inbound.CreatedAt > TimeSpan.FromMinutes(o.MaxAgeMinutes))
        {
            log.LogInformation("Chatbot skipped stale message {Id}.", inbound.Id);
            return;
        }

        // Human takeover: a staff member replied by hand recently, so the conversation is theirs.
        var since = DateTime.UtcNow.AddMinutes(-o.HumanTakeoverMinutes);
        if (await db.Messages.AnyAsync(m => m.CustomerId == customer.Id && m.Direction == MessageDirections.Out
                && m.Source == MessageSources.Reply && m.SentById != null && m.CreatedAt > since, ct))
            return;

        var client = http.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
        using var request = new HttpRequestMessage(HttpMethod.Post, o.Url)
        {
            Content = JsonContent.Create(new
            {
                messageId = inbound.WaMessageId,
                phone = customer.Phone,
                name = customer.Name == customer.Phone ? null : customer.Name,
                type = inbound.Type,
                text = inbound.Body,
                referral = item.Referral,
            }),
        };
        request.Headers.Add("X-Chatbot-Secret", o.Secret);

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            log.LogWarning("Chatbot answered {Status} for message {Id}.", (int)response.StatusCode, inbound.Id);
            return;
        }
        var reply = (await response.Content.ReadFromJsonAsync<BotReply>(ct))?.Reply;
        if (string.IsNullOrWhiteSpace(reply)) return;

        // Staff may have stepped in while the bot was thinking.
        if (await db.Messages.AnyAsync(m => m.CustomerId == customer.Id && m.Direction == MessageDirections.Out
                && m.Source == MessageSources.Reply && m.SentById != null && m.CreatedAt > inbound.CreatedAt, ct))
            return;

        var r = messages.QueueReply(customer, reply, null, null, MessageSources.Bot);
        if (r.Error is not null)
        {
            log.LogWarning("Chatbot reply to {Phone} not queued: {Error}", customer.Phone, r.Error);
            return;
        }
        await db.SaveChangesAsync(ct); // the interceptor wakes the sender and the inbox
    }
}
