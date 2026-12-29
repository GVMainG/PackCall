using PackCall.Core.Entities;

namespace PackCall.Core.Repositorys;

/// <summary>Результат записи позднего успеха: обновлённая доставка и её прежний статус.</summary>
public sealed record LateSuccessResult(
    Guid DeliveryId,
    Guid CampaignId,
    DeliveryStatus PreviousStatus,
    int TransitionCount,
    DateTime UpdatedAt,
    DateTime? CompletedAt);
