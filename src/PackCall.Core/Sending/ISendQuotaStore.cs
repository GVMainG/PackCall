namespace PackCall.Core.Sending;

/// <summary>Общее хранилище квоты отправки с числовым ключом и интервалом между слотами.</summary>
public interface ISendQuotaStore
{
    Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct);
    Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct);
}
