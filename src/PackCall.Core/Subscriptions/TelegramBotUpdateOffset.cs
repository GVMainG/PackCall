namespace PackCall.Core.Subscriptions;

/// <summary>Сохраняет последнее обработанное смещение Bot API для одного бота.</summary>
public sealed class TelegramBotUpdateOffset
{
    public long BotId { get; set; }
    public long LastUpdateId { get; set; }
    public DateTime UpdatedAt { get; set; }
}