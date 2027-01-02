using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure;
using PackCall.Operators;
using PackCall.Worker.Background;
using PackCall.Infrastructure.Repositories;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class TelegramSubscriberWorkerTests : PostgresTestBase
{
    private const long BotId = 777;
    private const long ChatId = 12345;

    [PostgresFact]
    public async Task SubscriberWaitsForReadyRouteAndSavesOffsets()
    {
        var transport = new FakeTransport();
        var email = new FakeEmailSender();
        var fixture = CreateWorker(transport, email);
        await using var provider = fixture.Provider;
        var initializer = fixture.Initializer;
        using var worker = fixture.Worker;

        Assert.False(await worker.ProcessUpdatesOnceAsync(default));
        Assert.Empty(transport.Offsets);
        Assert.Equal(OperatorPreparationStatus.Ready, await initializer.TryPrepareAsync(default));
        transport.Updates = [new TelegramUpdate(41, ChatId, "user@example.test", true)];
        Assert.True(await worker.ProcessUpdatesOnceAsync(default));
        Assert.Equal([null], transport.Offsets);
        Assert.Single(email.Sent);
        Assert.Single(transport.Sent);
        Assert.Equal(41, await new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>()).GetLastUpdateIdAsync(BotId, default));

        transport.Updates = [new TelegramUpdate(42, ChatId, email.Sent[0].Code, true)];
        await worker.ProcessUpdatesOnceAsync(default);
        Assert.Equal([null, 42L], transport.Offsets);
        await using var db = await _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var contact = Assert.Single(db.Contacts.Include(row => row.Channels));
        Assert.Equal(2, contact.Channels.Count);
        Assert.Equal(42, await new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>()).GetLastUpdateIdAsync(BotId, default));
    }

    [PostgresFact]
    public async Task PollingLockAllowsOneWorkerPerBotAndSeparatesBots()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var firstWorker = new TelegramRegistrationRepository(factory);
        var secondWorker = new TelegramRegistrationRepository(factory);
        await using var owner = await firstWorker.TryAcquirePollingLockAsync(BotId, default);

        Assert.NotNull(owner);
        Assert.Null(await secondWorker.TryAcquirePollingLockAsync(BotId, default));
        await using var otherBot = await secondWorker.TryAcquirePollingLockAsync(BotId + 1, default);
        Assert.NotNull(otherBot);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedWorkerUsesLiveRouteAndStopsDelivery(bool prod)
    {
        var transport = new FakeTransport();
        var email = new FakeEmailSender();
        await using var provider = await BuildHostedProviderAsync(prod, emulatorOnly: false, transport, email);
        var key = prod ? TelegramBotModule.RouteKey : TelegramLiveBotModule.LiveRouteKey;
        var initializer = provider.GetRequiredKeyedService<TelegramWorkerInitializer>(key);
        Assert.Equal(OperatorPreparationStatus.Ready, await initializer.TryPrepareAsync(default));
        var route = Assert.Single(provider.GetServices<ITelegramSubscriberRoute>());
        Assert.Same(initializer, route);
        using var worker = new TelegramSubscriberWorker(provider, provider.GetServices<ITelegramSubscriberRoute>());

        async Task Handle(long updateId, string text)
        {
            transport.Updates = [new TelegramUpdate(updateId, ChatId, text, true)];
            Assert.True(await worker.ProcessUpdatesOnceAsync(default));
        }

        await Handle(1, "/start");
        await Handle(2, "user@example.test");
        var sentCode = Assert.Single(email.Sent);
        await Handle(3, sentCode.Code);
        await using var registrationScope = provider.CreateAsyncScope();
        var repository = registrationScope.ServiceProvider.GetRequiredService<ITelegramRegistrationRepository>();
        var session = await repository.GetOrCreateSessionAsync(BotId, ChatId, default);
        Assert.NotNull(session.ConfirmedAt);

        await using var scope = provider.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var campaign = await campaigns.CreateCampaignAsync("Test", "Hello", [session.ContactId!.Value], [ContactChannel.Telegram],
            default, operators: [(ContactChannel.Telegram, key.Name)]);
        await campaigns.StartCampaignAsync(campaign.Id, default);
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var captured = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", TimeSpan.FromMinutes(1), default));

        await Handle(4, "/stop");
        await processor.ProcessAsync(captured, default);

        var stored = await ReadDelivery(captured.Id);
        Assert.Equal(0, stored.AttemptCount);
        Assert.Equal(0, stored.OutcomeCount);
        Assert.NotNull((await repository.GetOrCreateSessionAsync(BotId, ChatId, default)).UnsubscribedAt);
        await Handle(5, "/start");
        Assert.Null((await repository.GetOrCreateSessionAsync(BotId, ChatId, default)).UnsubscribedAt);
    }

    [PostgresFact]
    public async Task HostedWorkerExcludesEmulatorFromSubscriberRoutes()
    {
        await using var provider = await BuildHostedProviderAsync(prod: false, emulatorOnly: true,
            new FakeTransport(), new FakeEmailSender());
        var initializer = provider.GetRequiredKeyedService<TelegramWorkerInitializer>(TelegramBotModule.RouteKey);
        Assert.Equal(OperatorPreparationStatus.Ready, await initializer.TryPrepareAsync(default));
        Assert.Empty(provider.GetServices<ITelegramSubscriberRoute>());
    }

    [PostgresFact]
    public async Task LivePermitPreservesEmulatorQuotaRoute()
    {
        await using var provider = await BuildHostedProviderAsync(prod: false, emulatorOnly: false,
            new FakeTransport(), new FakeEmailSender());
        foreach (var key in provider.GetRequiredService<ConfiguredOperators>().Keys)
            Assert.Equal(OperatorPreparationStatus.Ready,
                await provider.GetRequiredKeyedService<TelegramWorkerInitializer>(key).TryPrepareAsync(default));
        var store = provider.GetRequiredService<ISendQuotaStore>();
        await store.PauseAsync(BotId, TimeSpan.FromHours(1), default);
        var sender = (TelegramSender)provider.GetRequiredKeyedService<IMessageSender>(TelegramLiveBotModule.LiveRouteKey);

        var result = await sender.SendWhenAdmittedAsync(
            new SendRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ContactChannel.Telegram, "42", "text"),
            _ => Task.FromResult(false), default);

        Assert.NotNull(result?.RetryAfter);
        await using var db = await provider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        async Task<long> QuotaId(OperatorKey key) => await db.Database.SqlQuery<long>($"""
            SELECT quota_id AS "Value" FROM operator_route_quotas WHERE channel = {key.Channel} AND operator = {key.Name}
            """).SingleAsync();
        Assert.Equal(0, await QuotaId(TelegramBotModule.RouteKey));
        Assert.Equal(BotId, await QuotaId(TelegramLiveBotModule.LiveRouteKey));
    }

    [PostgresFact]
    public async Task QuotaRoutesCaptureIndependentlyAcrossWorkersAndRestore()
    {
        await using var provider = await BuildHostedProviderAsync(prod: false, emulatorOnly: false,
            new FakeTransport(), new FakeEmailSender());
        foreach (var key in provider.GetRequiredService<ConfiguredOperators>().Keys)
            Assert.Equal(OperatorPreparationStatus.Ready,
                await provider.GetRequiredKeyedService<TelegramWorkerInitializer>(key).TryPrepareAsync(default));
        await using var scope = provider.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var contact = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        foreach (var key in new[] { TelegramBotModule.RouteKey, TelegramLiveBotModule.LiveRouteKey })
        {
            var campaign = await campaigns.CreateCampaignAsync(key.Name, "text", [contact.Id], [ContactChannel.Telegram],
                default, operators: [(ContactChannel.Telegram, key.Name)]);
            await campaigns.StartCampaignAsync(campaign.Id, default);
        }
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var store = provider.GetRequiredService<ISendQuotaStore>();

        await store.PauseAsync(BotId, TimeSpan.FromHours(1), default);
        var fake = Assert.Single(await processor.CaptureBatchAsync(2, "worker-A", TimeSpan.FromMinutes(1), default));
        Assert.Equal(TelegramBotModule.RouteKey.Name, fake.Operator);
        Assert.NotNull(await repository.ReleaseCapturedAsync(fake.Id, "worker-A", fake.LockExpiresAt!.Value,
            await DatabaseNow(), default));

        await using var db = await provider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE telegram_bot_quotas SET limited_until = NULL, circuit_open_until = NULL, probe_expires_at = NULL,
                next_request_at = clock_timestamp() WHERE bot_id = {BotId}
            """);
        await store.PauseAsync(0, TimeSpan.FromHours(1), default);
        var live = Assert.Single(await processor.CaptureBatchAsync(2, "worker-B", TimeSpan.FromMinutes(1), default));
        Assert.Equal(TelegramLiveBotModule.LiveRouteKey.Name, live.Operator);

        await db.Database.ExecuteSqlRawAsync("DELETE FROM operator_route_quotas");
        await using var restored = await BuildHostedProviderAsync(prod: false, emulatorOnly: false,
            new FakeTransport(), new FakeEmailSender());
        foreach (var key in restored.GetRequiredService<ConfiguredOperators>().Keys)
            Assert.Equal(OperatorPreparationStatus.Ready,
                await restored.GetRequiredKeyedService<TelegramWorkerInitializer>(key).TryPrepareAsync(default));
        foreach (var (key, expected) in new[] { (TelegramBotModule.RouteKey, 0L), (TelegramLiveBotModule.LiveRouteKey, BotId) })
            Assert.Equal(expected, await db.Database.SqlQuery<long>($"""
                SELECT quota_id AS "Value" FROM operator_route_quotas WHERE channel = {key.Channel} AND operator = {key.Name}
                """).SingleAsync());
    }

    [PostgresFact]
    public async Task PermanentReplyFailureDoesNotBlockAnotherChatsStop()
    {
        var otherChat = ChatId + 1;
        var repository = await ConfirmChatAsync(otherChat);
        var transport = new FakeTransport();
        var fixture = CreateWorker(transport, new FakeEmailSender());
        await using var provider = fixture.Provider;
        using var worker = fixture.Worker;
        Assert.Equal(OperatorPreparationStatus.Ready, await fixture.Initializer.TryPrepareAsync(default));
        transport.Updates = [new TelegramUpdate(3, ChatId, "/start", true), new TelegramUpdate(4, otherChat, "/stop", true)];
        transport.Failure = chatId => chatId == ChatId ? new InvalidOperationException("reply rejected") : null;

        await worker.ProcessUpdatesOnceAsync(default);
        var stopped = await repository.GetOrCreateSessionAsync(BotId, otherChat, default);
        await worker.ProcessUpdatesOnceAsync(default);
        await worker.ProcessUpdatesOnceAsync(default);

        var repeated = await repository.GetOrCreateSessionAsync(BotId, otherChat, default);
        Assert.NotNull(repeated.UnsubscribedAt);
        Assert.Equal(stopped.UpdatedAt, repeated.UpdatedAt);
        Assert.Equal(stopped.UnsubscribedAt, repeated.UnsubscribedAt);
        Assert.Equal(4, await repository.GetLastUpdateIdAsync(BotId, default));
        Assert.Single(transport.Sent, reply => reply.ChatId == otherChat);
    }

    [PostgresFact]
    public async Task TransientReplyFailureRetriesWithoutRepeatingCommand()
    {
        var repository = await ConfirmChatAsync(ChatId);
        var transport = new FakeTransport();
        var fixture = CreateWorker(transport, new FakeEmailSender());
        await using var provider = fixture.Provider;
        using var worker = fixture.Worker;
        Assert.Equal(OperatorPreparationStatus.Ready, await fixture.Initializer.TryPrepareAsync(default));
        transport.Updates = [new TelegramUpdate(3, ChatId, "/stop", true)];
        var attempts = 0;
        transport.Failure = _ => Interlocked.Increment(ref attempts) == 1 ? new TestOperatorTransportException() : null;

        await worker.ProcessUpdatesOnceAsync(default);

        Assert.Equal(2, attempts);
        Assert.Equal(2, transport.Sent.Count);
        Assert.NotNull((await repository.GetOrCreateSessionAsync(BotId, ChatId, default)).UnsubscribedAt);
        Assert.Equal(3, await repository.GetLastUpdateIdAsync(BotId, default));
    }

    [PostgresFact]
    public async Task RestartAfterCommittedStopDoesNotRepeatStateOrReply()
    {
        var repository = await ConfirmChatAsync(ChatId);
        var registration = new TelegramRegistrationService(repository, new FakeEmailSender());
        Assert.NotNull(await registration.HandleAsync(BotId, new TelegramUpdate(3, ChatId, "/stop", true), default));
        var stopped = await repository.GetOrCreateSessionAsync(BotId, ChatId, default);
        var transport = new FakeTransport();
        var fixture = CreateWorker(transport, new FakeEmailSender());
        await using var provider = fixture.Provider;
        using var worker = fixture.Worker;
        Assert.Equal(OperatorPreparationStatus.Ready, await fixture.Initializer.TryPrepareAsync(default));
        transport.Updates = [new TelegramUpdate(3, ChatId, "/stop", true)];

        await worker.ProcessUpdatesOnceAsync(default);

        var repeated = await repository.GetOrCreateSessionAsync(BotId, ChatId, default);
        Assert.Equal(stopped.UpdatedAt, repeated.UpdatedAt);
        Assert.Equal(stopped.UnsubscribedAt, repeated.UnsubscribedAt);
        Assert.Empty(transport.Sent);
        Assert.Equal(3, await repository.GetLastUpdateIdAsync(BotId, default));
    }

    private (ServiceProvider Provider, TelegramWorkerInitializer Initializer, TelegramSubscriberWorker Worker) CreateWorker(
        FakeTransport transport, FakeEmailSender email)
    {
        var key = TelegramBotModule.RouteKey;
        var services = new ServiceCollection();
        services.AddSingleton(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());
        services.AddScoped<ITelegramRegistrationRepository, TelegramRegistrationRepository>();
        services.AddSingleton<ITelegramRegistrationEmailSender>(email);
        services.AddScoped<TelegramRegistrationService>();
        services.AddKeyedSingleton<ITelegramRegistrationTransport>(key, transport);
        var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TELEGRAM_BOT_TOKEN"] = "123:test-marker"
        }).Build();
        var settings = TelegramOperatorTests.Parse("prod");
        var initializer = new TelegramWorkerInitializer(settings, configuration, (_, _) => Task.FromResult(BotId), null, key);
        return (provider, initializer, new TelegramSubscriberWorker(provider, [initializer]));
    }

    private async Task<ITelegramRegistrationRepository> ConfirmChatAsync(long chatId)
    {
        var repository = new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());
        var email = new FakeEmailSender();
        var registration = new TelegramRegistrationService(repository, email);
        await registration.HandleAsync(BotId, new TelegramUpdate(1, chatId, "user@example.test", true), default);
        await registration.HandleAsync(BotId, new TelegramUpdate(2, chatId, email.Sent[0].Code, true), default);
        await repository.SaveLastUpdateIdAsync(BotId, 2, default);
        return repository;
    }

    private async Task<ServiceProvider> BuildHostedProviderAsync(bool prod, bool emulatorOnly,
        FakeTransport transport, FakeEmailSender email)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = prod ? "prod" : "test",
            ["Operators:telegram:telegram-bot:Enabled"] = "true",
            ["Operators:telegram:telegram-bot-live:Enabled"] = prod ? "false" : "true",
            ["TELEGRAM_API_BASE_URL"] = prod ? null : "http://127.0.0.1:8081",
            [prod ? "TELEGRAM_BOT_TOKEN" : "TELEGRAM_TEST_BOT_TOKEN"] = "123:test-marker"
        }).Build();
        List<IOperatorModule> modules = [new TelegramBotModule((_, _) => Task.FromResult(BotId))];
        if (!prod && !emulatorOnly)
            modules.Add(new TelegramLiveBotModule((_, _) => Task.FromResult(BotId)));
        var services = new ServiceCollection().AddLogging();
        services.AddStorage(_connectionString).AddTelegramRegistration(configuration)
            .AddDeliveryProcessing().AddCampaignManagement();
        await services.AddWorkerOperatorsAsync(configuration,
            prod ? PackCallEnvironment.Prod : PackCallEnvironment.Test, modules);
        services.RemoveAll<ITelegramRegistrationEmailSender>();
        services.AddSingleton<ITelegramRegistrationEmailSender>(email);
        if (!emulatorOnly)
        {
            var key = prod ? TelegramBotModule.RouteKey : TelegramLiveBotModule.LiveRouteKey;
            services.RemoveAllKeyed<ITelegramRegistrationTransport>(key);
            services.AddKeyedSingleton<ITelegramRegistrationTransport>(key, transport);
        }
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class FakeTransport : ITelegramRegistrationTransport
    {
        public IReadOnlyList<TelegramUpdate> Updates { get; set; } = [];
        public List<long?> Offsets { get; } = [];
        public List<(long ChatId, string Text)> Sent { get; } = [];
        public Func<long, Exception?>? Failure { get; set; }

        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(Uri endpoint, long? offset, CancellationToken ct)
        {
            Offsets.Add(offset);
            return Task.FromResult(Updates);
        }

        public Task SendMessageAsync(Uri endpoint, long chatId, string text, CancellationToken ct)
        {
            Sent.Add((chatId, text));
            if (Failure?.Invoke(chatId) is { } error)
                throw error;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeEmailSender : ITelegramRegistrationEmailSender
    {
        public List<(string Email, string Code)> Sent { get; } = [];
        public Task SendCodeAsync(string email, string code, CancellationToken ct)
        {
            Sent.Add((email, code));
            return Task.CompletedTask;
        }
    }
}
