namespace PackCall.Core.Subscriptions;

public interface ITelegramRegistrationRepository
{
    Task<DateTime> GetUtcNowAsync(CancellationToken ct);
    Task<TelegramRegistrationSession> GetOrCreateSessionAsync(long botId, long chatId, CancellationToken ct);
    Task SaveSessionAsync(TelegramRegistrationSession session, CancellationToken ct);
    Task<TelegramContactLinkResult> ConfirmContactAsync(TelegramRegistrationSession session, DateTime now, CancellationToken ct);
    Task SetSubscriptionAsync(long botId, long chatId, bool subscribed, DateTime now, CancellationToken ct);
    Task<long?> GetLastUpdateIdAsync(long botId, CancellationToken ct);
    Task SaveLastUpdateIdAsync(long botId, long updateId, CancellationToken ct);
}
