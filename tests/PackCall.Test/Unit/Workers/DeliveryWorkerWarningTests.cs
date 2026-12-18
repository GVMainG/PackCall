using System.Collections.Concurrent;
using System.Reflection;
using FakeItEasy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PackCall.Core.Entities;
using PackCall.Core.Services;
using PackCall.Infrastructure.Hosting;
using PackCall.Worker.Background;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace PackCall.Core.Test;

// Pins the operator-facing Russian warning text produced by DeliveryWorker. The
// RUN-6 acceptance script waits for the lease-cancellation marker
// "истекает; доставка" in the worker log, so a valid-UTF-8 but wrong re-encode
// must fail here instead of silently breaking acceptance.
[Collection("Measurement")]
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public sealed class DeliveryWorkerWarningTests
{
    private readonly IDeliveryProcessingService _processor = A.Fake<IDeliveryProcessingService>(options => options.Strict());

    [Fact]
    public async Task InvalidCaptureWarningIsReadableRussian()
    {
        var sink = new CaptureSink();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var worker = CreateWorker(services, sink);
        var row = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow);
        row.SetCapturedForTest("other", DateTime.UtcNow.AddMinutes(1));

        await Invoke(worker, _processor, new TestLeaseClock(), row, CancellationToken.None);

        Assert.Contains(sink.Messages, message =>
            message.Contains("Захваченная доставка") && message.Contains("не закреплена за воркером"));
    }

    [Fact]
    public async Task ExpiredLeaseWarningIsReadableRussian()
    {
        var sink = new CaptureSink();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var worker = CreateWorker(services, sink);
        var row = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow);
        row.SetCapturedForTest("worker", DateTime.UtcNow.AddMinutes(-1));

        await Invoke(worker, _processor, new TestLeaseClock(), row, CancellationToken.None);

        Assert.Contains(sink.Messages, message =>
            message.Contains("Закрепление доставки") && message.Contains("истекает до начала обработки"));
    }

    [Fact]
    public async Task LeaseCancellationWarningIsReadableRussian()
    {
        var sink = new CaptureSink();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var worker = CreateWorker(services, sink);
        var row = DeliveryTestData.CreateDelivery(Guid.NewGuid(), Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow);
        var dbNow = DateTime.UtcNow;
        row.SetCapturedForTest("worker", dbNow.AddSeconds(5.2));

        A.CallTo(() => _processor.ProcessAsync(row, A<CancellationToken>.That.Matches(ct => ct.CanBeCanceled)))
            .ReturnsLazily((Delivery _, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        await Invoke(worker, _processor, new TestLeaseClock(() => dbNow), row, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        A.CallTo(_processor).MustHaveHappenedOnceExactly();

        Assert.Contains(sink.Messages, message =>
            message.Contains("Время закрепления доставки") && message.Contains("истекает; доставка"));
    }

    private static DeliveryWorker CreateWorker(IServiceProvider services, CaptureSink sink) =>
        new(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions()),
            new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger(),
            new WorkerIdentity("worker"),
            new TestTime(() => 0, utc: () => DateTimeOffset.UnixEpoch));

    private static Task Invoke(
        DeliveryWorker worker, IDeliveryProcessingService processor, ILeaseClock clock, Delivery row, CancellationToken token) =>
        (Task)typeof(DeliveryWorker).GetMethod("ProcessCapturedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(worker, [processor, clock, row, token])!;

    private sealed class CaptureSink : ILogEventSink
    {
        private readonly ConcurrentQueue<LogEvent> _events = new();
        public IEnumerable<string> Messages => _events.ToArray().Select(entry => entry.RenderMessage());
        public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);
    }
}
