using PackCall.Core.Entities;

namespace PackCall.Core;

/// <summary>Содержит кампанию со статистикой доставок и итогами формирования по контактам и каналам.</summary>
public sealed record CampaignDetails(Campaign Campaign, DeliveryStatusCounts Deliveries,
    long SelectedContactCount, IReadOnlyList<string> Channels, long PlannedReachCount, long ConfirmedReachCount = 0)
{
    public IReadOnlyList<CampaignRouteNotice> RouteNotices { get; init; } = [];
    public IReadOnlyList<RetryCancellationBasis> RetryCancellationBases { get; init; } = [];

    public long? SkippedDeliveryCount => Campaign.Status == CampaignStatus.Forming
        ? null
        : SelectedContactCount * Channels.Count - Deliveries.Total;

    public decimal DeliveryProgressPercent => Percent(
        Deliveries.Sent + Deliveries.Failed + Deliveries.Unknown + Deliveries.Cancelled, Deliveries.Total);

    public decimal ReachPercent => Percent(ConfirmedReachCount, PlannedReachCount);

    private static decimal Percent(long count, long total) => total == 0 ? 0 : 100m * count / total;
}
