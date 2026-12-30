namespace PackCall.Core.Sending;

/// <summary>Общее хранилище квоты отправки с числовым ключом и интервалом между слотами.</summary>
public interface ISendQuotaStore
{
    Task BindRouteAsync(OperatorKey route, long quotaId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Ожидает разрешения на отправку в рамках квоты с заданным интервалом между слотами.</summary>
    Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct);
    /// <summary>Откладывает следующий слот квоты на заданное время после ограничения частоты.</summary>
    Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct);
}
