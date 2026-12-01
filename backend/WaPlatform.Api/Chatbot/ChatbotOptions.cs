namespace WaPlatform.Api.Chatbot;

/// <summary>
/// The hospital AI chatbot (D:\chatbot) that answers incoming WhatsApp messages. Off unless
/// Chatbot:Enabled is true. The secret never goes in appsettings.json: use appsettings.Local.json
/// locally and Chatbot__Secret in production.
/// </summary>
public class ChatbotOptions
{
    public bool Enabled { get; set; }

    /// <summary>The chatbot's WhatsApp endpoint, e.g. http://chatbot:8000/api/channels/whatsapp.</summary>
    public string? Url { get; set; }

    /// <summary>Shared secret sent as X-Chatbot-Secret; must equal the chatbot's WHATSAPP_RELAY_SECRET.</summary>
    public string? Secret { get; set; }

    /// <summary>
    /// While testing: only these numbers (digits, e.g. 962791234567) get bot replies.
    /// Kept out of git (the repo is public): Chatbot__TestPhones__0=... in app.env.
    /// </summary>
    public string[] TestPhones { get; set; } = [];

    /// <summary>
    /// True = answer only TestPhones, and nobody if the list is empty (so a forgotten list never
    /// turns the bot on for every patient). Set false in appsettings.json to go live.
    /// </summary>
    public bool OnlyTestPhones { get; set; } = true;

    /// <summary>The bot stays quiet for this long after a staff member replied by hand.</summary>
    public int HumanTakeoverMinutes { get; set; } = 30;

    /// <summary>Messages older than this when their turn comes (e.g. after downtime) get no bot reply.</summary>
    public int MaxAgeMinutes { get; set; } = 10;

    public int TimeoutSeconds { get; set; } = 60;
}
