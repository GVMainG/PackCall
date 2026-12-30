using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Предоставляет разрешения на отправку и паузы квоты конкретного бота через общее хранилище.</summary>
public sealed class TelegramQuota(ISendQuotaStore store, long quotaId, TimeSpan interval) : ITelegramQuota
{
    /// <inheritdoc/>
    public async Task WaitForPermitAsync(CancellationToken ct)
    {
        await store.BindRouteAsync(TelegramBotModule.RouteKey, quotaId, ct);
        await store.WaitForPermitAsync(quotaId, interval, ct);
    }

    /// <inheritdoc/>
    public Task PauseAsync(TimeSpan retryAfter, CancellationToken ct) => store.PauseAsync(quotaId, retryAfter, ct);
}
