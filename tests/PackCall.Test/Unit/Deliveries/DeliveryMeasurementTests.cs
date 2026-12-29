using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Services;
using PackCall.Core.Sending;
using PackCall.Operators;

namespace PackCall.Core.Test;

[Collection("Measurement")]
[Trait("Category", "Unit")]
[Trait("Module", "Deliveries")]
public sealed class DeliveryMeasurementTests
{
    [Theory]
    [InlineData(true, true, false, 1, Outcome.TerminalPathComplete)]
    [InlineData(false, true, false, 1, Outcome.TerminalPathComplete)]
    [InlineData(true, false, false, 1, Outcome.TerminalPathComplete)]
    [InlineData(true, true, true, 1, Outcome.TerminalPathComplete)]
    public async Task CountsConfirmationsAndFullPathSeparately(bool accepted, bool applied, bool journalFails, int terminal, Outcome finished)
    {
        using var collector = Collector();
        var fixture = await Create(accepted);
        fixture.Deliveries.CompleteHandler = () => Task.FromResult(applied);
        fixture.Journal.Fail = journalFails;
        // Ошибка журнала не отменяет сохранённый результат и не прерывает обработку.
        await fixture.Service.ProcessAsync(fixture.Delivery, default);
        var window = collector.Close()!;
        Assert.Equal(terminal, Count(window, Event.TerminalApplied, accepted ? Outcome.Sent : Outcome.Failed));
        Assert.Equal(0, Count(window, Event.TerminalApplied, accepted ? Outcome.Failed : Outcome.Sent));
        Assert.Equal(1, Count(window, Event.ProcessingFinished, finished));
        Assert.Equal(1, Count(window, Event.ResultFinished, applied ? Outcome.Applied : Outcome.NotApplied));
        Assert.Equal(0, Count(window, Event.AfterTerminalApplied, Outcome.Error));
        // При отказе TryComplete подтверждённый успех записывается как поздний: журнал всё равно выполняется.
        Assert.Equal(journalFails && (applied || accepted) ? 1 : 0,
            window.Counters.GetValueOrDefault(new((int)Event.JournalFinished, Outcome.Error, Purpose.Terminal))?.Delta ?? 0);
        Assert.Equal(applied || accepted ? 1 : 0, window.Histograms.Keys.Count(k => k.Metric == (int)Operation.JournalAppend));
    }

    [Fact]
    public async Task CancellationAfterTrue_RetainsTerminalAndWritesJournalWithinBudget()
    {
        using var collector = Collector();
        using var cancellation = new CancellationTokenSource();
        var fixture = await Create(true);
        fixture.Deliveries.CompleteHandler = () => { cancellation.Cancel(); return Task.FromResult(true); };
        // Отмена закрепления после подтверждённого результата не отменяет запись в пределах срока.
        await fixture.Service.ProcessAsync(fixture.Delivery, cancellation.Token);
        var window = collector.Close()!;
        Assert.Equal(1, Count(window, Event.TerminalApplied, Outcome.Sent));
        Assert.Equal(0, Count(window, Event.AfterTerminalApplied, Outcome.Cancelled));
        Assert.Equal(1, Count(window, Event.ProcessingFinished, Outcome.TerminalPathComplete));
        Assert.Single(fixture.Journal.Entries);
    }

