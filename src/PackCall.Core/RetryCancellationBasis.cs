namespace PackCall.Core;

public sealed record RetryCancellationBasis(Guid DeliveryId, Guid? CampaignId, int DeliveryCount);
