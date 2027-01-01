using FakeItEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Sending;
using PackCall.Operators;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public class TelegramQuotaTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(33.5);
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");
    private static SendRequest Request => TestOperatorTests.Request with
    {
        Channel = ContactChannel.Telegram, Address = "42", MessageText = "text"
    };

    [Fact]
    public async Task TelegramQuotaBindsKeyAndIntervalAndDelegatesBothOperations()
    {
        var store = A.Fake<ISendQuotaStore>(options => options.Strict());
        var retryAfter = TimeSpan.FromSeconds(7);
        using var cts = new CancellationTokenSource();
        CancellationToken waitToken = default, pauseToken = default;
        A.CallTo(() => store.BindRouteAsync(TelegramKey, 777, cts.Token)).Returns(Task.CompletedTask);
        A.CallTo(() => store.WaitForPermitAsync(777, Interval, A<CancellationToken>._))
            .ReturnsLazily((long _, TimeSpan _, CancellationToken token) =>
            {
                waitToken = token;
                return Task.CompletedTask;
            });
        A.CallTo(() => store.PauseAsync(777, retryAfter, A<CancellationToken>._))
            .ReturnsLazily((long _, TimeSpan _, CancellationToken token) =>
            {
                pauseToken = token;
                return Task.CompletedTask;
            });

        ITelegramQuota quota = new TelegramQuota(store, 777, Interval);
        await quota.WaitForPermitAsync(cts.Token);
        await quota.PauseAsync(retryAfter, cts.Token);

        Assert.Equal(cts.Token, waitToken);
        Assert.Equal(cts.Token, pauseToken);
        A.CallTo(() => store.BindRouteAsync(TelegramKey, 777, cts.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => store.WaitForPermitAsync(777, Interval, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => store.PauseAsync(777, retryAfter, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task TestModuleUsesQuotaKeyZeroAndTelegramIntervalForBothKeys()
    {
        var store = new RecordingQuotaStore();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_API_BASE_URL"] = "http://127.0.0.1:8081"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<ISendQuotaStore>(store);
        var module = new TelegramBotModule();
        Assert.True(module.DescribeRoute(configuration, PackCallEnvironment.Test).Enabled);
        await module.RegisterWorkerAsync(services, configuration, default);
        await using var provider = services.BuildServiceProvider();

        foreach (var key in new object[] { ContactChannel.Telegram, TelegramKey })
        {
            var sender = provider.GetRequiredKeyedService<IMessageSender>(key);
            await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(Request, default));
            AssertWait(store, 0);
        }
    }

    [Fact]
    public async Task ProdWorkerPreparationCallsGetMeOnceAndUsesVerifiedBotIdForBothKeys()
    {
        var store = new RecordingQuotaStore();
        var getMeCalls = 0;
        Uri? getMeEndpoint = null;
        CancellationToken getMeToken = default;
        using var cts = new CancellationTokenSource();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_BOT_TOKEN"] = "123:token-marker"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISendQuotaStore>(store);
        var module = new TelegramBotModule((endpoint, token) =>
        {
            getMeEndpoint = endpoint;
            getMeToken = token;
            Interlocked.Increment(ref getMeCalls);
            return Task.FromResult(777L);
        });
        Assert.True(module.DescribeRoute(configuration, PackCallEnvironment.Prod).Enabled);
        await module.RegisterWorkerAsync(services, configuration, cts.Token);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(0, Volatile.Read(ref getMeCalls));
        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));
        await initializer.PrepareAsync(cts.Token);
        await initializer.PrepareAsync(cts.Token);
        var request = Request with { Address = "12345" };

        var senders = new List<IMessageSender>();
        foreach (var key in new object[] { ContactChannel.Telegram, TelegramKey })
        {
            var sender = provider.GetRequiredKeyedService<IMessageSender>(key);
            senders.Add(sender);
            Assert.IsType<TelegramSender>(sender);
            await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(request, default));
            AssertWait(store, 777);
        }
        Assert.NotSame(senders[0], senders[1]);

        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        Assert.Equal(new Uri("https://api.telegram.org/bot123:token-marker/getMe"), getMeEndpoint);
        Assert.Equal(cts.Token, getMeToken);
    }

    [Fact]
    public async Task LiveTestAndFakeUseSeparatePairsAndLegacyChannelStaysWithFake()
    {
        var store = new RecordingQuotaStore();
        Uri? getMeEndpoint = null;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["Operators:telegram:telegram-bot:Enabled"] = "true",
            ["Operators:telegram:telegram-bot-live:Enabled"] = "true",
            ["TELEGRAM_API_BASE_URL"] = "http://127.0.0.1:8081",
            ["TELEGRAM_TEST_BOT_TOKEN"] = "123:test-marker"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISendQuotaStore>(store);
        IOperatorModule[] modules =
        [
            new TelegramBotModule(),
            new TelegramLiveBotModule((endpoint, _) =>
            {
                getMeEndpoint = endpoint;
                return Task.FromResult(777L);
            })
        ];
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, modules);
        await using var provider = services.BuildServiceProvider();

        Assert.Equal([TelegramKey, TelegramLiveBotModule.LiveRouteKey],
            provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Equal(TelegramKey, provider.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Telegram));
        Assert.Single(provider.GetKeyedServices<IMessageSender>(ContactChannel.Telegram));
        var initializer = provider.GetRequiredKeyedService<TelegramWorkerInitializer>(
            TelegramLiveBotModule.LiveRouteKey);
        Assert.Equal(OperatorPreparationStatus.Ready, await initializer.TryPrepareAsync(default));

        Assert.Equal(new Uri("https://api.telegram.org/bot123:test-marker/getMe"), getMeEndpoint);
        Assert.Equal(TelegramLiveBotModule.LiveRouteKey, store.BoundKey);
        Assert.Equal(777L, store.BoundBotId);
        var sender = provider.GetRequiredKeyedService<IMessageSender>(TelegramLiveBotModule.LiveRouteKey);
        Assert.Equal(777L, ((ISubscriptionAwareSender)sender).SubscriptionBotId);
        await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(Request with { Address = "99999" }, default));
        AssertWait(store, 777);
    }

    [Fact]
    public async Task ProdWorkerPreparationPropagatesCancellationToGetMe()
    {
        var store = new RecordingQuotaStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getMeCalls = 0;
        using var cts = new CancellationTokenSource();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_BOT_TOKEN"] = "123:token-marker"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISendQuotaStore>(store);
        var module = new TelegramBotModule(async (_, token) =>
        {
            if (Interlocked.Increment(ref getMeCalls) == 1)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return 777L;
        });
        Assert.True(module.DescribeRoute(configuration, PackCallEnvironment.Prod).Enabled);
        await module.RegisterWorkerAsync(services, configuration, default);
        await using var provider = services.BuildServiceProvider();
        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));
        var preparing = initializer.PrepareAsync(cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        await initializer.PrepareAsync(default);
        Assert.Equal(2, Volatile.Read(ref getMeCalls));
        var request = Request with { Address = "12345" };
        foreach (var key in new object[] { ContactChannel.Telegram, TelegramKey })
        {
            var sender = provider.GetRequiredKeyedService<IMessageSender>(key);
            await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(request, default));
            AssertWait(store, 777);
        }
    }

    [Fact]
    public async Task ConcurrentPreparationCallsGetMeOnceAndShareVerifiedBotId()
    {
        var store = new RecordingQuotaStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getMeCalls = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_BOT_TOKEN"] = "123:token-marker"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISendQuotaStore>(store);
        var module = new TelegramBotModule(async (_, ct) =>
        {
            Interlocked.Increment(ref getMeCalls);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return 777L;
        });
        Assert.True(module.DescribeRoute(configuration, PackCallEnvironment.Prod).Enabled);
        await module.RegisterWorkerAsync(services, configuration, default);
        await using var provider = services.BuildServiceProvider();
        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));

        var first = initializer.PrepareAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = initializer.PrepareAsync(default);
        await Task.Delay(100);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        release.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        var request = Request with { Address = "12345" };
        foreach (var key in new object[] { ContactChannel.Telegram, TelegramKey })
        {
            var sender = provider.GetRequiredKeyedService<IMessageSender>(key);
            await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(request, default));
            AssertWait(store, 777);
        }
    }

    [Fact]
    public async Task FailedPreparationCanBeRetried()
    {
        var store = new RecordingQuotaStore();
        var getMeCalls = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_BOT_TOKEN"] = "123:token-marker"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISendQuotaStore>(store);
        var module = new TelegramBotModule((_, _) =>
            Interlocked.Increment(ref getMeCalls) == 1
                ? Task.FromException<long>(new PackCallConfigurationException("TelegramGetMeFailed"))
                : Task.FromResult(777L));
        Assert.True(module.DescribeRoute(configuration, PackCallEnvironment.Prod).Enabled);
        await module.RegisterWorkerAsync(services, configuration, default);
        await using var provider = services.BuildServiceProvider();
        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => initializer.PrepareAsync(default));
        Assert.Equal("TelegramGetMeFailed", error.Message);
        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        await initializer.PrepareAsync(default);
        Assert.Equal(2, Volatile.Read(ref getMeCalls));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
    }

    [Fact]
    public async Task ProdApiCatalogDoesNotCallGetMeOrRegisterSenders()
    {
        var store = new RecordingQuotaStore();
        var getMeCalls = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod",
            ["Operators:telegram-bot:Enabled"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<ISendQuotaStore>(store);
        var module = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref getMeCalls);
            return Task.FromResult(777L);
        });
        services.AddOperatorCatalog(configuration, PackCallEnvironment.Prod, [module]);
        await using var provider = services.BuildServiceProvider();

        Assert.Equal(0, Volatile.Read(ref getMeCalls));
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.Null(provider.GetKeyedService<IMessageSender>(TelegramKey));
        Assert.False(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
        Assert.Equal(new[] { new OperatorRoute(ContactChannel.Telegram, "telegram-bot", true, true) { Broadcast = new("free", 30) } },
            provider.GetRequiredService<IOperatorCatalog>().Routes);
    }

    [Fact]
    public async Task WrapperWithVerifiedBotIdUsesThatIdAndTelegramIntervalForBothKeys()
    {
        var store = new RecordingQuotaStore();
        var settings = TelegramOperatorTests.Parse("prod");
        var liveBot = (Endpoint: new Uri("http://127.0.0.1:8081/bot123:token-marker/sendMessage"), BotId: 777L);
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISendQuotaStore>(store);
        services.AddTelegramOperator(settings, liveBot);
        await using var provider = services.BuildServiceProvider();
        var request = Request with { Address = "12345" };

        foreach (var key in new object[] { ContactChannel.Telegram, TelegramKey })
        {
            var sender = provider.GetRequiredKeyedService<IMessageSender>(key);
            await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(request, default));
            AssertWait(store, 777);
        }
    }

    [Fact]
    public void AddStorageRegistersPostgresQuotaStoreAndKeepsExplicitRegistration()
    {
        var services = new ServiceCollection();
        services.AddStorage("Host=localhost;Database=quota_unit_test");
        using (var provider = services.BuildServiceProvider())
            Assert.IsType<PostgresSendQuotaStore>(provider.GetRequiredService<ISendQuotaStore>());

        var explicitStore = A.Fake<ISendQuotaStore>();
        var overridden = new ServiceCollection();
        overridden.AddSingleton(explicitStore);
        overridden.AddStorage("Host=localhost;Database=quota_unit_test");
        using var overriddenProvider = overridden.BuildServiceProvider();
        Assert.Same(explicitStore, overriddenProvider.GetRequiredService<ISendQuotaStore>());
    }

    [Fact]
    public async Task PostgresQuotaStoreWrapsProviderFailuresWithSafeStableReasons()
    {
        var postgres = new PostgresException("provider-secret-marker", "ERROR", "ERROR", "42P01");
        var wait = await Assert.ThrowsAsync<SendQuotaStoreException>(() =>
            new PostgresSendQuotaStore(new FailingContextFactory(postgres)).WaitForPermitAsync(123, Interval, default));
        Assert.Equal("wait", wait.Operation);
        Assert.Equal("PostgresError:42P01", wait.Reason);
        Assert.Same(postgres, wait.InnerException);
        Assert.DoesNotContain("provider-secret-marker", wait.Message);

        var database = new NpgsqlException("provider-secret-marker");
        var pause = await Assert.ThrowsAsync<SendQuotaStoreException>(() =>
            new PostgresSendQuotaStore(new FailingContextFactory(database)).PauseAsync(123, TimeSpan.FromSeconds(1), default));
        Assert.Equal("pause", pause.Operation);
        Assert.Equal("DatabaseError", pause.Reason);
        Assert.Same(database, pause.InnerException);
        Assert.DoesNotContain("provider-secret-marker", pause.Message);

        var timeout = new TimeoutException("provider-secret-marker");
        var timedOut = await Assert.ThrowsAsync<SendQuotaStoreException>(() =>
            new PostgresSendQuotaStore(new FailingContextFactory(timeout)).WaitForPermitAsync(123, Interval, default));
        Assert.Equal("Timeout", timedOut.Reason);
        Assert.Same(timeout, timedOut.InnerException);

        var wrappedTimeout = new NpgsqlException("provider-secret-marker", new TimeoutException("provider-secret-marker"));
        var nestedTimeout = await Assert.ThrowsAsync<SendQuotaStoreException>(() =>
            new PostgresSendQuotaStore(new FailingContextFactory(wrappedTimeout)).WaitForPermitAsync(123, Interval, default));
        Assert.Equal("Timeout", nestedTimeout.Reason);
        Assert.Same(wrappedTimeout, nestedTimeout.InnerException);
    }

    [Fact]
    public async Task PostgresQuotaStorePrefersCancellationOverProviderFailure()
    {
        using var cts = new CancellationTokenSource();
        var providerError = new NpgsqlException("provider-secret-marker");
        var factory = new FailingContextFactory(providerError, cts.Cancel);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PostgresSendQuotaStore(factory).WaitForPermitAsync(123, Interval, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
    }

    private static void AssertWait(RecordingQuotaStore store, long quotaId)
    {
        Assert.NotNull(store.Wait);
        Assert.Equal(quotaId, store.Wait.Value.QuotaId);
        Assert.Equal(Interval, store.Wait.Value.Interval);
    }

    private sealed class StopAfterQuotaWait : Exception;

    private sealed class RecordingQuotaStore : ISendQuotaStore
    {
        public (long QuotaId, TimeSpan Interval)? Wait { get; private set; }
        public OperatorKey? BoundKey { get; private set; }
        public long? BoundBotId { get; private set; }

        public Task BindRouteAsync(OperatorKey key, long botId, CancellationToken ct)
        {
            BoundKey = key;
            BoundBotId = botId;
            return Task.CompletedTask;
        }

        public Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct)
        {
            Wait = (quotaId, interval);
            throw new StopAfterQuotaWait();
        }

        public Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FailingContextFactory(Exception error, Action? beforeFailure = null) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => throw error;

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            beforeFailure?.Invoke();
            return Task.FromException<AppDbContext>(error);
        }
    }
}
