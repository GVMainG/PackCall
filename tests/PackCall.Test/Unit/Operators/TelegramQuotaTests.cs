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
    public async Task ProdWorkerRegisterWorkerAsyncCallsGetMeAndUsesVerifiedBotIdForBothKeys()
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
            ["TELEGRAM_BOT_TOKEN"] = "123:token-marker",
            ["TELEGRAM_TEST_CHAT_ID"] = "12345"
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
        var request = Request with { Address = "12345" };

        foreach (var key in new object[] { ContactChannel.Telegram, TelegramKey })
        {
            var sender = provider.GetRequiredKeyedService<IMessageSender>(key);
            await Assert.ThrowsAsync<StopAfterQuotaWait>(() => sender.SendAsync(request, default));
            AssertWait(store, 777);
        }

        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        Assert.Equal(new Uri("https://api.telegram.org/bot123:token-marker/getMe"), getMeEndpoint);
        Assert.Equal(cts.Token, getMeToken);
    }

    [Fact]
    public async Task ProdApiCatalogDoesNotCallGetMeOrRegisterSenders()
    {
        var store = new RecordingQuotaStore();
        var getMeCalls = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_TEST_CHAT_ID"] = "12345"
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
        Assert.Equal(new[] { new OperatorRoute(ContactChannel.Telegram, "telegram-bot", true) },
            provider.GetRequiredService<IOperatorCatalog>().Routes);
    }

    [Fact]
    public async Task WrapperWithVerifiedBotIdUsesThatIdAndTelegramIntervalForBothKeys()
    {
        var store = new RecordingQuotaStore();
        var settings = TelegramOperatorTests.Parse("prod", chatId: "12345");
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
