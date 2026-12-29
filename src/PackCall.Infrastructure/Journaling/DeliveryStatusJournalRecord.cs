using PackCall.Core.Entities;
using PackCall.Core.Journaling;

namespace PackCall.Infrastructure.Journaling;

/// <summary>
/// Хранит запись журнала о смене статуса доставки: прежний и новый статусы, воркер, момент и результат оператора.
/// </summary>
internal sealed class DeliveryStatusJournalRecord
{
    private DeliveryStatusJournalRecord()
    {
    }

    public long Id { get; private set; }
    public Guid CampaignId { get; private set; }
    public Guid DeliveryId { get; private set; }
    public DeliveryStatus PreviousStatus { get; private set; }
    public DeliveryStatus NewStatus { get; private set; }
    public string? WorkerId { get; private set; }
    public DateTime OccurredAt { get; private set; }
    public string? OperatorResult { get; private set; }

    /// <summary>Номер перехода доставки; null у записей до введения нумерации.</summary>
    public int? TransitionNo { get; private set; }

    /// <summary>Номер попытки, к которой относится запись; null у записей без попытки.</summary>
    public int? AttemptNo { get; private set; }

    /// <summary>Создаёт запись журнала из доменной записи о смене статуса.</summary>
    public static DeliveryStatusJournalRecord FromEntry(StatusChangeEntry entry)
    {
        return new DeliveryStatusJournalRecord
        {
            CampaignId = entry.CampaignId,
            DeliveryId = entry.DeliveryId,
            PreviousStatus = entry.PreviousStatus,
            NewStatus = entry.NewStatus,
            WorkerId = entry.WorkerId,
            OccurredAt = entry.OccurredAt,
            OperatorResult = entry.OperatorResult,
            TransitionNo = entry.TransitionNo,
            AttemptNo = entry.AttemptNo
        };
    }
}
