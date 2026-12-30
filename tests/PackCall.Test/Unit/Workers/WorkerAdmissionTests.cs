using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure.Hosting;
using PackCall.Worker.Background;
using Serilog;

namespace PackCall.Core.Test;

// #178 (3.1.2): остановка и потеря связи во время проверки срока закрепления не допускают новую попытку.
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public class WorkerAdmissionTests
{
    private static DeliveryWorkerOptions WorkerOptions(int batchSize = 1) => new()
    {
        Parallelism = 1,
        BatchSize = batchSize,
        LockDuration = TimeSpan.FromSeconds(30),
        IdleDelay = TimeSpan.FromMilliseconds(10),
        RecoveryInterval = TimeSpan.FromMilliseconds(10),
        ErrorDelay = TimeSpan.FromMilliseconds(10)
    };

    private static (ServiceProvider Provider, DeliveryWorker Worker) CreateWorker(
        AdmissionProcessor processor, ILeaseClock clock, DbAvailabilityGate gate, int batchSize = 1)
    {
        var provider = new ServiceCollection().AddSingleton(clock)
            .AddSingleton(processor)
            .AddScoped<IDeliveryProcessingService>(services => services.GetRequiredService<AdmissionProcessor>())
            .BuildServiceProvider();
        var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(WorkerOptions(batchSize)), new LoggerConfiguration().CreateLogger(), gate: gate);
        return (provider, worker);
    }

    [Fact]
    public async Task StopDuringLeaseCheck_DoesNotEnterService()
    {
        var processor = new AdmissionProcessor(batchSize: 1);
        var clock = new GatedLeaseClock();
        var (provider, worker) = CreateWorker(processor, clock, new DbAvailabilityGate());
        await using (provider)
        {
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, processor.CaptureCalls);
                var stop = worker.StopAsync(CancellationToken.None);
                clock.Release.TrySetResult();
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, processor.EnteredCount);
            }
            finally
            {
                clock.Release.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task GateClosedDuringLeaseCheck_DoesNotEnterService()
    {
        var processor = new AdmissionProcessor(batchSize: 1);
        var clock = new GatedLeaseClock();
        var gate = new DbAvailabilityGate();
        var (provider, worker) = CreateWorker(processor, clock, gate);
        await using (provider)
        {
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, processor.CaptureCalls);
                gate.MarkUnavailable();
                clock.Release.TrySetResult();
                await Task.Delay(150);
                Assert.Equal(0, processor.EnteredCount);
                Assert.Equal(1, processor.CaptureCalls);
            }
            finally
            {
                clock.Release.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task StopDuringFirstDelivery_SkipsRestOfBatch()
    {
        var processor = new AdmissionProcessor(batchSize: 2, blockFirst: true);
        var (provider, worker) = CreateWorker(processor, new TestLeaseClock(), new DbAvailabilityGate(), batchSize: 2);
        await using (provider)
        {
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await processor.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var stop = worker.StopAsync(CancellationToken.None);
                processor.ReleaseFirst.TrySetResult();
                await processor.FirstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(processor.Processed);
                Assert.Equal(processor.FirstId, processor.Processed[0]);
            }
            finally
            {
                processor.ReleaseFirst.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task GateClosedDuringFirstDelivery_SkipsRestOfBatch()
    {
        var processor = new AdmissionProcessor(batchSize: 2, blockFirst: true);
        var gate = new DbAvailabilityGate();
        var (provider, worker) = CreateWorker(processor, new TestLeaseClock(), gate, batchSize: 2);
        await using (provider)
        {
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await processor.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                gate.MarkUnavailable();
                processor.ReleaseFirst.TrySetResult();
                await processor.FirstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(150);
                Assert.Single(processor.Processed);
                Assert.Equal(processor.FirstId, processor.Processed[0]);
            }
            finally
            {
                processor.ReleaseFirst.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }
    }
}

internal sealed class GatedLeaseClock : ILeaseClock
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<DateTime> GetUtcNowAsync(CancellationToken ct)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(ct);
        return DateTime.UtcNow;
    }
}

internal sealed class AdmissionProcessor(int batchSize, bool blockFirst = false) : IDeliveryProcessingService
{
    private int _captureCalls;
    private int _entered;
    public int CaptureCalls => Volatile.Read(ref _captureCalls);
    public int EnteredCount => Volatile.Read(ref _entered);
    public List<Guid> Processed { get; } = [];
    public Guid FirstId { get; private set; }
    public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource FirstCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
        int size, string workerId, TimeSpan lockDuration, CancellationToken ct,
        IReadOnlySet<OperatorKey>? allowed = null)
    {
        if (Interlocked.Increment(ref _captureCalls) > 1)
            return Task.FromResult<IReadOnlyList<Delivery>>([]);
        var now = DateTime.UtcNow;
        var batch = new List<Delivery>();
        for (var i = 0; i < batchSize; i++)
        {
            var delivery = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", now);
            delivery.SetCapturedForTest(workerId, now + lockDuration, now);
            batch.Add(delivery);
        }
        FirstId = batch[0].Id;
        return Task.FromResult<IReadOnlyList<Delivery>>(batch);
    }

    public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
    {
        var number = Interlocked.Increment(ref _entered);
        lock (Processed) Processed.Add(delivery.Id);
        if (number != 1) return;
        FirstEntered.TrySetResult();
        try
        {
            if (blockFirst) await ReleaseFirst.Task.WaitAsync(ct);
        }
        finally
        {
            FirstCompleted.TrySetResult();
        }
    }

    public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => Task.FromResult(0);
    public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
}
