using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Worker.Background;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using Serilog;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public class DeliveryWorkerTests
{
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");
    private static readonly OperatorKey TelegramExtraKey = new(ContactChannel.Telegram, "telegram-extra");
    private static readonly OperatorKey EmailKey = new(ContactChannel.Email, "EmailMockAgnostic");
    private static readonly OperatorKey ProbeKey = new("probe", "probe-demo");

    private static readonly OperatorKey SharedEmail = new(ContactChannel.Email, "SharedEmail");
    private static readonly OperatorKey SharedProbe = new("probe", "SharedProbe");
    private static readonly OperatorKey IsolatedA = new(ContactChannel.Email, "IsolatedA");
    private static readonly OperatorKey IsolatedB = new(ContactChannel.Email, "IsolatedB");
    private static readonly OperatorKey IsolatedC = new("probe", "IsolatedC");
    private static readonly OperatorKey DisabledKey = new(ContactChannel.Email, "Disabled");
    private static readonly OperatorKey UnavailableKey = new(ContactChannel.Email, "Unavailable");

    private static DeliveryWorker CreateWorker(IServiceProvider provider, IOptions<DeliveryWorkerOptions> options, ILogger logger,
        IChannelOperatorAvailability? operators = null, IOperatorCatalog? catalog = null) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), options, logger, operators: operators, catalog: catalog);

    private static DeliveryWorkerOptions WorkerOptions(int parallelism, int batchSize = 1, TimeSpan? idle = null,
        TimeSpan? recovery = null, TimeSpan? error = null) => new()
    {
        Parallelism = parallelism,
        BatchSize = batchSize,
        LockDuration = TimeSpan.FromSeconds(10),
        IdleDelay = idle ?? TimeSpan.FromMilliseconds(10),
        RecoveryInterval = recovery ?? TimeSpan.FromMilliseconds(10),
        ErrorDelay = error ?? TimeSpan.FromMilliseconds(10)
    };

    private static string SetKey(IReadOnlySet<OperatorKey>? set) => set is null
        ? "null"
        : string.Join(",", set.OrderBy(key => key.Channel, StringComparer.Ordinal)
            .ThenBy(key => key.Name, StringComparer.Ordinal).Select(key => $"{key.Channel}/{key.Name}"));

    [Fact]
    public async Task Worker_CapturesProcessesAndRecoversWithAnAssignedId()
    {
        var processor = new RecordingProcessor();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<RecordingProcessor>())
            .BuildServiceProvider();
        var options = WorkerOptions(parallelism: 1, batchSize: 1);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider, Options.Create(options), logger);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var capturedWorkerId = await processor.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await processor.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(string.IsNullOrWhiteSpace(capturedWorkerId));
            Assert.Equal(1, processor.RequestedBatchSize);
            Assert.Null(processor.RequestedAllowed);
            Assert.Equal(DeliveryStatus.InProgress, processor.ProcessedStatus);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(1, 10, true)]
    [InlineData(2, 1, true)]
    [InlineData(2, 3, false)]
    [InlineData(3, 1, true)]
    public async Task Worker_ProcessesJsonConfiguredBatchesWithLimitedParallelism(int parallelism, int batchSize, bool telegramEnabled)
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes($$"""
            { "DeliveryWorker": { "Parallelism": {{parallelism}}, "BatchSize": {{batchSize}} } }
            """));
        using var configuration = new ConfigurationManager();
        configuration.AddJsonStream(json);
        var processor = new BatchProcessor(parallelism, batchSize);
        var routes = new List<OperatorRoute>
        {
            new(ContactChannel.Email, EmailKey.Name, true),
            new(ContactChannel.Email, "Disabled", false),
            new(ProbeKey.Channel, ProbeKey.Name, true)
        };
        if (telegramEnabled)
        {
            routes.Add(new OperatorRoute(TelegramKey.Channel, TelegramKey.Name, true, RequiresIsolation: true));
            routes.Add(new OperatorRoute(TelegramExtraKey.Channel, TelegramExtraKey.Name, true, RequiresIsolation: true));
        }
        var readyKeys = routes.Where(route => route.Enabled).Select(route => new OperatorKey(route.Channel, route.Name)).ToArray();
        var sharedSet = routes.Where(route => route.Enabled && !route.RequiresIsolation)
            .Select(route => new OperatorKey(route.Channel, route.Name)).ToHashSet();
        var fullSet = readyKeys.ToHashSet();
        var isolatedSets = routes.Where(route => route.Enabled && route.RequiresIsolation)
            .Select(route => (IReadOnlySet<OperatorKey>)new HashSet<OperatorKey>
                { new(route.Channel, route.Name) }).ToArray();
        List<HashSet<OperatorKey>> expectedFirstCalls;
        if (parallelism == 1)
            expectedFirstCalls = [fullSet];
        else if (isolatedSets.Length == 0)
            expectedFirstCalls = [.. Enumerable.Repeat(sharedSet, parallelism)];
        else
        {
            expectedFirstCalls = [];
            var isolatedLanes = parallelism - 1;
            for (var lane = 0; lane < isolatedLanes; lane++)
            {
                if (isolatedSets.Length >= isolatedLanes)
                    expectedFirstCalls.Add((HashSet<OperatorKey>)isolatedSets[lane]);
                else if (lane < isolatedSets.Length)
                    expectedFirstCalls.Add((HashSet<OperatorKey>)isolatedSets[lane]);
                else
                    expectedFirstCalls.Add(sharedSet);
            }
            expectedFirstCalls.Add(sharedSet);
        }
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .Configure<DeliveryWorkerOptions>(configuration.GetSection(DeliveryWorkerOptions.SectionName))
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider, provider.GetRequiredService<IOptions<DeliveryWorkerOptions>>(), logger,
            operators: TestOperators.ForPairs(readyKeys), catalog: new TestCatalog([.. routes]));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.AllLanesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(parallelism, processor.Lanes.Count);
            Assert.Equal(expectedFirstCalls.Select(set => SetKey(set)).Order(),
                processor.Lanes.Select(lane => SetKey(lane)).Order());
            Assert.All(expectedFirstCalls, set => Assert.DoesNotContain(DisabledKey, set));

            processor.ContinueProcessing.TrySetResult();
            await processor.AllProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(parallelism * batchSize + 1, processor.ProcessedIds.Count);
            Assert.Equal(processor.Captured.Select(delivery => delivery.Id).Order(), processor.ProcessedIds.Order());
            Assert.All(processor.RequestedBatchSizes, size => Assert.Equal(batchSize, size));
            Assert.All(processor.ConcurrentProcessingCounts, count => Assert.InRange(count, 1, parallelism));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_ReadsPairReadinessWhenExecutionStarts()
    {
        var processor = new BatchProcessor(2, 1);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var availability = new MutableOperators();
        var catalog = new TestCatalog(
            new OperatorRoute(ContactChannel.Email, EmailKey.Name, true),
            new OperatorRoute(ContactChannel.Telegram, TelegramKey.Name, true, RequiresIsolation: true));
        using var worker = CreateWorker(provider, Options.Create(WorkerOptions(parallelism: 2)), logger,
            operators: availability, catalog: catalog);
        // Готовность читается в ExecuteAsync после подготовки отправителей, а не в конструкторе.
        availability.Enabled = true;

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.AllLanesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(processor.Lanes, lane => lane is not null && lane.SetEquals(new[] { TelegramKey }));
            Assert.Single(processor.Lanes, lane => lane is not null && lane.SetEquals(new[] { EmailKey }));
            processor.ContinueProcessing.TrySetResult();
            await processor.AllProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public async Task Worker_WithoutCatalogAndAvailabilityPassesNullAllowedSet(int parallelism)
    {
        var processor = new BatchProcessor(parallelism, 1);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider, Options.Create(WorkerOptions(parallelism: parallelism)), logger);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.AllLanesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(parallelism, processor.Lanes.Count);
            Assert.All(processor.Lanes, allowed => Assert.Null(allowed));
            processor.ContinueProcessing.TrySetResult();
            await processor.AllProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public async Task Worker_WithoutCatalogRejectsProvidedAvailability(int parallelism)
    {
        var processor = new BatchProcessor(parallelism, 1);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider, Options.Create(WorkerOptions(parallelism: parallelism)), logger,
            operators: new TestOperators(ContactChannel.Email, ContactChannel.Telegram));

        var error = await Record.ExceptionAsync(async () =>
        {
            await worker.StartAsync(CancellationToken.None);
            if (worker.ExecuteTask is { } execute)
                await execute;
        });
        Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(nameof(IOperatorCatalog), error!.Message);
        Assert.Empty(processor.Lanes);
    }

    [Theory]
    [InlineData(1, true, 2)]
    [InlineData(2, true, 2)]
    [InlineData(64, true, 2)]
    [InlineData(1, false, 2)]
    [InlineData(2, false, 2)]
    [InlineData(64, false, 2)]
    [InlineData(2, true, 0)]
    [InlineData(64, true, 0)]
    [InlineData(2, true, 1)]
    [InlineData(64, true, 1)]
    [InlineData(2, true, 3)]
    public async Task Worker_AllocatesReadyGroupsByIsolationProperty(int parallelism, bool hasShared, int isolatedCount)
    {
        var isolatedDefinitions = new[] { IsolatedA, IsolatedB, IsolatedC };
        var readyKeys = new List<OperatorKey>();
        var routes = new List<OperatorRoute>
        {
            new(DisabledKey.Channel, DisabledKey.Name, false),
            new(UnavailableKey.Channel, UnavailableKey.Name, true, RequiresIsolation: hasShared)
        };
        if (hasShared)
        {
            routes.Add(new OperatorRoute(SharedEmail.Channel, SharedEmail.Name, true));
            routes.Add(new OperatorRoute(SharedProbe.Channel, SharedProbe.Name, true));
            readyKeys.Add(SharedEmail);
            readyKeys.Add(SharedProbe);
        }
        var isolated = isolatedDefinitions.Take(isolatedCount).ToArray();
        foreach (var key in isolated)
        {
            routes.Add(new OperatorRoute(key.Channel, key.Name, true, RequiresIsolation: true));
            readyKeys.Add(key);
        }
        var sharedSet = new HashSet<OperatorKey>();
        if (hasShared)
        {
            sharedSet.Add(SharedEmail);
            sharedSet.Add(SharedProbe);
        }
        var expected = new List<string>();
        if (parallelism == 1)
            expected.Add(SetKey(readyKeys.ToHashSet()));
        else if (hasShared)
        {
            var isolatedLanes = parallelism - 1;
            for (var lane = 0; lane < isolatedLanes; lane++)
            {
                if (isolated.Length >= isolatedLanes)
                    expected.Add(SetKey(new HashSet<OperatorKey> { isolated[lane] }));
                else if (lane < isolated.Length)
                    expected.Add(SetKey(new HashSet<OperatorKey> { isolated[lane] }));
                else
                    expected.Add(SetKey(sharedSet));
            }
            expected.Add(SetKey(sharedSet));
        }
        else
        {
            for (var lane = 0; lane < parallelism; lane++)
                expected.Add(lane < isolated.Length
                    ? SetKey(new HashSet<OperatorKey> { isolated[lane] })
                    : SetKey(new HashSet<OperatorKey>()));
        }

        var processor = new FirstRoundProcessor(parallelism);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider, Options.Create(WorkerOptions(parallelism: parallelism)), logger,
            operators: TestOperators.ForPairs([.. readyKeys]), catalog: new TestCatalog([.. routes]));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.FirstRound.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var firstRound = processor.Calls.Take(parallelism).Select(SetKey).Order().ToArray();
            Assert.Equal(expected.Order().ToArray(), firstRound);
            Assert.All(firstRound, key => Assert.DoesNotContain(SetKey(new HashSet<OperatorKey> { DisabledKey }), key));
            Assert.All(firstRound, key => Assert.DoesNotContain(SetKey(new HashSet<OperatorKey> { UnavailableKey }), key));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_RotatesGroupsAndSkipsEmptyGroupWithoutIdleDelay()
    {
        var processor = new RotationProcessor(IsolatedA);
        var routes = new[]
        {
            new OperatorRoute(SharedEmail.Channel, SharedEmail.Name, true),
            new OperatorRoute(IsolatedA.Channel, IsolatedA.Name, true, RequiresIsolation: true),
            new OperatorRoute(IsolatedB.Channel, IsolatedB.Name, true, RequiresIsolation: true)
        };
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider,
            Options.Create(WorkerOptions(parallelism: 2, batchSize: 1, idle: TimeSpan.FromSeconds(10))), logger,
            operators: TestOperators.ForPairs(SharedEmail, IsolatedA, IsolatedB),
            catalog: new TestCatalog(routes));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.FourIsolatedCalls.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
        var isolatedSequence = processor.SnapshotCalls().Where(call => call == IsolatedA || call == IsolatedB).Take(4).ToArray();
        Assert.Equal(new OperatorKey?[] { IsolatedA, IsolatedB, IsolatedA, IsolatedB }, isolatedSequence);
        Assert.Equal(2, processor.ProcessedAtFourIsolatedCalls);
    }

    [Fact]
    public async Task Worker_WaitsIdleDelayOnlyAfterFullEmptyPass()
    {
        var processor = new EmptyPassProcessor([IsolatedA, IsolatedB]);
        var routes = new[]
        {
            new OperatorRoute(SharedEmail.Channel, SharedEmail.Name, true),
            new OperatorRoute(IsolatedA.Channel, IsolatedA.Name, true, RequiresIsolation: true),
            new OperatorRoute(IsolatedB.Channel, IsolatedB.Name, true, RequiresIsolation: true)
        };
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider,
            Options.Create(WorkerOptions(parallelism: 2, batchSize: 1, idle: TimeSpan.FromSeconds(1))), logger,
            operators: TestOperators.ForPairs(SharedEmail, IsolatedA, IsolatedB),
            catalog: new TestCatalog(routes));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.FirstPass.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            Assert.Equal(2, processor.IsolatedCalls);
            await processor.SecondPass.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(processor.IsolatedCalls >= 4);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_UsesSeparateDiScopesPerAttemptAndForRecovery()
    {
        var recorder = new ScopeRecorder();
        var services = new ServiceCollection()
            .AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(recorder)
            .AddScoped<ScopeMarker>()
            .AddScoped<IDeliveryProcessingService, ScopedProcessor>();
        using var provider = services.BuildServiceProvider();
        var routes = new[]
        {
            new OperatorRoute(SharedEmail.Channel, SharedEmail.Name, true),
            new OperatorRoute(IsolatedA.Channel, IsolatedA.Name, true, RequiresIsolation: true),
            new OperatorRoute(IsolatedB.Channel, IsolatedB.Name, true, RequiresIsolation: true)
        };
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider,
            Options.Create(WorkerOptions(parallelism: 2, batchSize: 1, idle: TimeSpan.FromMilliseconds(15),
                recovery: TimeSpan.FromMilliseconds(20), error: TimeSpan.FromMilliseconds(15))), logger,
            operators: TestOperators.ForPairs(SharedEmail, IsolatedA, IsolatedB),
            catalog: new TestCatalog(routes));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((recorder.Captures.Count < 6 || recorder.Processes.Count < 6 || recorder.Recoveries.Count < 2)
                   && !deadline.IsCancellationRequested)
            {
                try { await Task.Delay(20, deadline.Token); }
                catch (OperationCanceledException) { break; }
            }
            Assert.True(recorder.Captures.Count >= 6);
            Assert.True(recorder.Processes.Count >= 6);
            Assert.True(recorder.Recoveries.Count >= 2);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var captureRecords = recorder.Captures.ToArray();
        var processRecords = recorder.Processes.ToArray();
        var recoveries = recorder.Recoveries.ToArray();
        Assert.Equal(captureRecords.Length, captureRecords.Select(record => record.Scope).Distinct().Count());
        Assert.Equal(recoveries.Length, recoveries.Distinct().Count());
        var processingScopes = captureRecords.Select(record => record.Scope).ToHashSet();
        Assert.All(recoveries, scope => Assert.DoesNotContain(scope, processingScopes));
        foreach (var process in processRecords)
            Assert.Equal(process.Scope, Assert.Single(captureRecords, record => record.DeliveryId == process.DeliveryId).Scope);
        Assert.Subset(recorder.Disposed.ToHashSet(), processingScopes);
        Assert.Subset(recorder.Disposed.ToHashSet(), recoveries.ToHashSet());
    }

    [Fact]
    public Task Worker_ContinuesCapturedBatchAfterOperatorError() =>
        AssertWorkerContinuesCapturedBatchAfterSendFailure(new RecordingProcessor(firstSendFails: true));

    [Fact]
    public Task Worker_ContinuesCapturedBatchAfterCoreOnlySendException() =>
        AssertWorkerContinuesCapturedBatchAfterSendFailure(
            new RecordingProcessor(firstSendFails: true, coreOnlyFailure: true));

    private static async Task AssertWorkerContinuesCapturedBatchAfterSendFailure(RecordingProcessor processor)
    {
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateWorker(provider, Options.Create(WorkerOptions(parallelism: 1, batchSize: 2)), logger);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, processor.RequestedBatchSize);
            Assert.Equal(DeliveryStatus.InProgress, processor.ProcessedStatus);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Worker_RejectsNonPositiveBatchSize(int batchSize)
    {
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock()).BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();

        Assert.Throws<OptionsValidationException>(() => new DeliveryWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(WorkerOptions(parallelism: 1, batchSize: batchSize)), logger));
    }

    private sealed class BatchProcessor(int parallelism, int batchSize) : IDeliveryProcessingService
    {
        private int _batches;
        private int _started;
        private int _active;
        private int _processed;

        public ConcurrentBag<Delivery> Captured { get; } = [];
        public ConcurrentBag<Guid> ProcessedIds { get; } = [];
        public ConcurrentBag<int> RequestedBatchSizes { get; } = [];
        public ConcurrentBag<IReadOnlySet<OperatorKey>?> Lanes { get; } = [];
        public ConcurrentBag<int> ConcurrentProcessingCounts { get; } = [];
        public TaskCompletionSource AllLanesStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueProcessing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllProcessed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int requestedBatchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            RequestedBatchSizes.Add(requestedBatchSize);
            var batch = Interlocked.Increment(ref _batches);
            var count = batch <= parallelism ? requestedBatchSize : batch == parallelism + 1 ? 1 : 0;
            if (batch <= parallelism) Lanes.Add(allowed);
            var deliveries = new List<Delivery>();
            var now = DateTime.UtcNow;
            for (var i = 0; i < count; i++)
            {
                var delivery = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", now);
                delivery.SetCapturedForTest(workerId, now + lockDuration, now);
                deliveries.Add(delivery);
                Captured.Add(delivery);
            }

            return Task.FromResult<IReadOnlyList<Delivery>>(deliveries);
        }

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
        {
            ConcurrentProcessingCounts.Add(Interlocked.Increment(ref _active));
            try
            {
                if (Interlocked.Increment(ref _started) == parallelism)
                    AllLanesStarted.TrySetResult();

                await ContinueProcessing.Task.WaitAsync(ct);
                await Task.Yield();
                ProcessedIds.Add(delivery.Id);
                if (Interlocked.Increment(ref _processed) == parallelism * batchSize + 1)
                    AllProcessed.TrySetResult();
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class FirstRoundProcessor(int parallelism) : IDeliveryProcessingService
    {
        private int _entered;
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<IReadOnlySet<OperatorKey>?> Calls { get; } = new();
        public TaskCompletionSource FirstRound { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            Calls.Enqueue(allowed is null ? null : new HashSet<OperatorKey>(allowed));
            if (Interlocked.Increment(ref _entered) == parallelism)
            {
                FirstRound.TrySetResult();
                _gate.TrySetResult();
            }
            await _gate.Task.WaitAsync(ct);
            return [];
        }

        public Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null) => Task.CompletedTask;
        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class RotationProcessor(OperatorKey producingKey) : IDeliveryProcessingService
    {
        private readonly object _gate = new();
        private int _isolatedCalls;
        private readonly List<OperatorKey?> _calls = [];
        private readonly List<Guid> _processed = [];
        public int ProcessedAtFourIsolatedCalls { get; private set; }
        public OperatorKey?[] SnapshotCalls()
        {
            lock (_gate) return _calls.ToArray();
        }
        public TaskCompletionSource FourIsolatedCalls { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            var key = allowed is { Count: 1 } ? allowed.Single() : (OperatorKey?)null;
            lock (_gate)
            {
                _calls.Add(key);
                if (key == IsolatedA || key == IsolatedB)
                {
                    _isolatedCalls++;
                    if (_isolatedCalls == 4)
                    {
                        ProcessedAtFourIsolatedCalls = _processed.Count;
                        FourIsolatedCalls.TrySetResult();
                    }
                }
            }
            if (key != producingKey)
                return Task.FromResult<IReadOnlyList<Delivery>>([]);
            var now = DateTime.UtcNow;
            var delivery = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", now);
            delivery.SetCapturedForTest(workerId, now + lockDuration, now);
            lock (_gate) _processed.Add(delivery.Id);
            return Task.FromResult<IReadOnlyList<Delivery>>([delivery]);
        }

        public Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null) => Task.CompletedTask;
        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class EmptyPassProcessor(OperatorKey[] isolatedKeys) : IDeliveryProcessingService
    {
        private readonly object _gate = new();
        private int _isolatedCalls;
        private int _sharedCalls;
        public int IsolatedCalls { get { lock (_gate) return _isolatedCalls; } }
        public TaskCompletionSource FirstPass { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondPass { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            lock (_gate)
            {
                if (allowed is { Count: 1 } && isolatedKeys.Contains(allowed.Single()))
                {
                    _isolatedCalls++;
                    if (_isolatedCalls >= 2) FirstPass.TrySetResult();
                    if (_isolatedCalls >= 4) SecondPass.TrySetResult();
                }
                else _sharedCalls++;
            }
            return Task.FromResult<IReadOnlyList<Delivery>>([]);
        }

        public Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null) => Task.CompletedTask;
        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class ScopeMarker
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed record CaptureRecord(Guid Scope, IReadOnlySet<OperatorKey>? Allowed, Guid DeliveryId);
    private sealed record ProcessRecord(Guid Scope, Guid DeliveryId);

    private sealed class ScopeRecorder
    {
        public ConcurrentQueue<CaptureRecord> Captures { get; } = new();
        public ConcurrentQueue<ProcessRecord> Processes { get; } = new();
        public ConcurrentQueue<Guid> Recoveries { get; } = new();
        public ConcurrentBag<Guid> Disposed { get; } = [];
    }

    private sealed class ScopedProcessor(ScopeMarker marker, ScopeRecorder recorder) : IDeliveryProcessingService, IDisposable
    {
        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            var now = DateTime.UtcNow;
            var delivery = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", now);
            delivery.SetCapturedForTest(workerId, now + lockDuration, now);
            recorder.Captures.Enqueue(new CaptureRecord(marker.Id, allowed, delivery.Id));
            return Task.FromResult<IReadOnlyList<Delivery>>([delivery]);
        }

        public Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
        {
            recorder.Processes.Enqueue(new ProcessRecord(marker.Id, delivery.Id));
            return Task.CompletedTask;
        }

        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct)
        {
            recorder.Recoveries.Enqueue(marker.Id);
            return Task.FromResult(0);
        }

        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
        public void Dispose() => recorder.Disposed.Add(marker.Id);
    }

    private sealed class RecordingProcessor(bool firstSendFails = false, bool coreOnlyFailure = false,
        bool captureConnectionLoss = false) : IDeliveryProcessingService
    {
        private int _captured;
        private Guid _failedDeliveryId;

        public int CaptureCalls;

        public TaskCompletionSource<string> Processed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Recovered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RequestedBatchSize { get; private set; }
        public IReadOnlySet<OperatorKey>? RequestedAllowed { get; private set; }
        public DeliveryStatus ProcessedStatus { get; private set; }

        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            CaptureCalls++;
            if (captureConnectionLoss)
                throw new NpgsqlException("injected_connection_loss");
            RequestedBatchSize = batchSize;
            RequestedAllowed = allowed;
            if (Interlocked.Exchange(ref _captured, 1) != 0)
                return Task.FromResult<IReadOnlyList<Delivery>>([]);

            var now = DateTime.UtcNow;
            var delivery = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", now);
            delivery.SetCapturedForTest(workerId, now + lockDuration, now);
            if (!firstSendFails)
                return Task.FromResult<IReadOnlyList<Delivery>>([delivery]);

            var first = DeliveryTestData.CreateDelivery(delivery.CampaignId, Guid.NewGuid(), "first@example.com", now);
            first.SetCapturedForTest(workerId, now + lockDuration, now);
            _failedDeliveryId = first.Id;
            return Task.FromResult<IReadOnlyList<Delivery>>([first, delivery]);
        }

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
        {
            if (delivery.Id == _failedDeliveryId)
                throw coreOnlyFailure ? new CoreOnlySendException() : new TestOperatorProtocolException();

            ProcessedStatus = delivery.DeliveryStatus;
            await Recovered.Task.WaitAsync(ct);
            Processed.TrySetResult(delivery.WorkerId!);
        }

        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct)
        {
            Recovered.TrySetResult();
            return Task.FromResult(0);
        }

        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) =>
            Task.FromResult(false);
    }

    private sealed class CoreOnlySendException() : SendException("CoreOnlyFailure", Outcome.Protocol);

    [Fact]
    public async Task Worker_StopsCaptureAndRecoveryWhileDbUnavailable()
    {
        var processor = new RecordingProcessor();
        var gate = new DbAvailabilityGate();
        gate.MarkUnavailable();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<RecordingProcessor>())
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(WorkerOptions(parallelism: 1, batchSize: 1)), logger, gate: gate);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(150);
            Assert.Equal(0, processor.CaptureCalls);
            Assert.False(processor.Recovered.Task.IsCompleted);
            gate.MarkAvailable();
            await processor.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_MarksDbUnavailableOnConnectionLossAndStopsCapture()
    {
        var processor = new RecordingProcessor(captureConnectionLoss: true);
        var gate = new DbAvailabilityGate();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<RecordingProcessor>())
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(WorkerOptions(parallelism: 1, batchSize: 1)), logger, gate: gate);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (gate.IsAvailable)
                await Task.Delay(10, deadline.Token);
            var calls = processor.CaptureCalls;
            await Task.Delay(150);
            // Новые захваты прекращены до проверенного восстановления связи.
            Assert.Equal(calls, processor.CaptureCalls);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_StopAsync_GivesStartedCallGraceAndStopsNewCaptures()
    {
        var processor = new GraceProcessor();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<GraceProcessor>())
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(WorkerOptions(parallelism: 1, batchSize: 1)), logger);

        await worker.StartAsync(CancellationToken.None);
        await processor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = worker.StopAsync(CancellationToken.None);
        await Task.Delay(150);
        // Новые захваты прекращены, начатый вызов ещё допущен до общего срока.
        Assert.Equal(1, processor.CaptureCalls);
        Assert.False(stop.IsCompleted);
        processor.Release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(processor.Cancelled);
    }

    [Fact]
    public async Task Worker_StopAsync_InterruptsCallsAfterCommonDeadline()
    {
        var processor = new GraceProcessor();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<GraceProcessor>())
            .BuildServiceProvider();
        var options = WorkerOptions(parallelism: 1, batchSize: 1);
        options.ShutdownCallTimeout = TimeSpan.FromMilliseconds(200);
        options.ShutdownWriteTimeout = TimeSpan.FromMilliseconds(100);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options), logger);

        await worker.StartAsync(CancellationToken.None);
        await processor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(processor.Cancelled);
        Assert.Equal(1, processor.CaptureCalls);
    }

    [Fact]
    public async Task Worker_StopAsync_GraceCoversParallelCalls()
    {
        var processor = new GraceProcessor(parallel: true);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<GraceProcessor>())
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(WorkerOptions(parallelism: 2, batchSize: 1)), logger);

        await worker.StartAsync(CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (processor.EnteredCount < 2)
            await Task.Delay(10, deadline.Token);
        var stop = worker.StopAsync(CancellationToken.None);
        await Task.Delay(150);
        var calls = processor.CaptureCalls;
        await Task.Delay(150);
        // Новые захваты прекращены во всех циклах, начатые вызовы допущены до общего срока.
        Assert.Equal(calls, processor.CaptureCalls);
        processor.Release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(processor.Cancelled);
    }

    private sealed class GraceProcessor(bool parallel = false) : IDeliveryProcessingService
    {
        private int _captured;
        public int CaptureCalls;
        public bool Cancelled;
        public int EnteredCount;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            CaptureCalls++;
            if (!parallel && Interlocked.Exchange(ref _captured, 1) != 0)
                return Task.FromResult<IReadOnlyList<Delivery>>([]);
            var now = DateTime.UtcNow;
            var delivery = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", now);
            delivery.SetCapturedForTest(workerId, now + lockDuration, now);
            return Task.FromResult<IReadOnlyList<Delivery>>([delivery]);
        }

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
        {
            Interlocked.Increment(ref EnteredCount);
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }

        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class MutableOperators : IChannelOperatorAvailability
    {
        public bool Enabled { get; set; }
        public bool HasOperator(string channel) => Enabled;
        public bool IsReady(OperatorKey key) => Enabled;
    }
}
