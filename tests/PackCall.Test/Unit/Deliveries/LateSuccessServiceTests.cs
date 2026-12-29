using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

// #150 (3.6): поздний успех проверяется по попытке и данным оператора; отказ не понижает результат.
[Trait("Category", "Unit")]
[Trait("Module", "Deliveries")]
public class LateSuccessServiceTests
{
    private readonly FakeCampaignRepository _campaigns;
    private readonly FakeDeliveryRepository _deliveries = new();
    private readonly FakeMessageSender _sender = new();
    private readonly FakeJournal _journal = new();
    private readonly DeliveryProcessingService _service;

    public LateSuccessServiceTests()
    {
        _campaigns = new FakeCampaignRepository(_deliveries);
        _service = new DeliveryProcessingService(_deliveries, _campaigns, (_, _) => _sender, _journal);
        _deliveries.CompleteHandler = () => Task.FromResult(false);
    }

    private Delivery AddCaptured(string address = "user@example.com", string? channel = null)
    {
        var campaign = Campaign.Create("Кампания", "Текст");
        campaign.StatusFromDraftToInProgress();
        _campaigns.Create(campaign, CancellationToken.None).GetAwaiter().GetResult();
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), address, DateTime.UtcNow, channel: channel);
        _deliveries.Add(delivery);
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));
        return delivery;
    }

    [Fact]
    public async Task LateSuccess_AfterLeaseLoss_AppliesSentForEmail()
    {
        var delivery = AddCaptured();
        _sender.Handler = _ => SendResult.Success();

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        var entry = Assert.Single(_journal.Entries, entry => entry.NewStatus == DeliveryStatus.Sent);
        Assert.Equal(1, entry.AttemptNo);
    }

    [Fact]
    public async Task TelegramLateSuccess_WrongChat_DoesNotWrite()
    {
        var delivery = AddCaptured("123", ContactChannel.Telegram);
        _sender.Handler = _ => SendResult.Success(new SendConfirmation(999, 5));

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.DoesNotContain(_journal.Entries, entry => entry.NewStatus == DeliveryStatus.Sent);
        Assert.Equal(1, delivery.TransitionCount);
    }

    [Fact]
    public async Task TelegramLateSuccess_ZeroMessageId_DoesNotWrite()
    {
        var delivery = AddCaptured("123", ContactChannel.Telegram);
        _sender.Handler = _ => SendResult.Success(new SendConfirmation(123, 0));

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.DoesNotContain(_journal.Entries, entry => entry.NewStatus == DeliveryStatus.Sent);
        Assert.Equal(1, delivery.TransitionCount);
    }

    [Fact]
    public async Task TelegramLateSuccess_ValidConfirmation_AppliesSent()
    {
        var delivery = AddCaptured("123", ContactChannel.Telegram);
        _sender.Handler = _ => SendResult.Success(new SendConfirmation(123, 5));

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.Single(_journal.Entries, entry => entry.NewStatus == DeliveryStatus.Sent);
    }

    [Fact]
    public async Task LateRejection_DoesNotDowngradeOrWrite()
    {
        var delivery = AddCaptured();
        _sender.Handler = _ => SendResult.Failure("LateRejected");

        await _service.ProcessAsync(delivery, CancellationToken.None);

        Assert.DoesNotContain(_journal.Entries, entry =>
            entry.NewStatus is DeliveryStatus.Sent or DeliveryStatus.Failed);
        Assert.Equal(1, delivery.TransitionCount);
    }

    [Fact]
    public async Task DoubleLateConfirmation_IsIdempotent()
    {
        var delivery = AddCaptured();
        delivery.SetAttemptCountersForTest(attemptCount: 1, outcomeCount: 0);

        var first = await _deliveries.TryApplyLateSuccessAsync(delivery.Id, 1, CancellationToken.None);
        var second = await _deliveries.TryApplyLateSuccessAsync(delivery.Id, 1, CancellationToken.None);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.Equal(1, delivery.OutcomeCount);
        Assert.Equal(first.TransitionCount, delivery.TransitionCount);
    }

    [Fact]
    public async Task UnknownAttemptOrDeletedDelivery_GivesNoRight()
    {
        var delivery = AddCaptured();
        delivery.SetAttemptCountersForTest(attemptCount: 1, outcomeCount: 0);

        Assert.Null(await _deliveries.TryApplyLateSuccessAsync(delivery.Id, 2, CancellationToken.None));
        Assert.Null(await _deliveries.TryApplyLateSuccessAsync(delivery.Id, 0, CancellationToken.None));
        Assert.Null(await _deliveries.TryApplyLateSuccessAsync(Guid.NewGuid(), 1, CancellationToken.None));
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
    }

    [Fact]
    public async Task ConfirmedResult_SavedEvenWhenLeaseTokenCancelled()
    {
        var delivery = AddCaptured();
        using var cancellation = new CancellationTokenSource();
        _sender.Handler = _ => { cancellation.Cancel(); return SendResult.Success(); };

        await _service.ProcessAsync(delivery, cancellation.Token);

        // Ответ оператора уже получен: отмена закрепления не отменяет фиксацию результата.
        Assert.Equal(DeliveryStatus.Sent, delivery.DeliveryStatus);
        Assert.Single(_journal.Entries, entry => entry.NewStatus == DeliveryStatus.Sent);
    }
}
