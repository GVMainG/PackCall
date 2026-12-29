namespace PackCall.Core.Journaling;

/// <summary>
/// Журнал смены статусов доставок.
/// </summary>
public interface IDeliveryStatusJournal
{
    /// <summary>Добавляет запись о смене статуса доставки в журнал.</summary>
    Task AppendAsync(StatusChangeEntry entry, CancellationToken ct);
}
