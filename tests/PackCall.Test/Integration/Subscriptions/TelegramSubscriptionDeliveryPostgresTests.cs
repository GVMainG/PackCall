using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Repositories;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public sealed class TelegramSubscriptionDeliveryPostgresTests : PostgresTestBase
{
    private const long BotId = 777;
    private const long ChatId = 12345;

    [PostgresFact]
    public async Task StopAfterFormationBlocksOperatorAndStartRestoresRight()
    {
        var (_, _, delivery) = await SeedAsync(active: false);
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var registrations = RegistrationRepository();
        var sender = new LiveFakeSender(BotId);
        var processor = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => sender, new FakeJournal());

        await processor.ProcessAsync(delivery, default);

        Assert.Empty(sender.Requests);
        var blocked = await ReadDelivery(delivery.Id);
        Assert.Equal(0, blocked.AttemptCount);
        Assert.Equal(ChatId.ToString(), blocked.AddressSnapshot);
        Assert.Null(await repository.RegisterAttemptAsync(delivery.Id, "worker-A",
            delivery.LockExpiresAt!.Value, default, BotId));

        await registrations.SetSubscriptionAsync(BotId, ChatId, true, await DatabaseNow(), default);
        Assert.Equal(1, await repository.RegisterAttemptAsync(delivery.Id, "worker-A",
            delivery.LockExpiresAt!.Value, default, BotId));
        Assert.Empty(sender.Requests);
    }

    [PostgresFact]
    public async Task RegistrationRequiresSelectedBotAndUnchangedAddress()
    {
        var (_, contact, delivery) = await SeedAsync(active: true);
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        Assert.Null(await repository.RegisterAttemptAsync(delivery.Id, "worker-A",
            delivery.LockExpiresAt!.Value, default, BotId + 1));

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tracked = await db.Contacts.Include(row => row.Channels).SingleAsync(row => row.Id == contact.Id);
        tracked.ReplaceAddresses([(ContactChannel.Email, "user@example.test"),
            (ContactChannel.Telegram, (ChatId + 1).ToString())], DateTime.UtcNow);
        await db.SaveChangesAsync();

        Assert.Null(await repository.RegisterAttemptAsync(delivery.Id, "worker-A",
            delivery.LockExpiresAt!.Value, default, BotId));
        Assert.Equal(ChatId.ToString(), (await ReadDelivery(delivery.Id)).AddressSnapshot);
    }

    [PostgresFact]
    public async Task EmailRegistrationDoesNotRequireTelegramSubscription()
    {
        var (_, _, delivery) = await SeedAsync(active: false, channel: ContactChannel.Email);
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();

        Assert.Equal(1, await repository.RegisterAttemptAsync(delivery.Id, "worker-A",
            delivery.LockExpiresAt!.Value, default));
    }

    [PostgresFact]
    public async Task ManualRetryUsesSameSubscriptionGateAndOriginalAddress()
    {
        var (parent, _, source) = await SeedAsync(active: false, failed: true);
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();
        var deliveries = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var registrations = RegistrationRepository();
        var retry = await campaigns.CreateRetryAsync(parent.Id, [DeliveryStatus.Failed],
            new Dictionary<string, string> { [ContactChannel.Telegram] = "telegram-bot-live" }, default);
        retry.StatusFromDraftToInProgress(DateTime.UtcNow, TimeSpan.FromHours(2));
        Assert.True(await campaigns.TryUpdateStatusAsync(retry, CampaignStatus.Draft, default));

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var child = await db.Deliveries.SingleAsync(row => row.CampaignId == retry.Id);
        child.SetCapturedForTest("worker-A", DateTime.UtcNow.AddMinutes(2));
        await db.SaveChangesAsync();
        Assert.Equal(source.AddressSnapshot, child.AddressSnapshot);
        Assert.Null(await deliveries.RegisterAttemptAsync(child.Id, "worker-A",
            child.LockExpiresAt!.Value, default, BotId));

        await registrations.SetSubscriptionAsync(BotId, ChatId, true, await DatabaseNow(), default);
        Assert.Equal(1, await deliveries.RegisterAttemptAsync(child.Id, "worker-A",
            child.LockExpiresAt!.Value, default, BotId));
        Assert.Equal(1, await db.Deliveries.CountAsync(row => row.CampaignId == retry.Id));
    }

    private ITelegramRegistrationRepository RegistrationRepository() =>
        new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());

    private async Task<(Campaign Campaign, Contact Contact, Delivery Delivery)> SeedAsync(
        bool active, bool failed = false, string channel = ContactChannel.Telegram)
    {
        var now = await DatabaseNow();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var contact = Contact.Create([(ContactChannel.Email, "user@example.test"),
            (ContactChannel.Telegram, ChatId.ToString())], now);
        var campaign = Campaign.Create("Подписка", "Текст");
        campaign.StatusFromDraftToInProgress(now, TimeSpan.FromHours(2));
        var address = channel == ContactChannel.Telegram ? ChatId.ToString() : "user@example.test";
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, contact.Id, address, now,
            "telegram-bot-live", channel);
        delivery.SetCapturedForTest("worker-A", now.AddMinutes(2), now);
        if (failed)
        {
            delivery.SetAttemptCountersForTest(1, 1);
            delivery.StatusFromInProgressToFailed(now);
        }
        var session = TelegramRegistrationSession.Create(BotId, ChatId);
        session.Confirm(contact.Id, now);
        db.AddRange(contact, campaign, delivery, session);
        db.CampaignContacts.Add(new CampaignContact(campaign.Id, contact.Id));
        db.CampaignChannels.Add(new CampaignChannel(campaign.Id, channel,
            channel == ContactChannel.Telegram ? "telegram-bot-live" : null));
        await db.SaveChangesAsync();
        if (!active)
        {
            var registrations = RegistrationRepository();
            await registrations.SetSubscriptionAsync(BotId, ChatId, false, now, default);
        }
        return (campaign, contact, delivery);
    }

    private sealed class LiveFakeSender(long botId) : IMessageSender, ISubscriptionAwareSender
    {
        public long? SubscriptionBotId => botId;
        public List<SendRequest> Requests { get; } = [];
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(SendResult.Success());
        }
    }
}