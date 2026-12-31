namespace PackCall.Operators;

/// <summary>
/// Определяет необязательную асинхронную подготовку модуля перед первым захватом доставок, регистрируемую как keyed singleton по OperatorKey пары.
/// </summary>
public interface IWorkerOperatorInitializer
{
    /// <summary>Выполняет асинхронную подготовку модуля перед первым захватом доставок.</summary>
    Task PrepareAsync(CancellationToken ct);
}

public interface IBackgroundWorkerOperatorInitializer : IWorkerOperatorInitializer
{
    void ValidateConfiguration();
    Task<OperatorPreparationStatus> TryPrepareAsync(CancellationToken ct);
}

public enum OperatorPreparationStatus
{
    Ready,
    Retry,
    Rejected
}
