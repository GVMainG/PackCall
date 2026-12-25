namespace PackCall.Operators;

/// <summary>
/// Определяет необязательную асинхронную подготовку модуля перед первым захватом доставок, регистрируемую как keyed singleton по OperatorKey пары.
/// </summary>
public interface IWorkerOperatorInitializer
{
    Task PrepareAsync(CancellationToken ct);
}
