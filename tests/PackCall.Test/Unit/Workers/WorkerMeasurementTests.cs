using System.Reflection;
using FakeItEasy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Services;
using PackCall.Infrastructure.Hosting;
using PackCall.Worker.Background;
using Serilog;

namespace PackCall.Core.Test;

[Collection("Measurement")]
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public sealed class WorkerMeasurementTests
{
    private readonly IDeliveryProcessingService _processor = A.Fake<IDeliveryProcessingService>(options => options.Strict());

    [Fact]
    public async Task BatchWaitIncludesCaptureJournalAndPreviousRowsButNotWallClockJump()
    {
        using var collector = new MeasurementCollector(new() { Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused" });
        long ticks = 0;
        var clock = new TestTime(() => ticks, utc: () => DateTimeOffset.UnixEpoch.AddHours(ticks));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions()), logger, new WorkerIdentity("worker"), clock);
        var rows = Enumerable.Range(0, 3).Select(_ => DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow)).ToArray();
        foreach (var row in rows) row.SetCapturedForTest("worker", DateTime.UtcNow.AddMinutes(1));
        CaptureTiming.Record(rows, clock);
        ticks += 100; // capture journal
        var processed = new List<Delivery>();
        A.CallTo(() => _processor.ProcessAsync(A<Delivery>._, A<CancellationToken>.That.Matches(ct => ct.CanBeCanceled), A<CancellationToken>._, A<Func<bool>?>._))
            .ReturnsLazily((Delivery delivery, CancellationToken _, CancellationToken shutdownCt, Func<bool>? _) =>
            {
                processed.Add(delivery);
                ticks += 200;
                if (ProcessingObservation.Current is { } observation) observation.Outcome = Outcome.TerminalPathComplete;
                return Task.CompletedTask;
            });
        var leaseClock = new TestLeaseClock();
        foreach (var row in rows) await Invoke(worker, _processor, leaseClock, row);
        var window = collector.Close()!;
        var wait = window.Histograms[new((int)Operation.BatchWait, Outcome.Success, Purpose.None)];
        Assert.Equal(100, wait.Min);
        Assert.Equal(500, wait.Max);
        Assert.Equal(900, wait.Sum);
        Assert.Equal(3, wait.Count);
        var processing = window.Histograms[new((int)Operation.ProcessingTotal, Outcome.TerminalPathComplete, Purpose.None)];
        Assert.Equal(600, processing.Sum);
        Assert.Equal(rows, processed);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task LeaseSkipOrInvalidOwnerDoesNotCallService(bool invalidOwner)
    {
        using var collector = new MeasurementCollector(new() { Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused" });
        long ticks = 0;
        var clock = new TestTime(() => ticks, utc: () => DateTimeOffset.UnixEpoch.AddHours(ticks));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions()), logger, new WorkerIdentity("worker"), clock);
        var row = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow);
        row.SetCapturedForTest(invalidOwner ? "other" : "worker", DateTime.UtcNow.AddMinutes(-1));
        await Invoke(worker, _processor, new TestLeaseClock(), row);
        A.CallTo(_processor).MustNotHaveHappened();
        var window = collector.Close()!;
        Assert.Equal(1, window.Counters[new((int)Event.ProcessingFinished, invalidOwner ? Outcome.InvalidCapture : Outcome.LeaseSkipped, Purpose.None)].Delta);
    }

    private static Task Invoke(DeliveryWorker worker, IDeliveryProcessingService processor, ILeaseClock clock, Delivery row, CancellationToken token = default) =>
        (Task)typeof(DeliveryWorker).GetMethod("ProcessCapturedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(worker, [processor, clock, row, token])!;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HostAndLeaseCancellationAreDistinct(bool host, bool afterStart)
    {
        using var collector = new MeasurementCollector(new() { Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused" });
        long ticks = 0;
        var clock = new TestTime(() => ticks, utc: () => DateTimeOffset.UnixEpoch.AddHours(ticks));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions()), logger, new WorkerIdentity("worker"), clock);
        var row = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow);
        var dbNow = DateTime.UtcNow;
        row.SetCapturedForTest("worker", dbNow.AddSeconds(host ? 60 : 5.2));
        using var cancellation = new CancellationTokenSource();
        if (host && !afterStart) cancellation.Cancel();
        A.CallTo(() => _processor.ProcessAsync(row, A<CancellationToken>.That.Matches(ct => ct.CanBeCanceled), A<CancellationToken>._, A<Func<bool>?>._))
            .ReturnsLazily((Delivery _, CancellationToken ct, CancellationToken shutdownCt, Func<bool>? _) =>
            {
                var waiting = Task.Delay(Timeout.InfiniteTimeSpan, ct);
                if (afterStart)
                {
                    cancellation.Cancel();
                    Assert.True(ct.IsCancellationRequested);
                }
                return waiting;
            });
        var task = Invoke(worker, _processor, new TestLeaseClock(() => dbNow), row, cancellation.Token);
        if (afterStart) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        else if (host) await Assert.ThrowsAsync<OperationCanceledException>(() => task);
        else await task.WaitAsync(TimeSpan.FromSeconds(5));
        A.CallTo(_processor).MustHaveHappened(host && !afterStart ? 0 : 1, Times.Exactly);
        var window = collector.Close()!;
        Assert.Equal(1, window.Counters[new((int)Event.Cancellation, host ? Outcome.Host : Outcome.Lease, Purpose.None)].Delta);
    }
}
