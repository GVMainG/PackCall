namespace PackCall.Core.Subscriptions;

/// <summary>Хранит состояние подтверждения одного чата Telegram без открытого кода.</summary>
public sealed class TelegramRegistrationSession
{
    private TelegramRegistrationSession() { }

    public Guid Id { get; private set; }
    public long BotId { get; private set; }
    public long ChatId { get; private set; }
    public string? Email { get; private set; }
    public byte[]? CodeSalt { get; private set; }
    public DateTime? CodeExpiresAt { get; private set; }
    public int CodeAttempts { get; private set; }
    public DateTime? CodeSentAt { get; private set; }
    public Guid? ContactId { get; private set; }
    public DateTime? ConfirmedAt { get; private set; }
    public DateTime? UnsubscribedAt { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    public static TelegramRegistrationSession Create(long botId, long chatId) => new()
    {
        Id = Guid.NewGuid(), BotId = botId, ChatId = chatId, CodeAttempts = 0
    };

    public void SetEmail(string email, byte[] salt, DateTime expiresAt, DateTime now)
    {
        Email = email;
        CodeSalt = salt;
        CodeExpiresAt = expiresAt;
        CodeAttempts = 0;
        CodeSentAt = null;
        UpdatedAt = now;
    }

    public void MarkCodeSent(DateTime now)
    {
        CodeSentAt = now;
        UpdatedAt = now;
    }

    public void RegisterFailedAttempt(DateTime now)
    {
        CodeAttempts++;
        UpdatedAt = now;
    }

    public void Confirm(Guid contactId, DateTime now)
    {
        ContactId = contactId;
        ConfirmedAt = now;
        UnsubscribedAt = null;
        UpdatedAt = now;
    }
}
