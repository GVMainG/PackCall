using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Deliveries")]
public class DeliveryProcessingServiceTests
{
    private readonly FakeCampaignRepository _campaignRepository;
    private readonly FakeDeliveryRepository _deliveryRepository = new();
    private readonly FakeMessageSender _sender = new();
    private readonly FakeJournal _journal = new();
    private readonly IDeliveryProcessingService _service;

    public DeliveryProcessingServiceTests()
    {
        _campaignRepository = new FakeCampaignRepository(_deliveryRepository);
        _service = new DeliveryProcessingService(
            _deliveryRepository, _campaignRepository, (channel, _) => channel == ContactChannel.Email ? _sender : null, _journal);
    }

    private Campaign CreateStartedCampaign()
    {
        var campaign = Campaign.Create("Кампания", "Текст кампании");
        campaign.StatusFromDraftToInProgress();
        _campaignRepository.Create(campaign, CancellationToken.None).GetAwaiter().GetResult();
        return campaign;
    }

    private Delivery AddWaitingDelivery(Campaign campaign)
    {
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "user@example.com", DateTime.UtcNow);
        _deliveryRepository.Add(delivery);
        return delivery;
    }

    [Fact]
    public async Task CompletionCheck_WhenCampaignWasDeleted_ReturnsFalse()
    {
        var ct = CancellationToken.None;
        var campaign = CreateStartedCampaign();
        campaign.StatusFromInProgressToCompleted(DateTime.UtcNow);
        Assert.True(await _campaignRepository.TryUpdateStatusAsync(campaign, CampaignStatus.InProgress, ct));
        Assert.Equal(CampaignDeleteResult.Deleted, await _campaignRepository.DeleteIfInactiveAsync(campaign.Id, ct));

        Assert.False(await _service.CompleteCampaignIfFinishedAsync(campaign.Id, ct));
    }

    [Fact]
    public async Task Process_WhenDeliveryIsNotInProgress_DoesNotSend()
    {
        var delivery = AddWaitingDelivery(CreateStartedCampaign());

        await Assert.ThrowsAsync<DomainException>(() => _service.ProcessAsync(delivery, CancellationToken.None));

        Assert.Empty(_sender.Requests);
        Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
    }

    [Fact]
    public async Task Process_WhenCampaignIsDraft_DoesNotSend()
    {
        var campaign = Campaign.Create("Кампания", "Текст");
        await _campaignRepository.Create(campaign, CancellationToken.None);
        var delivery = AddWaitingDelivery(campaign);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));

        await Assert.ThrowsAsync<DomainException>(() => _service.ProcessAsync(delivery, CancellationToken.None));

        Assert.Empty(_sender.Requests);
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
    }

    [Fact]
    public async Task Process_WaitsForProviderAcknowledgementBeforeMarkingSent()
    {
        var campaign = CreateStartedCampaign();
        var delivery = AddWaitingDelivery(campaign);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));

        var requestReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgement = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.AsyncHandler = (_, _) =>
        {
            requestReceived.SetResult();
            return acknowledgement.Task;
        };

        var processing = _service.ProcessAsync(delivery, CancellationToken.None);
        await requestReceived.Task;

        Assert.False(processing.IsCompleted);
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
        Assert.Null(delivery.CompletedAt);
        Assert.Equal(CampaignStatus.InProgress, campaign.Status);

        acknowledgement.SetResult(SendResult.Success());
        await processing;

        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.NotNull(delivery.CompletedAt);
        Assert.Equal(CampaignStatus.Completed, campaign.Status);
    }

    [Fact]
    public async Task Process_WhenOperatorThrows_PreservesLockForRecovery()
    {
        var campaign = CreateStartedCampaign();
        var delivery = AddWaitingDelivery(campaign);
        var expiresAt = DateTime.UtcNow.AddMinutes(2);
        delivery.SetCapturedForTest("worker-1", expiresAt);
        _sender.Handler = _ => throw new InvalidOperationException("Ответ оператора неизвестен");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ProcessAsync(delivery, CancellationToken.None));

        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
        Assert.Equal("worker-1", delivery.WorkerId);
        Assert.Equal(expiresAt, delivery.LockExpiresAt);
        Assert.Null(delivery.CompletedAt);
    }

    [Fact]
    public async Task ReleaseExpiredLocks_ReturnsOnlyExpiredToWaiting()
    {
        var campaign = CreateStartedCampaign();
        var expired = AddWaitingDelivery(campaign);
        var active = AddWaitingDelivery(campaign);
        var now = DateTime.UtcNow;
        expired.SetCapturedForTest("worker-dead", now.AddSeconds(-5), now);
        active.SetCapturedForTest("worker-alive", now.AddMinutes(5), now);

        var released = await _service.ReleaseExpiredLocksAsync(CancellationToken.None);

        Assert.Equal(1, released);
        Assert.Equal(DeliveryStatus.Waiting, expired.DeliveryStatus);
        Assert.Equal(DeliveryStatus.InProgress, active.DeliveryStatus);
        Assert.Equal(CampaignStatus.InProgress, campaign.Status);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("error")]
    [InlineData("cancelled")]
    public async Task Process_UnappliedStorage_DoesNotJournalOrCheckCompletion(string outcome)
    {
        var campaign = CreateStartedCampaign();
        var delivery = AddWaitingDelivery(campaign);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));
        // Отказ оператора: устаревшее закрепление не даёт права ни на terminal, ни на поздний успех.
        _sender.Handler = _ => SendResult.Failure("declined");
        var lease = delivery.LockExpiresAt!.Value;
        _deliveryRepository.CompleteHandler = outcome switch
        {
            // Неприменённый коммит: перечитывание видит InProgress, повтор записи исчерпывает срок.
            "error" => () => { delivery.RevertTerminalForTest("worker-1", lease); throw new InvalidOperationException("storage failure"); },
            "cancelled" => () => throw new OperationCanceledException(),
            _ => () => Task.FromResult(false)
        };
        var service = outcome == "error"
            ? new DeliveryProcessingService(_deliveryRepository, _campaignRepository,
                (channel, _) => channel == ContactChannel.Email ? _sender : null, _journal,
                persistRetryTimeout: TimeSpan.FromSeconds(1))
            : _service;
        var operation = () => service.ProcessAsync(delivery, CancellationToken.None);
        if (outcome == "error") await Assert.ThrowsAsync<InvalidOperationException>(operation);
        else if (outcome == "cancelled") await Assert.ThrowsAsync<OperationCanceledException>(operation);
        else await operation();
        Assert.Empty(_journal.Entries);
        Assert.Equal(0, _deliveryRepository.PendingChecks);
        Assert.Equal(CampaignStatus.InProgress, campaign.Status);
    }

    [Fact]
    public async Task Process_OperatorCancellation_DoesNotBecomeFailure()
    {
        var delivery = AddWaitingDelivery(CreateStartedCampaign());
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));
        _sender.AsyncHandler = (_, _) => throw new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => _service.ProcessAsync(delivery, CancellationToken.None));
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
        Assert.Null(delivery.CompletedAt);
        Assert.Empty(_journal.Entries);
        Assert.Equal(0, _deliveryRepository.PendingChecks);
    }

    [Fact]
    public async Task Process_WhenLeaseExpired_DoesNotRegisterOrSend()
    {
        var delivery = AddWaitingDelivery(CreateStartedCampaign());
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddSeconds(-5));

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.Empty(_sender.Requests);
        Assert.Empty(_journal.Entries);
        Assert.Equal(0, delivery.AttemptCount);
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
    }

    [Fact]
    public async Task ReleaseExpiredLocks_RegisteredAttemptWithoutOutcome_CountsOneUnknown()
    {
        var campaign = CreateStartedCampaign();
        var registered = AddWaitingDelivery(campaign);
        var unregistered = AddWaitingDelivery(campaign);
        var now = DateTime.UtcNow;
        registered.SetCapturedForTest("worker-dead", now.AddSeconds(-5), now);
        registered.SetAttemptCountersForTest(attemptCount: 1);
        unregistered.SetCapturedForTest("worker-dead", now.AddSeconds(-5), now);

        Assert.Equal(2, await _service.ReleaseExpiredLocksAsync(CancellationToken.None));

        Assert.Equal(DeliveryStatus.Waiting, registered.DeliveryStatus);
        Assert.Equal(1, registered.UnknownCount);
        Assert.Equal(1, registered.OutcomeCount);
        Assert.Equal(0, unregistered.UnknownCount);
        Assert.Equal(0, unregistered.AttemptCount);
        // Повторное восстановление не удваивает счётчики.
        Assert.Equal(0, await _service.ReleaseExpiredLocksAsync(CancellationToken.None));
        Assert.Equal(1, registered.UnknownCount);
    }

    [Fact]
    public async Task Process_RejectionAfterUnknown_ContinuesRetryWithinLimit()
    {
        var campaign = CreateStartedCampaign();
        var delivery = AddWaitingDelivery(campaign);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));
        delivery.SetAttemptCountersForTest(attemptCount: 1, outcomeCount: 1, unknownCount: 1);
        _sender.Handler = _ => SendResult.Failure("declined");

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
        Assert.Equal(2, delivery.UnknownCount);
        Assert.NotNull(delivery.NextAttemptAt);
        Assert.DoesNotContain(_journal.Entries, entry => entry.NewStatus == DeliveryStatus.Failed);
        Assert.Equal(CampaignStatus.InProgress, campaign.Status);
    }

    [Fact]
    public async Task Process_RejectionAtUnknownLimit_CompletesDeliveryAsUnknown()
    {
        var campaign = CreateStartedCampaign();
        var delivery = AddWaitingDelivery(campaign);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));
        delivery.SetAttemptCountersForTest(attemptCount: 2, outcomeCount: 2, unknownCount: 2);
        _sender.Handler = _ => SendResult.Failure("declined");

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.Equal(DeliveryStatus.Unknown, delivery.DeliveryStatus);
        Assert.Equal(3, delivery.UnknownCount);
        Assert.Null(delivery.NextAttemptAt);
        Assert.Null(delivery.WorkerId);
        Assert.Equal(CampaignStatus.Completed, campaign.Status);
    }

    [Fact]
    public async Task CaptureBatch_WritesJournalAsOneBatchWithTransitionNumbers()
    {
        var campaign = CreateStartedCampaign();
        AddWaitingDelivery(campaign);
        AddWaitingDelivery(campaign);

        var captured = await _service.CaptureBatchAsync(10, "worker-1", TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.Equal(2, captured.Count);
        Assert.Equal(1, _journal.BatchCount);
        Assert.Equal(2, _journal.Entries.Count);
        Assert.All(_journal.Entries, entry => Assert.Equal(1, entry.TransitionNo));
        Assert.All(_journal.Entries, entry => Assert.Null(entry.AttemptNo));
    }

    [Fact]
    public async Task ReleaseExpiredLocks_WritesJournalAsOneBatch()
    {
        var campaign = CreateStartedCampaign();
        var first = AddWaitingDelivery(campaign);
        var second = AddWaitingDelivery(campaign);
        var now = DateTime.UtcNow;
        first.SetCapturedForTest("worker-dead", now.AddSeconds(-5), now);
        second.SetCapturedForTest("worker-dead", now.AddSeconds(-5), now);

        Assert.Equal(2, await _service.ReleaseExpiredLocksAsync(CancellationToken.None));

        Assert.Equal(1, _journal.BatchCount);
        Assert.Equal(2, _journal.Entries.Count);
        Assert.All(_journal.Entries, entry => Assert.Equal(1, entry.TransitionNo));
    }

    [Fact]
    public async Task JournalFailure_DoesNotBlockProcessingOrCancelResult()
    {
        var campaign = CreateStartedCampaign();
        var delivery = AddWaitingDelivery(campaign);
        _journal.Fail = true;

        var captured = Assert.Single(await _service.CaptureBatchAsync(1, "worker-1", TimeSpan.FromMinutes(2), CancellationToken.None));
        await _service.ProcessAsync(captured, CancellationToken.None);

        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.Equal(CampaignStatus.Completed, campaign.Status);
        Assert.Single(_sender.Requests);
    }
}
