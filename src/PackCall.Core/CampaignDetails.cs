using PackCall.Core.Entities;

namespace PackCall.Core;

/// <summary>Содержит кампанию со статистикой доставок и итогами формирования по контактам и каналам.</summary>
public sealed record CampaignDetails(Campaign Campaign, DeliveryStatusCounts Deliveries,
    long SelectedContactCount, IReadOnlyList<string> Channels, long PlannedReachCount)
{
    public long? SkippedDeliveryCount => Campaign.Status == CampaignStatus.Forming
        ? null
        : SelectedContactCount * Channels.Count - Deliveries.Total;
}
