namespace PackCall.Operators;

// Необязательная асинхронная подготовка модуля перед первым захватом; keyed singleton по OperatorKey пары.
public interface IWorkerOperatorInitializer
{
    Task PrepareAsync(CancellationToken ct);
}
