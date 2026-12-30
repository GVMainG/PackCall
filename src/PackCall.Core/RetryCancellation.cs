using PackCall.Core.Entities;

namespace PackCall.Core;

public sealed record RetryCancellation(Guid CampaignId, Guid DeliveryId, DeliveryStatus PreviousStatus,
    DeliveryStatus Status, Guid ConfirmedByDeliveryId, DateTime CompletedAt, int TransitionNo, int AttemptNo);
