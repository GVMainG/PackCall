using PackCall.Core.Entities;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Campaigns")]
public sealed class CampaignStatusTransitionTests
{
    [Theory]
    [Trait("Module", "Deliveries")]
    [InlineData(CampaignStatus.Draft, CampaignStatus.Forming, CampaignStatus.InProgress)]
    [InlineData(CampaignStatus.Forming, CampaignStatus.Draft)]
    [InlineData(CampaignStatus.InProgress, CampaignStatus.Completed, CampaignStatus.Paused)]
    [InlineData(CampaignStatus.Paused, CampaignStatus.InProgress)]
    [InlineData(CampaignStatus.Completed)]
    [InlineData(CampaignStatus.Failed)]
    [InlineData((CampaignStatus)99)]
    [InlineData((CampaignStatus)999)]
    public void TransitionMatrixMatchesDomainContract(CampaignStatus from, params CampaignStatus[] expectedTargets)
    {
        Assert.Equal(expectedTargets, CampaignStatusTransitions.GetAllowedTargets(from).ToArray());

        foreach (var to in Enum.GetValues<CampaignStatus>().Append((CampaignStatus)99).Append((CampaignStatus)999))
            Assert.Equal(expectedTargets.Contains(to), CampaignStatusTransitions.CanTransition(from, to));
    }
}
