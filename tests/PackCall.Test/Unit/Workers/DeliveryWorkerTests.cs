using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

    [Fact]
    public async Task Worker_CapturesProcessesAndRecoversWithAnAssignedId()
    {
        var processor = new RecordingProcessor();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<RecordingProcessor>())
            .BuildServiceProvider();
        var options = Options.Create(new DeliveryWorkerOptions
        {
            Parallelism = 1,
            BatchSize = 1,
            LockDuration = TimeSpan.FromSeconds(10),
            IdleDelay = TimeSpan.FromMilliseconds(10),
            RecoveryInterval = TimeSpan.FromMilliseconds(10),
            ErrorDelay = TimeSpan.FromMilliseconds(10)
        });
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            options, logger);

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
            routes.Add(new OperatorRoute(TelegramKey.Channel, TelegramKey.Name, true));
            routes.Add(new OperatorRoute(TelegramExtraKey.Channel, TelegramExtraKey.Name, true));
        }
        var fullSet = routes.Where(route => route.Enabled)
            .Select(route => new OperatorKey(route.Channel, route.Name)).ToHashSet();
        var telegramSet = fullSet.Where(key => key.Channel == ContactChannel.Telegram).ToHashSet();
        var otherSet = fullSet.Where(key => key.Channel != ContactChannel.Telegram).ToHashSet();
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .Configure<DeliveryWorkerOptions>(configuration.GetSection(DeliveryWorkerOptions.SectionName))
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<DeliveryWorkerOptions>>(), logger,
            operators: telegramEnabled ? new TestOperators(ChannelRegistry.Names.ToArray()) : new TestOperators(ContactChannel.Email),
            catalog: new TestCatalog([.. routes]));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await processor.AllLanesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(parallelism * batchSize, processor.Captured.Count);
            if (telegramEnabled && parallelism > 1)
            {
                // Полоса 0 получает все Telegram-пары; остальные полосы — все прочие включённые пары.
                Assert.Equal(parallelism, processor.Lanes.Count);
                Assert.Single(processor.Lanes, allowed => allowed is not null && allowed.SetEquals(telegramSet));
                Assert.Equal(parallelism - 1,
                    processor.Lanes.Count(allowed => allowed is not null && allowed.SetEquals(otherSet)));
            }
            else
                Assert.All(processor.Lanes, lane =>
                {
                    Assert.NotNull(lane);
                    Assert.True(lane!.SetEquals(fullSet));
                    Assert.DoesNotContain(new OperatorKey(ContactChannel.Email, "Disabled"), lane);
                });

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
    public async Task Worker_ReadsTelegramAvailabilityWhenExecutionStarts()
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes("""
            { "DeliveryWorker": { "Parallelism": 2, "BatchSize": 1 } }
            """));
        using var configuration = new ConfigurationManager();
        configuration.AddJsonStream(json);
        var processor = new BatchProcessor(2, 1);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .Configure<DeliveryWorkerOptions>(configuration.GetSection(DeliveryWorkerOptions.SectionName))
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var availability = new MutableOperators();
        var catalog = new TestCatalog(
            new OperatorRoute(ContactChannel.Email, EmailKey.Name, true),
            new OperatorRoute(ContactChannel.Telegram, TelegramKey.Name, true));
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<DeliveryWorkerOptions>>(), logger, operators: availability,
            catalog: catalog);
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
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Worker_WithoutCatalogPassesNullAllowedSetWhenIsolationIsNotNeeded(int parallelism, bool telegramAvailable)
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes($$"""
            { "DeliveryWorker": { "Parallelism": {{parallelism}}, "BatchSize": 1 } }
            """));
        using var configuration = new ConfigurationManager();
        configuration.AddJsonStream(json);
        var processor = new BatchProcessor(parallelism, 1);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .Configure<DeliveryWorkerOptions>(configuration.GetSection(DeliveryWorkerOptions.SectionName))
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<DeliveryWorkerOptions>>(), logger,
            operators: telegramAvailable
                ? new TestOperators(ContactChannel.Email, ContactChannel.Telegram)
                : new TestOperators(ContactChannel.Email));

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

    [Fact]
    public async Task Worker_WithoutCatalogFailsWhenTelegramIsolationIsRequired()
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes("""
            { "DeliveryWorker": { "Parallelism": 2, "BatchSize": 1 } }
            """));
        using var configuration = new ConfigurationManager();
        configuration.AddJsonStream(json);
        var processor = new BatchProcessor(2, 1);
        using var provider = new ServiceCollection().AddSingleton<ILeaseClock>(new TestLeaseClock())
            .Configure<DeliveryWorkerOptions>(configuration.GetSection(DeliveryWorkerOptions.SectionName))
            .AddSingleton<IDeliveryProcessingService>(processor)
            .BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<DeliveryWorkerOptions>>(), logger,
            operators: new TestOperators(ContactChannel.Email, ContactChannel.Telegram));

        await worker.StartAsync(CancellationToken.None);
        Assert.NotNull(worker.ExecuteTask);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteTask!);
        Assert.Contains("IOperatorCatalog", error.Message);
        Assert.Empty(processor.Lanes);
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
            Options.Create(new DeliveryWorkerOptions { BatchSize = batchSize }), logger));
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

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct)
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
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions { Parallelism = 1, BatchSize = 2 }), logger);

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

    private sealed class RecordingProcessor(bool firstSendFails = false, bool coreOnlyFailure = false) : IDeliveryProcessingService
    {
        private int _captured;
        private Guid _failedDeliveryId;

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

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct)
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

    private sealed class MutableOperators : IChannelOperatorAvailability
    {
        public bool Enabled { get; set; }
        public bool HasOperator(string channel) => Enabled && channel == ContactChannel.Telegram;
    }
}
