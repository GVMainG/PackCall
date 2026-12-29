using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Campaigns")]
public sealed class CampaignCancelTests
{
    private readonly FakeCampaignRepository _campaigns;
    private readonly FakeDeliveryRepository _deliveries = new();
    private readonly FakeContactRepository _contacts = new();
    private readonly CampaignService _service;

    public CampaignCancelTests()
    {
        _campaigns = new FakeCampaignRepository(_deliveries, _contacts);
        _service = new CampaignService(_campaigns, _deliveries, _contacts, TestCatalog.WithEmail("EmailMockAgnostic"));
        _contacts.Items.Add(Contact.Create([(ContactChannel.Email, "cancel@example.com")], DateTime.UtcNow));
    }

    [Fact]
    public async Task CancelWinningRaceDeletesCampaignAndFailsCreation()
    {
        var publishGate = new TaskCompletionSource();
        var publishStarted = new TaskCompletionSource();
        Guid captured = default;
        _campaigns.OnCreateSnapshot = (campaign, _, _) => captured = campaign.Id;
        _campaigns.BeforePublishDraft = async () => { publishStarted.TrySetResult(); await publishGate.Task; };

        var createTask = _service.CreateCampaignAsync("Отмена", "Текст", null, [ContactChannel.Email], CancellationToken.None);
        await publishStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Публикация ещё не подтверждена: CAS фейка всё ещё считает кампанию формируемой.
        Assert.NotNull(await _service.GetCampaignAsync(captured, CancellationToken.None));

        await _service.CancelFormingAsync(captured, CancellationToken.None);
        publishGate.SetResult();

        await Assert.ThrowsAsync<CampaignFormationException>(() => createTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(await _service.GetCampaignAsync(captured, CancellationToken.None));
        Assert.Empty(_deliveries.Items);
    }

    [Fact]
    public async Task CancelLosingRaceKeepsReadyDraft()
    {
        var campaign = await _service.CreateCampaignAsync("Отмена", "Текст", null, [ContactChannel.Email], CancellationToken.None);
        Assert.Equal(CampaignStatus.Draft, campaign.Status);

        await Assert.ThrowsAsync<DomainException>(() => _service.CancelFormingAsync(campaign.Id, CancellationToken.None));
        var stored = await _service.GetCampaignAsync(campaign.Id, CancellationToken.None);
        Assert.Equal(CampaignStatus.Draft, stored!.Status);
        Assert.Single(_deliveries.Items);
    }

    [Fact]
    public async Task CancelMissingCampaignThrowsKeyNotFound() =>
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.CancelFormingAsync(Guid.NewGuid(), CancellationToken.None));
}
