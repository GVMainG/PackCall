using PackCall.Core.Entities;
using PackCall.Core.Services;
using PackCall.Core.Sending;

namespace PackCall.Core.Test;

// Парный захват и backfill маршрута на фейках: закрепление не подменяется, восстановление сохраняет оператора.
[Trait("Category", "Unit")]
[Trait("Module", "Deliveries")]
public class DeliveryOperatorRouteTests
{
    private const string LocalName = "EmailMockAgnostic";
    private const string HttpName = "EmailMockAgnosticHttp";

    [Fact]
    public async Task CaptureFiltersAllowedPairsAndLegacyNullByChannelKeyOwner()
    {
        var deliveries = new FakeDeliveryRepository();
        var campaigns = new FakeCampaignRepository(deliveries);
        var campaign = Campaign.Create("Кампания", "Текст");
        campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var local = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "local@example.com", DateTime.UtcNow, LocalName);
        var http = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "http@example.com", DateTime.UtcNow, HttpName);
        var legacy = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "legacy@example.com", DateTime.UtcNow);
        var unavailable = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "other@example.com", DateTime.UtcNow, "UnknownOperator");
        foreach (var delivery in new[] { local, http, legacy, unavailable })
            deliveries.Add(delivery);

        deliveries.Catalog = new TestCatalog(new OperatorRoute(ContactChannel.Email, LocalName, true));
        // E08-REQ-20: канальный ключ не зарегистрирован — legacy NULL остаётся Waiting без владельца.
        var pinnedOnly = await deliveries.CaptureBatchAsync(10, "worker-0", TimeSpan.FromMinutes(2), default);
        Assert.Equal(new[] { local.Id }, pinnedOnly.Select(delivery => delivery.Id));
        Assert.Equal(DeliveryStatus.Waiting, legacy.DeliveryStatus);
        Assert.Null(legacy.WorkerId);

        deliveries.Catalog.LegacyOwners[ContactChannel.Email] = new(ContactChannel.Email, LocalName);
        deliveries.HasChannelOperator = channel => channel == ContactChannel.Email;
        // Канальный ключ зарегистрирован, но пара-владелец ещё не готова — legacy NULL ждёт.
        Assert.Empty(await deliveries.CaptureBatchAsync(10, "worker-1", TimeSpan.FromMinutes(2), default));
        Assert.Equal(DeliveryStatus.Waiting, legacy.DeliveryStatus);
        Assert.Null(legacy.WorkerId);
        deliveries.IsOperatorReady = key => key == new OperatorKey(ContactChannel.Email, LocalName);
        var batch = await deliveries.CaptureBatchAsync(10, "worker-1", TimeSpan.FromMinutes(2), default);
        Assert.Equal(new[] { legacy.Id }, batch.Select(delivery => delivery.Id));
        Assert.Equal(DeliveryStatus.Waiting, http.DeliveryStatus);
        Assert.Equal(DeliveryStatus.Waiting, unavailable.DeliveryStatus);

        // Пустой набор запрещает захват; чужая пара того же канала не забирает legacy NULL без владельца в наборе.
        deliveries.Catalog = new TestCatalog(
            new OperatorRoute(ContactChannel.Email, LocalName, true),
            new OperatorRoute(ContactChannel.Email, HttpName, true));
        deliveries.Catalog.LegacyOwners[ContactChannel.Email] = new(ContactChannel.Email, LocalName);
        var legacy2 = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "legacy2@example.com", DateTime.UtcNow);
        deliveries.Add(legacy2);
        Assert.Empty(await deliveries.CaptureBatchAsync(10, "worker-2", TimeSpan.FromMinutes(2), default,
            new HashSet<OperatorKey>()));
        Assert.Equal(DeliveryStatus.Waiting, legacy2.DeliveryStatus);
        Assert.Null(legacy2.WorkerId);

        var httpBatch = await deliveries.CaptureBatchAsync(10, "worker-2", TimeSpan.FromMinutes(2), default,
            new HashSet<OperatorKey> { new(ContactChannel.Email, HttpName) });
        Assert.Equal(http.Id, Assert.Single(httpBatch).Id);
        Assert.Equal(DeliveryStatus.Waiting, legacy2.DeliveryStatus);
        Assert.Null(legacy2.WorkerId);

        var localBatch = await deliveries.CaptureBatchAsync(10, "worker-2", TimeSpan.FromMinutes(2), default,
            new HashSet<OperatorKey> { new(ContactChannel.Email, LocalName) });
        Assert.Equal(legacy2.Id, Assert.Single(localBatch).Id);
        Assert.Equal(DeliveryStatus.InProgress, legacy2.DeliveryStatus);
    }

    [Fact]
    public async Task StartBackfillsPinnedRouteAndRecoveryPreservesOperator()
    {
        var deliveries = new FakeDeliveryRepository();
        var recipients = new FakeContactRepository();
        var campaigns = new FakeCampaignRepository(deliveries, recipients);
        recipients.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var service = new CampaignService(campaigns, deliveries, recipients, TestCatalog.WithEmail(LocalName));
        var campaign = await service.CreateCampaignAsync("Рассылка", "Текст", null, [ContactChannel.Email], default);
        Assert.All(deliveries.Items, delivery => Assert.Null(delivery.Operator));
        await service.StartCampaignAsync(campaign.Id, default);
        var delivery = Assert.Single(deliveries.Items);
        Assert.Equal(LocalName, delivery.Operator);

        var processor = new DeliveryProcessingService(deliveries, campaigns, (_, _) => new FakeMessageSender(), new FakeJournal());
        var captured = Assert.Single(await processor.CaptureBatchAsync(10, "worker-1", TimeSpan.FromSeconds(90), default));
        Assert.Equal(LocalName, captured.Operator);
        captured.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(default));
        Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
        Assert.Equal(LocalName, delivery.Operator);
        Assert.Null(delivery.WorkerId);
    }

    [Fact]
    public async Task StaleCompleteOnPinnedRouteDoesNotWriteTerminalJournal()
    {
        var deliveries = new FakeDeliveryRepository { CompleteHandler = () => Task.FromResult(false) };
        var campaigns = new FakeCampaignRepository(deliveries);
        var campaign = Campaign.Create("Кампания", "Текст");
        campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "user@example.com", DateTime.UtcNow, LocalName);
        deliveries.Add(delivery);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));
        var journal = new FakeJournal();
        var sender = new FakeMessageSender();
        var processor = new DeliveryProcessingService(deliveries, campaigns, (_, _) => sender, journal);

        // Устаревший отказ не даёт права на запись; подтверждённый успех применялся бы как поздний.
        sender.Handler = _ => SendResult.Failure("LateRejected");
        await processor.ProcessAsync(delivery, default);

        Assert.Single(sender.Requests);
        Assert.DoesNotContain(journal.Entries, entry => entry.NewStatus is DeliveryStatus.Sent or DeliveryStatus.Failed);
        Assert.Equal(LocalName, delivery.Operator);
    }

    [Fact]
    public async Task DeliveryPinnedToExcludedUnisenderGoIsNotCapturedOrSubstituted()
    {
        var deliveries = new FakeDeliveryRepository();
        var campaigns = new FakeCampaignRepository(deliveries);
        var campaign = Campaign.Create("Кампания", "Текст");
        campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var pinned = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "user@example.com", DateTime.UtcNow, "UnisenderGo");
        deliveries.Add(pinned);
        // Каталог поставки содержит только моки: исключённый UnisenderGo не предлагается и не подменяется.
        deliveries.Catalog = new TestCatalog(
            new OperatorRoute(ContactChannel.Email, LocalName, true),
            new OperatorRoute(ContactChannel.Email, HttpName, true));

        Assert.Empty(await deliveries.CaptureBatchAsync(10, "worker-0", TimeSpan.FromMinutes(2), default));
        Assert.Equal(DeliveryStatus.Waiting, pinned.DeliveryStatus);
        Assert.Null(pinned.WorkerId);
        Assert.Equal("UnisenderGo", pinned.Operator);
    }
}
