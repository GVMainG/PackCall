using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Hosting;
using PackCall.Core.Repositorys;
using PackCall.Core.Journaling;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Infrastructure.Sending;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class OperatorRegistrationTests : OperatorTestBase
{
    [Theory]
    [InlineData("inprocess",false)] [InlineData("inprocess",true)]
    [InlineData("http",false)] [InlineData("http",true)]
    public async Task ProductionRegistrationMapsSimulateErrorsIntoProcessing(string mode, bool simulate)
    {
        await using var server=await OperatorServer.Start(async context => {
            using var body=await JsonDocument.ParseAsync(context.Request.Body);
            var flag=body.RootElement.GetProperty("simulate_errors").GetBoolean();
            Assert.Equal(simulate,flag);
            context.Response.ContentType="application/json";
            await context.Response.WriteAsync(flag ? "{\"result\":\"rejected\",\"code\":\"SimulatedOperatorRejected\"}" : "{\"result\":\"accepted\",\"code\":\"AcceptedByProvider\"}");
        });
        var settings=TestOperatorSettings.Parse(Config(mode:mode,simulate:simulate.ToString()), PackCallEnvironment.Test) with { OperatorUrl=server.Url };
        var deliveries=new FakeDeliveryRepository();var campaigns=new FakeCampaignRepository(deliveries);
        var campaign=Campaign.Create("Policy","text");campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign,default);
        var delivery=DeliveryTestData.CreateDelivery(campaign.Id,Guid.NewGuid(),"test@example.test",DateTime.UtcNow);deliveries.Add(delivery);
        var services=new ServiceCollection().AddDeliveryProcessing(settings);
        services.AddSingleton<IDeliveryRepository>(deliveries).AddSingleton<ICampaignRepository>(campaigns)
            .AddSingleton<IDeliveryStatusJournal>(new FakeJournal())
            .AddKeyedSingleton<Func<double>>(ContactChannel.Email, () => 0);
        await using var provider=services.BuildServiceProvider();using var scope=provider.CreateScope();
        var processing=scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Assert.Same(processing, scope.ServiceProvider.GetRequiredService<DeliveryProcessingService>());
        var captured=Assert.Single(await processing.CaptureBatchAsync(1,"policy",TimeSpan.FromSeconds(90),default));
        await processing.ProcessAsync(captured,default);
        Assert.Equal(simulate?DeliveryStatus.Failed:DeliveryStatus.Sent,delivery.DeliveryStatus);
    }

    [Theory]
    [InlineData("inprocess", "EmailMockAgnostic")]
    [InlineData("http", "EmailMockAgnosticHttp")]
    public async Task WrapperRegistersPairKeyAndPinnedDeliveryIsSent(string mode, string operatorName)
    {
        var requests = 0;
        await using var server = await OperatorServer.Start(async context =>
        {
            Interlocked.Increment(ref requests);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"result\":\"accepted\",\"code\":\"AcceptedByProvider\"}");
        });
        var settings = TestOperatorSettings.Parse(Config(mode: mode, simulate: "false"), PackCallEnvironment.Test) with { OperatorUrl = server.Url };
        var deliveries = new FakeDeliveryRepository(); var campaigns = new FakeCampaignRepository(deliveries);
        var campaign = Campaign.Create("Policy", "text"); campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "test@example.test", DateTime.UtcNow, operatorName);
        deliveries.Add(delivery);
        var services = new ServiceCollection().AddDeliveryProcessing(settings);
        services.AddSingleton<IDeliveryRepository>(deliveries).AddSingleton<ICampaignRepository>(campaigns)
            .AddSingleton<IDeliveryStatusJournal>(new FakeJournal());
        var pairKey = new OperatorKey(ContactChannel.Email, operatorName);
        // Канальный ключ сохранён, но закреплённая доставка обязана резолвиться по паре.
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IMessageSender) && Equals(descriptor.ServiceKey, ContactChannel.Email));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IMessageSender) && Equals(descriptor.ServiceKey, pairKey));
        services.RemoveAllKeyed<IMessageSender>(ContactChannel.Email);
        await using var provider = services.BuildServiceProvider(); using var scope = provider.CreateScope();
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.NotNull(provider.GetKeyedService<IMessageSender>(pairKey));
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var captured = Assert.Single(await processing.CaptureBatchAsync(1, "policy", TimeSpan.FromSeconds(90), default));
        await processing.ProcessAsync(captured, default);
        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.Equal(mode == "http" ? 1 : 0, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task UnavailablePinnedPairFailsWithoutChannelFallback()
    {
        var deliveries = new FakeDeliveryRepository(); var campaigns = new FakeCampaignRepository(deliveries);
        var campaign = Campaign.Create("Policy", "text"); campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "test@example.test", DateTime.UtcNow, "SomeoneElse");
        deliveries.Add(delivery);
        var journal = new FakeJournal();
        var services = new ServiceCollection().AddDeliveryProcessing(new TestOperatorSettings(TestSenderMode.Inprocess, false));
        services.AddSingleton<IDeliveryRepository>(deliveries).AddSingleton<ICampaignRepository>(campaigns)
            .AddSingleton<IDeliveryStatusJournal>(journal);
        await using var provider = services.BuildServiceProvider(); using var scope = provider.CreateScope();
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var captured = Assert.Single(await processing.CaptureBatchAsync(1, "policy", TimeSpan.FromMilliseconds(50), default));
        await Assert.ThrowsAsync<ChannelOperatorUnavailableException>(() => processing.ProcessAsync(captured, default));
        // INV-2: без подмены канального отправителя доставка остаётся InProgress до возврата в очередь.
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
        Assert.Equal("policy", delivery.WorkerId);
        Assert.Single(journal.Entries);
        Assert.Equal(DeliveryStatus.InProgress, journal.Entries[0].NewStatus);
        await Task.Delay(100);
        Assert.Equal(1, await processing.ReleaseExpiredLocksAsync(default));
        Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
    }

    [Fact]
    public async Task PinnedPairWithDifferentChannelSenderUsesPairSender()
    {
        // F10 (INV-2): канальный и парный ключи — разные объекты; закреплённая пара обязана резолвиться по паре.
        var channelSender = new FakeMessageSender();
        var pairSender = new FakeMessageSender();
        var deliveries = new FakeDeliveryRepository { Catalog = TestCatalog.WithEmail("SomeoneElse") };
        var campaigns = new FakeCampaignRepository(deliveries);
        var campaign = Campaign.Create("Policy", "text"); campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "test@example.test", DateTime.UtcNow, "SomeoneElse");
        deliveries.Add(delivery);
        var pairKey = new OperatorKey(ContactChannel.Email, "SomeoneElse");
        var services = new ServiceCollection().AddDeliveryProcessing();
        services.AddSingleton<IDeliveryRepository>(deliveries).AddSingleton<ICampaignRepository>(campaigns)
            .AddSingleton<IDeliveryStatusJournal>(new FakeJournal())
            .AddOperatorRoute(pairKey, enabled: true)
            .AddKeyedSingleton<IMessageSender>(ContactChannel.Email, channelSender)
            .AddKeyedSingleton<IMessageSender>(pairKey, pairSender);
        await using var provider = services.BuildServiceProvider(); using var scope = provider.CreateScope();
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var captured = Assert.Single(await processing.CaptureBatchAsync(1, "policy", TimeSpan.FromSeconds(90), default));
        await processing.ProcessAsync(captured, default);
        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.Single(pairSender.Requests);
        Assert.Equal(delivery.Id, pairSender.Requests[0].DeliveryId);
        Assert.Empty(channelSender.Requests);
    }

    [Fact]
    public async Task CampaignManagementAloneResolvesDeliveryRepositoryAndAvailability()
    {
        // Availability регистрируется на уровне AddRepositories: AddCampaignManagement без операторного пути
        // резолвит IDeliveryRepository и ICampaignService (резолв не открывает соединение с БД).
        var services = new ServiceCollection();
        services.AddStorage("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddCampaignManagement();
        services.AddOperatorRoute(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"), enabled: true);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IDeliveryRepository>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ICampaignService>());
        Assert.False(scope.ServiceProvider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.IsType<PostgresSendQuotaStore>(scope.ServiceProvider.GetRequiredService<ISendQuotaStore>());
    }
}

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class OperatorRegistrationPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task WrapperRegistersTelegramPairKeyAndPinnedDeliveryIsSent()
    {
        await using var server = await OperatorServer.Start(async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(42L, body.RootElement.GetProperty("chat_id").GetInt64());
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"ok":true,"result":{"message_id":1,"chat":{"id":42}}}""");
        });
        var services = new ServiceCollection();
        AddServices(services);
        services.AddTelegramOperator(TelegramOperatorTests.Parse("test", server.Url.AbsoluteUri));
        await using var provider = services.BuildServiceProvider();
        Assert.IsType<PostgresSendQuotaStore>(provider.GetRequiredService<ISendQuotaStore>());
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(new OperatorKey(ContactChannel.Telegram, "telegram-bot")));
        await using var scope = provider.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var contact = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);
        var campaign = await campaigns.CreateCampaignAsync("Telegram wrapper", "Message", [contact.Id], [ContactChannel.Telegram], default);
        await campaigns.StartCampaignAsync(campaign.Id, default);
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processing.CaptureBatchAsync(10, "worker", TimeSpan.FromMinutes(2), default));
        Assert.Equal("telegram-bot", delivery.Operator);
        await processing.ProcessAsync(delivery, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(delivery.Id)).DeliveryStatus);
    }
}