    [Theory]
    [InlineData(Outcome.Timeout)] [InlineData(Outcome.Transport)] [InlineData(Outcome.Protocol)]
    [InlineData(Outcome.Validation)] [InlineData(Outcome.Service)] [InlineData(Outcome.Cancelled)] [InlineData(Outcome.Error)]
    public async Task OperatorExceptionsHaveBoundedCategoriesAndNoTerminal(Outcome expected)
    {
        using var collector = Collector();
        var fixture = await Create(true);
        Exception exception = expected switch
        {
            Outcome.Timeout => new TestOperatorTimeoutException(),
            Outcome.Transport => new TestOperatorTransportException(),
            Outcome.Protocol => new TestOperatorProtocolException(),
            Outcome.Validation => new TestOperatorValidationException(),
            Outcome.Service => new TestOperatorServiceException(),
            Outcome.Cancelled => new OperationCanceledException(),
            _ => new Exception("secret-canary")
        };
        fixture.Sender.Handler = _ => throw exception;
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => fixture.Service.ProcessAsync(fixture.Delivery, default));
        Assert.Same(exception, thrown);
        var window = collector.Close()!;
        Assert.Equal(1, Count(window, Event.OperatorFinished, expected));
        Assert.Equal(0, Count(window, Event.TerminalApplied, Outcome.Sent));
    }

    [Theory]
    [InlineData(Outcome.Validation)]
    [InlineData(Outcome.Service)]
    [InlineData(Outcome.Protocol)]
    [InlineData(Outcome.Transport)]
    [InlineData(Outcome.Timeout)]
    public async Task CoreSendExceptionsHaveBoundedCategoriesAndNoTerminal(Outcome expected)
    {
        using var collector = Collector();
        var fixture = await Create(true);
        var exception = new CoreSendException("CoreSafeCode", expected);
        fixture.Sender.Handler = _ => throw exception;

        var thrown = await Assert.ThrowsAsync<CoreSendException>(() => fixture.Service.ProcessAsync(fixture.Delivery, default));

        Assert.Same(exception, thrown);
        Assert.Equal(expected, thrown.MeasurementOutcome);
        Assert.Equal("CoreSafeCode", thrown.Message);
        Assert.Null(thrown.InnerException);
        var window = collector.Close()!;
        Assert.Equal(1, Count(window, Event.OperatorFinished, expected));
        Assert.Equal(0, Count(window, Event.TerminalApplied, Outcome.Sent));
        Assert.Equal(0, Count(window, Event.TerminalApplied, Outcome.Failed));
        Assert.Equal(DeliveryStatus.InProgress, fixture.Delivery.DeliveryStatus);
        Assert.Empty(fixture.Journal.Entries);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task UnknownPersistenceOutcome_RereadsStateBeforeClaimingCommit(bool cancelled)
    {
        using var collector = Collector();
        var fixture = await Create(true);
        fixture.Deliveries.CompleteHandler = () => throw (cancelled ? new OperationCanceledException() : new IOException("unknown commit"));
        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.ProcessAsync(fixture.Delivery, default));
        }
        else
        {
            // Перечитывание видит применённый terminal и не требует повторной записи.
            await fixture.Service.ProcessAsync(fixture.Delivery, default);
        }
        var window = collector.Close()!;
        Assert.Equal(cancelled ? 0 : 1, Count(window, Event.TerminalApplied, Outcome.Sent));
        Assert.Equal(1, Count(window, Event.ResultFinished, cancelled ? Outcome.Cancelled : Outcome.Error));
    }

    [Fact]
    public async Task JournalDelayBelongsOnlyToJournalAndParentNotOperatorOrPersist()
    {
        using var collector = Collector();
        long ticks = 0;
        var time = new TestTime(() => ticks);
        var fixture = await Create(true, time);
        fixture.Sender.Handler = _ => { ticks += 100; return SendResult.Success(); };
        fixture.Deliveries.CompleteHandler = () => { ticks += 200; return Task.FromResult(true); };
        fixture.Journal.OnAppend = () => ticks += 300;
        fixture.Campaigns.OnGet = () => ticks += 400;
        fixture.Campaigns.OnTryUpdateStatus = () => ticks += 500;
        await fixture.Service.ProcessAsync(fixture.Delivery, default);
        var window = collector.Close()!;
        Assert.Equal(100, Sum(window, Operation.OperatorCall));
        Assert.Equal(200, Sum(window, Operation.ResultPersist));
        Assert.Equal(300, Sum(window, Operation.JournalAppend));
        Assert.Equal(900, Sum(window, Operation.CampaignCheck));
        Assert.Equal(500, Sum(window, Operation.CampaignPersist));
        Assert.Equal(1, Count(window, Event.CampaignCompleted));
        await fixture.Service.CompleteCampaignIfFinishedAsync(fixture.Delivery.CampaignId, default);
        Assert.Equal(0, Count(collector.Close()!, Event.CampaignCompleted));
    }

    [Fact]
    public async Task RecoveryCountsEveryCompletedCampaignOnce()
    {
        using var collector = Collector();
        var fixture = await Create(true);
        var first = Assert.IsType<Campaign>(await fixture.Campaigns.GetAsync(fixture.Delivery.CampaignId, default));
        fixture.Delivery.StatusFromInProgressToSent(DateTime.UtcNow);
        var second = Campaign.Create("second", "synthetic");
        second.StatusFromDraftToInProgress();
        await fixture.Campaigns.Create(second, default);

        Assert.Equal(0, await fixture.Service.ReleaseExpiredLocksAsync(default));
        Assert.Equal(2, Count(collector.Close()!, Event.CampaignCompleted));
        Assert.Equal(CampaignStatus.Completed, first.Status);
        Assert.Equal(CampaignStatus.Completed, second.Status);

        Assert.Equal(0, await fixture.Service.ReleaseExpiredLocksAsync(default));
        Assert.Equal(0, Count(collector.Close()!, Event.CampaignCompleted));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PauseReturnIsNotTerminal(bool missingOwner)
    {
        using var collector = Collector();
        var fixture = await Create(true);
        var campaign = Assert.IsType<Campaign>(await fixture.Campaigns.GetAsync(fixture.Delivery.CampaignId, default));
        campaign.StatusFromInProgressToPaused(DateTime.UtcNow);
        if (missingOwner) fixture.Delivery.SetCapturedForTest(null!, DateTime.UtcNow.AddMinutes(1));
        await fixture.Service.ProcessAsync(fixture.Delivery, default);
        var window = collector.Close()!;
        Assert.Equal(1, Count(window, Event.ProcessingFinished, missingOwner ? Outcome.PausedNoRelease : Outcome.PausedRelease));
        Assert.Equal(0, Count(window, Event.TerminalApplied, Outcome.Sent));
        Assert.Empty(fixture.Sender.Requests);
    }

    private static double Sum(MeasurementWindow window, Operation operation) => window.Histograms.Where(x => x.Key.Metric == (int)operation).Sum(x => x.Value.Sum);

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task StorageRowsRemainObservedWhenCaptureOrRecoveryJournalFails(bool recovery)
    {
        using var collector = Collector();
        var fixture = await Create(true);
        fixture.Journal.Fail = true;
        if (recovery)
        {
            fixture.Delivery.SetCapturedForTest("previous-owner", DateTime.UtcNow.AddMinutes(-1));
            Assert.Equal(1, await fixture.Service.ReleaseExpiredLocksAsync(default));
        }
        else
        {
            fixture.Delivery.SetWaitingForTest(DateTime.UtcNow);
            Assert.Single(await fixture.Service.CaptureBatchAsync(10, "worker", TimeSpan.FromSeconds(90), default));
        }
        var window = collector.Close()!;
        Assert.Equal(1, Count(window, recovery ? Event.RecoveryRows : Event.CaptureRows));
        Assert.Equal(1, Count(window, recovery ? Event.RecoveryCalls : Event.CaptureCalls));
        Assert.Equal(0, Count(window, Event.CaptureEmpty));
        Assert.Equal(1, window.Histograms[new((int)(recovery ? Operation.RecoveryStorage : Operation.CaptureStorage), Outcome.Success, Purpose.None)].Count);
        // Журнал независим: ошибка записи видна в метриках, но захват и восстановление успешны.
        Assert.Equal(1, window.Histograms[new((int)(recovery ? Operation.RecoveryTotal : Operation.CaptureTotal), Outcome.Success, Purpose.None)].Count);
        Assert.Equal(1, window.Counters[new((int)Event.JournalFinished, Outcome.Error, recovery ? Purpose.Recovery : Purpose.Capture)].Delta);
    }
    private static long Count(MeasurementWindow window, Event metric, Outcome outcome = Outcome.Success) =>
        window.Counters.GetValueOrDefault(new((int)metric, outcome, Purpose.None))?.Delta ?? 0;
    private static MeasurementCollector Collector() => new(new() { Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused" });

    private static async Task<Fixture> Create(bool accepted, TimeProvider? time = null)
    {
        var deliveries = new FakeDeliveryRepository();
        var campaigns = new FakeCampaignRepository(deliveries);
        var sender = new FakeMessageSender { Handler = _ => accepted ? SendResult.Success() : SendResult.Failure("SimulatedOperatorRejected") };
        var journal = new FakeJournal();
        var campaign = Campaign.Create("synthetic", "synthetic");
        campaign.StatusFromDraftToInProgress();
        await campaigns.Create(campaign, default);
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "synthetic@example.invalid", DateTime.UtcNow);
        deliveries.Add(delivery);
        delivery.SetCapturedForTest("worker", DateTime.UtcNow.AddMinutes(2));
        return new(new(deliveries, campaigns, (_, _) => sender, journal, time), deliveries, sender, journal, delivery, campaigns);
    }

    private sealed record Fixture(DeliveryProcessingService Service, FakeDeliveryRepository Deliveries, FakeMessageSender Sender, FakeJournal Journal, Delivery Delivery, FakeCampaignRepository Campaigns);
    private sealed class CoreSendException(string code, Outcome outcome) : SendException(code, outcome);
}
