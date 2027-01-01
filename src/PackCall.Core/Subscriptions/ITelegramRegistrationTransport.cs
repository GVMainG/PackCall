namespace PackCall.Core.Subscriptions;

public interface ITelegramRegistrationTransport
{
    Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(Uri endpoint, long? offset, CancellationToken ct);
    Task SendMessageAsync(Uri endpoint, long chatId, string text, CancellationToken ct);
}