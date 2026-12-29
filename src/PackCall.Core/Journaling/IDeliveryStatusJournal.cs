namespace PackCall.Core.Journaling;

/// <summary>
/// Журнал смены статусов доставок.
/// </summary>
public interface IDeliveryStatusJournal
{
    /// <summary>Добавляет запись о смене статуса доставки в журнал.</summary>
    Task AppendAsync(StatusChangeEntry entry, CancellationToken ct);

    /// <summary>Дописывает фактические переходы одним пакетом после сохранения результата.</summary>
    Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct);
}
