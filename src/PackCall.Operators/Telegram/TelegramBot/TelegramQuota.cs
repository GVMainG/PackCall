using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

public sealed class TelegramQuota(ISendQuotaStore store, long quotaId, TimeSpan interval) : ITelegramQuota
{
    public Task WaitForPermitAsync(CancellationToken ct) => store.WaitForPermitAsync(quotaId, interval, ct);

    public Task PauseAsync(TimeSpan retryAfter, CancellationToken ct) => store.PauseAsync(quotaId, retryAfter, ct);
}
