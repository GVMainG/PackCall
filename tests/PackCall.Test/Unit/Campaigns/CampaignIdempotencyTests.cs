using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Campaigns")]
public sealed class CampaignIdempotencyTests
{
    private readonly FakeCampaignRepository _campaigns;
    private readonly FakeDeliveryRepository _deliveries = new();
    private readonly FakeContactRepository _contacts = new();
    private readonly CampaignService _service;

    public CampaignIdempotencyTests()
    {
        _campaigns = new FakeCampaignRepository(_deliveries, _contacts);
        _service = new CampaignService(_campaigns, _deliveries, _contacts, TestCatalog.WithEmail("EmailMockAgnostic"));
        _contacts.Items.Add(Contact.Create([(ContactChannel.Email, "first@example.com")], DateTime.UtcNow));
        _contacts.Items.Add(Contact.Create([(ContactChannel.Email, "second@example.com")], DateTime.UtcNow));
    }

    private Task<Campaign> CreateAsync(string? key, string text = "Текст", Guid[]? ids = null) =>
        _service.CreateCampaignAsync("Кампания", text, ids, [ContactChannel.Email], CancellationToken.None, null, key);

    [Fact]
    public async Task ReplayOfSameRequestReturnsSameCampaign()
    {
        var first = await CreateAsync("key-1");
        var second = await CreateAsync("key-1");
        Assert.Equal(first.Id, second.Id);
        Assert.Single((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
        Assert.Equal(2, _deliveries.Items.Count);
    }

    [Fact]
    public async Task ChangedRequestWithSameKeyConflicts()
    {
        await CreateAsync("key-1");
        await Assert.ThrowsAsync<CampaignIdempotencyConflictException>(() => CreateAsync("key-1", text: "Другой текст"));
        await Assert.ThrowsAsync<CampaignIdempotencyConflictException>(
            () => _service.CreateCampaignAsync("Другое имя", "Текст", null, [ContactChannel.Email], CancellationToken.None, null, "key-1"));
        await Assert.ThrowsAsync<CampaignIdempotencyConflictException>(
            () => _service.CreateCampaignAsync("Кампания", "Текст", [_contacts.Items[0].Id], [ContactChannel.Email], CancellationToken.None, null, "key-1"));
        Assert.Single((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task ReorderedIdsAndChannelsKeepFingerprint()
    {
        _deliveries.OnFormSnapshotDeliveries = (_, _) => Task.FromResult(0);
        var ids = _contacts.Items.Select(contact => contact.Id).ToArray();
        var first = await _service.CreateCampaignAsync("Кампания", "Текст", ids, ["telegram", "email"], CancellationToken.None, null, "key-1");
        var second = await _service.CreateCampaignAsync("Кампания", "Текст", ids.Reverse().ToArray(), ["email", "telegram"], CancellationToken.None, null, "key-1");
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task LegacyFingerprintReplaysWithReorderedExplicitSelection()
    {
        Guid firstId = new("00000000-0000-0000-0000-000000000001");
        Guid secondId = new("00000000-0000-0000-0000-000000000002");
        var catalog = new TestCatalog(new OperatorRoute("email", "mail", true), new OperatorRoute("telegram", "bot", true));
        var service = new CampaignService(_campaigns, _deliveries, _contacts, catalog);
        var existing = Campaign.Create("Кампания", "Текст");
        var legacy = $"Кампания\nТекст\n{firstId},{secondId}\nemail,telegram\nemail=mail,telegram=bot";
        existing.AttachIdempotency("legacy", Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(legacy))));
        await _campaigns.Create(existing, CancellationToken.None);

        var replay = await service.CreateCampaignAsync(existing.Name, existing.MessageText,
            [secondId, firstId], ["telegram", "email"], CancellationToken.None,
            [("telegram", "bot"), ("email", "mail")], "legacy");

        Assert.Equal(existing.Id, replay.Id);
    }

    [Fact]
    public async Task WithoutKeyEachRequestCreatesNewCampaign()
    {
        var first = await CreateAsync(null);
        var second = await CreateAsync(null);
        Assert.NotEqual(first.Id, second.Id);
    }

    // #178 (3.1.4): перенос перевода строки между именем и текстом не должен совпадать с исходным запросом.
    [Fact]
    public async Task NewlineShiftBetweenNameAndTextConflicts()
    {
        var first = await _service.CreateCampaignAsync("A", "B\nC", null, [ContactChannel.Email], CancellationToken.None, null, "key-1");
        await Assert.ThrowsAsync<CampaignIdempotencyConflictException>(() =>
            _service.CreateCampaignAsync("A\nB", "C", null, [ContactChannel.Email], CancellationToken.None, null, "key-1"));
        var replay = await _service.CreateCampaignAsync("A", "B\nC", null, [ContactChannel.Email], CancellationToken.None, null, "key-1");
        Assert.Equal(first.Id, replay.Id);
        Assert.Single((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task ReplayDuringFormingReturnsSameIdAndFormingStatus()
    {
        var gate = new TaskCompletionSource();
        var created = new TaskCompletionSource();
        _campaigns.AfterCreate = () => created.TrySetResult();
        _deliveries.OnFormSnapshotDeliveries = async (_, _) => { await gate.Task; return 0; };

        var firstTask = CreateAsync("key-1");
        await created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replay = await CreateAsync("key-1");
        Assert.Equal(CampaignStatus.Forming, replay.Status);

        gate.SetResult();
        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(first.Id, replay.Id);
        Assert.Equal(CampaignStatus.Draft, first.Status);
    }
}
