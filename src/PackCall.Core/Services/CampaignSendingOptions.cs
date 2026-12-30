namespace PackCall.Core.Services;

public sealed class CampaignSendingOptions
{
    public TimeSpan MaxSendingAge { get; set; } = TimeSpan.FromHours(2);
}
