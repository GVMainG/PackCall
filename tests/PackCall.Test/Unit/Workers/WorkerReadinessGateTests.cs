using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators;
using PackCall.Worker.Background;

namespace PackCall.Core.Test;

// E09-REQ-19/20: готовность отправителей включённых пар до первого захвата, области DI и отмена.
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public sealed class WorkerReadinessGateTests
{
    private static readonly OperatorKey HealthyKey = new(ContactChannel.Email, "EmailMockAgnostic");
    private static readonly OperatorKey BrokenKey = new(ContactChannel.Email, "EmailMockAgnosticHttp");

    private static ServiceProvider Provider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static WorkerReadinessGate Gate(IServiceProvider provider, params OperatorKey[] keys) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), new ConfiguredOperators(keys));

    private static void AddSender(IServiceCollection services, object key) =>
        services.AddKeyedSingleton<IMessageSender>(key, new TestSender());

    private static SendRequest Request() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ContactChannel.Email, "user@example.test", "text");

    [Theory]
    [InlineData("missing")]
    [InlineData("channel")]
    [InlineData("other")]
    public async Task MissingOrForeignKeySenderRejectsReadinessNamingThePair(string kind)
    {
        await using var provider = Provider(services =>
        {
            AddSender(services, HealthyKey);
            if (kind == "channel") AddSender(services, ContactChannel.Email);
            if (kind == "other") AddSender(services, new OperatorKey(ContactChannel.Email, "OtherOperator"));
        });

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            Gate(provider, HealthyKey, BrokenKey).StartingAsync(default));

        Assert.Contains("email/EmailMockAgnosticHttp", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task NullSenderFactoryIsRejectedAsUnavailableForPair()
    {
        await using var provider = Provider(services =>
        {
            AddSender(services, HealthyKey);
            services.AddKeyedSingleton<IMessageSender>(BrokenKey, (_, _) => null!);
        });

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            Gate(provider, HealthyKey, BrokenKey).StartingAsync(default));

        Assert.Contains("email/EmailMockAgnosticHttp", error.Message);
        Assert.Contains("no IMessageSender", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task DuplicateSenderCountsAllRegistrationsForExactPair()
    {
        var created = 0;
        await using var provider = Provider(services =>
        {
            AddSender(services, HealthyKey);
            services.AddKeyedSingleton<IMessageSender>(BrokenKey, (_, _) =>
            {
                Interlocked.Increment(ref created);
                return new TestSender();
            });
            services.AddKeyedSingleton<IMessageSender>(BrokenKey, (_, _) =>
            {
                Interlocked.Increment(ref created);
                return new TestSender();
            });
        });

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            Gate(provider, HealthyKey, BrokenKey).StartingAsync(default));

        Assert.Contains("email/EmailMockAgnosticHttp", error.Message);
        Assert.Contains("2", error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(2, Volatile.Read(ref created));
    }

    [Fact]
    public async Task MissingDependencyFailsReadinessForPairWithOtherHealthyPair()
    {
        await using var provider = Provider(services =>
        {
            AddSender(services, HealthyKey);
            services.AddKeyedSingleton<IMessageSender>(BrokenKey,
                (provider, _) => new DependencySender(provider.GetRequiredService<MissingDependency>()));
        });

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            Gate(provider, HealthyKey, BrokenKey).StartingAsync(default));

        Assert.Contains("email/EmailMockAgnosticHttp", error.Message);
        Assert.Contains(nameof(InvalidOperationException), error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task FailingFactoryDoesNotLeakConfigurationValues()
    {
        const string secret = "configuration-secret-marker";
        await using var provider = Provider(services =>
        {
            AddSender(services, HealthyKey);
            services.AddKeyedSingleton<IMessageSender>(BrokenKey,
                (_, _) => throw new InvalidOperationException(secret));
        });

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            Gate(provider, HealthyKey, BrokenKey).StartingAsync(default));

        Assert.Contains("email/EmailMockAgnosticHttp", error.Message);
        Assert.Contains(nameof(InvalidOperationException), error.Message);
        Assert.DoesNotContain(secret, error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task DisabledModuleRegistersAndInitializesNothingWhileHealthyPairPasses()
    {
        var healthy = new CountingModule(HealthyKey)
        {
            RegisterAction = services => AddSender(services, HealthyKey)
        };
        var disabled = new CountingModule(BrokenKey, enabled: false)
        {
            RegisterAction = services =>
            {
                services.AddKeyedSingleton<IMessageSender>(BrokenKey, new FailingSender());
                services.AddKeyedSingleton<IWorkerOperatorInitializer>(BrokenKey, new FailingInitializer());
            }
        };
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test"
        }).Build();
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, [healthy, disabled]);

        Assert.Equal(1, healthy.RegisterCalls);
        Assert.Equal(0, disabled.RegisterCalls);
        Assert.DoesNotContain(services, descriptor => Equals(descriptor.ServiceKey, BrokenKey));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Assert.Null(provider.GetKeyedService<IMessageSender>(BrokenKey));
        Assert.Empty(provider.GetKeyedServices<IWorkerOperatorInitializer>(BrokenKey));

        await Gate(provider, provider.GetRequiredService<ConfiguredOperators>().Keys.ToArray())
            .StartingAsync(default);
        Assert.Equal(new[] { HealthyKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.IsType<TestSender>(provider.GetRequiredKeyedService<IMessageSender>(HealthyKey));
    }

    [Fact]
    public async Task ScopedSenderResolvesInOwnScopeIsDisposedAndNotSharedBetweenLaterScopes()
    {
        var log = new LifetimeLog();
        await using var provider = Provider(services =>
        {
            services.AddSingleton(log);
            services.AddScoped<ScopedContext>();
            services.AddKeyedScoped<IMessageSender>(HealthyKey,
                (provider, _) => new ScopedSender(provider.GetRequiredService<ScopedContext>(), log));
            services.AddKeyedScoped<IMessageSender>(BrokenKey,
                (provider, _) => new ScopedSender(provider.GetRequiredService<ScopedContext>(), log));
        });

        await Gate(provider, HealthyKey, BrokenKey).StartingAsync(default);

        Assert.Equal(2, log.Contexts.Count);
        Assert.Equal(2, log.Senders.Count);
        Assert.All(log.Contexts, context => Assert.True(context.Disposed));
        Assert.All(log.Senders, sender => Assert.True(sender.Disposed));
        await using (var first = provider.CreateAsyncScope())
        await using (var second = provider.CreateAsyncScope())
        {
            var firstSender = Assert.IsType<ScopedSender>(first.ServiceProvider.GetRequiredKeyedService<IMessageSender>(HealthyKey));
            var secondSender = Assert.IsType<ScopedSender>(second.ServiceProvider.GetRequiredKeyedService<IMessageSender>(HealthyKey));
            Assert.NotSame(firstSender, secondSender);
            Assert.NotSame(firstSender.Context, secondSender.Context);
            Assert.NotEqual(firstSender.Context.Id, secondSender.Context.Id);
            Assert.False(firstSender.Disposed);
            Assert.False(secondSender.Disposed);
            Assert.False(firstSender.Context.Disposed);
            Assert.False(secondSender.Context.Disposed);
            Assert.Equal(SendResult.Success(), await firstSender.SendAsync(Request(), default));
            Assert.Equal(SendResult.Success(), await secondSender.SendAsync(Request(), default));
        }
    }

    [Fact]
    public async Task SingletonCapturingScopedDependencyIsRejectedBeforeReadiness()
    {
        await using var provider = Provider(services =>
        {
            services.AddScoped<ScopedContext>();
            services.AddKeyedSingleton<IMessageSender>(HealthyKey,
                (provider, _) => new ScopedSender(provider.GetRequiredService<ScopedContext>(), new LifetimeLog()));
        });

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            Gate(provider, HealthyKey).StartingAsync(default));

        Assert.Contains("email/EmailMockAgnostic", error.Message);
        Assert.Contains(nameof(InvalidOperationException), error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task HostRunsCaptureOnlyAfterLastInitializerCompletes()
    {
        var firstPrepared = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new CaptureProbe();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
        var services = builder.Services;
        services.AddSingleton(new ConfiguredOperators([HealthyKey, BrokenKey]));
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(HealthyKey, new DelegateInitializer(_ =>
        {
            firstPrepared = true;
            return Task.CompletedTask;
        }));
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(BrokenKey, new DelegateInitializer(async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        }));
        AddSender(services, HealthyKey);
        AddSender(services, BrokenKey);
        services.AddHostedService<WorkerReadinessGate>();
        services.AddSingleton<IHostedService>(capture);
        using var host = builder.Build();

        var start = host.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(firstPrepared);
        Assert.False(start.IsCompleted);
        Assert.Equal(0, capture.Calls);
        release.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, capture.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task HostStopDuringLastInitializerCancelsWaitWithoutCapture()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new CaptureProbe();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
        var services = builder.Services;
        services.AddSingleton(new ConfiguredOperators([HealthyKey, BrokenKey]));
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(HealthyKey,
            new DelegateInitializer(_ => Task.CompletedTask));
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(BrokenKey, new DelegateInitializer(async ct =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException error)
            {
                observed.TrySetResult(error.CancellationToken);
                throw;
            }
        }));
        AddSender(services, HealthyKey);
        AddSender(services, BrokenKey);
        services.AddHostedService<WorkerReadinessGate>();
        services.AddSingleton<IHostedService>(capture);
        using var host = builder.Build();

        using var stop = new CancellationTokenSource();
        var start = host.StartAsync(stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, capture.Calls);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        var token = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(0, capture.Calls);
        await StopQuietlyAsync(host);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostRejectsMissingSenderBeforeStartingCapture(bool nullFactory)
    {
        var capture = new CaptureProbe();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
        var services = builder.Services;
        services.AddSingleton(new ConfiguredOperators([HealthyKey]));
        if (nullFactory)
            services.AddKeyedSingleton<IMessageSender>(HealthyKey, (_, _) => null!);
        services.AddHostedService<WorkerReadinessGate>();
        services.AddSingleton<IHostedService>(capture);
        using var host = builder.Build();

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => host.StartAsync());

        Assert.Contains("email/EmailMockAgnostic", error.Message);
        Assert.Equal(0, capture.Calls);
        await StopQuietlyAsync(host);
    }

    private static async Task StopQuietlyAsync(IHost host)
    {
        try
        {
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
        }
    }

    private sealed class TestSender : IMessageSender
    {
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
            Task.FromResult(SendResult.Success());
    }

    private sealed class FailingSender : IMessageSender
    {
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Disabled sender must not be used.");
    }

    private sealed class FailingInitializer : IWorkerOperatorInitializer
    {
        public Task PrepareAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Disabled initializer must not be called.");
    }

    private sealed class DependencySender(MissingDependency dependency) : IMessageSender
    {
        public MissingDependency Dependency { get; } = dependency;
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
            Task.FromResult(SendResult.Success());
    }

    private sealed class MissingDependency;

    private sealed class DelegateInitializer(Func<CancellationToken, Task> prepare) : IWorkerOperatorInitializer
    {
        public Task PrepareAsync(CancellationToken ct) => prepare(ct);
    }

    private sealed class CaptureProbe : IHostedService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task StartAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class CountingModule(OperatorKey key, bool enabled = true) : IOperatorModule
    {
        public int RegisterCalls;
        public Action<IServiceCollection>? RegisterAction { get; init; }
        public OperatorKey Key { get; } = key;
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } =
            [PackCallEnvironment.Test, PackCallEnvironment.Prod];

        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment) =>
            new(enabled, null);

        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            Interlocked.Increment(ref RegisterCalls);
            RegisterAction?.Invoke(services);
            return Task.CompletedTask;
        }
    }

    private sealed class LifetimeLog
    {
        public List<ScopedContext> Contexts { get; } = [];
        public List<ScopedSender> Senders { get; } = [];
    }

    private sealed class ScopedContext(LifetimeLog log) : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool Disposed { get; private set; }
        public void Dispose()
        {
            Disposed = true;
            lock (log) log.Contexts.Add(this);
        }
    }

    private sealed class ScopedSender(ScopedContext context, LifetimeLog log) : IMessageSender, IDisposable
    {
        public ScopedContext Context { get; } = context;
        public bool Disposed { get; private set; }

        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
        {
            if (Disposed || Context.Disposed) throw new ObjectDisposedException(nameof(ScopedSender));
            return Task.FromResult(SendResult.Success());
        }

        public void Dispose()
        {
            Disposed = true;
            lock (log) log.Senders.Add(this);
        }
    }
}
