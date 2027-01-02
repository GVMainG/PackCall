using Microsoft.AspNetCore.Mvc;
using PackCall.Api.Controllers;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Campaigns")]
public class CampaignServiceTests
{
    private readonly FakeCampaignRepository _campaignRepository;
    private readonly FakeDeliveryRepository _deliveryRepository = new();
    private readonly FakeContactRepository _recipientRepository = new();
    private readonly TestCatalog _catalog = TestCatalog.WithEmail("EmailMockAgnostic");
    private readonly ICampaignService _service;

    public CampaignServiceTests()
    {
        _campaignRepository = new FakeCampaignRepository(_deliveryRepository, _recipientRepository);
        _service = new CampaignService(_campaignRepository, _deliveryRepository, _recipientRepository,
            _catalog);
    }

    private async Task<Guid> CreateCampaignAsync(CancellationToken ct = default) =>
        (await _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Email], ct)).Id;

    private async Task<Guid> CreateCampaignWithOperatorsAsync(params (string Channel, string Name)[] operators) =>
        (await _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Email], default, operators)).Id;

    [Fact]
    public void RecipientsPageChecksArgumentsThenCancellationThenOffset()
    {
        var cancelled = new CancellationToken(canceled: true);
        Assert.Throws<ArgumentOutOfRangeException>("pageSize",
            () => { _ = _service.GetRecipientsAsync(int.MaxValue, 0, cancelled); });
        Assert.Throws<OperationCanceledException>(
            () => { _ = _service.GetRecipientsAsync(int.MaxValue, 2, cancelled); });
        Assert.Throws<ArgumentOutOfRangeException>("pageNumber",
            () => { _ = _service.GetRecipientsAsync(int.MaxValue, 2, CancellationToken.None); });
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid-email")]
    [InlineData("Name <user@example.com>")]
    public async Task CreateRecipient_RejectsInvalidEmail(string email)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.CreateRecipientAsync(email, CancellationToken.None));
        Assert.Empty(_recipientRepository.Items);
    }

    [Fact]
    public async Task CreateRecipient_RejectsDuplicateIgnoringCase()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "User@Example.com")], DateTime.UtcNow));

        await Assert.ThrowsAsync<RecipientAlreadyExistsException>(() =>
            _service.CreateRecipientAsync(" user@example.com ", CancellationToken.None));
        Assert.Single(_recipientRepository.Items);
    }

    [Fact]
    public async Task CreateCampaign_PersistsDraftAndOneWaitingDeliveryPerRecipient()
    {
        var recipient = Contact.Create([(ContactChannel.Email, "first@example.com")], DateTime.UtcNow);
        _recipientRepository.Items.Add(recipient);
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "second@example.com")], DateTime.UtcNow));

        var id = await CreateCampaignAsync();
        var campaign = await _service.GetCampaignAsync(id, CancellationToken.None);

        Assert.NotNull(campaign);
        Assert.Equal(CampaignStatus.Draft, campaign.Status);
        Assert.Equal(2, _deliveryRepository.Items.Count);
        Assert.All(_deliveryRepository.Items, delivery =>
        {
            Assert.Equal(id, delivery.CampaignId);
            Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
        });
        Assert.Equal(2, _deliveryRepository.Items.Select(delivery => delivery.ContactId).Distinct().Count());

        recipient.ReplaceAddresses([(ContactChannel.Email, "changed@example.com")], DateTime.UtcNow);
        Assert.Equal("first@example.com", _deliveryRepository.Items.Single(d => d.ContactId == recipient.Id).AddressSnapshot);
    }

    [Fact]
    public async Task CreateCampaign_WithMissingContact_PersistsNothing()
    {
        var contact = Contact.Create([(ContactChannel.Email, "valid@example.com")], DateTime.UtcNow);
        _recipientRepository.Items.Add(contact);

        await Assert.ThrowsAsync<CampaignContactsNotFoundException>(() =>
            _service.CreateCampaignAsync("Кампания", "Текст", [contact.Id, Guid.NewGuid()], [ContactChannel.Email], default));

        Assert.Empty((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
        Assert.Empty(_deliveryRepository.Items);
    }

    [Fact]
    public async Task CreateCampaign_BlocksChangesDuringFormation()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var form = _deliveryRepository.OnFormSnapshotDeliveries!;
        _deliveryRepository.OnFormSnapshotDeliveries = async (campaignId, ct) =>
        {
            Assert.Equal(CampaignStatus.Forming,
                (await _service.GetCampaignAsync(campaignId, CancellationToken.None))!.Status);
            await Assert.ThrowsAsync<InvalidStatusTransitionException>(() =>
                _service.StartCampaignAsync(campaignId, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _service.UpdateCampaignAsync(campaignId, "Новое имя", "Новый текст", CancellationToken.None));
            return await form(campaignId, ct);
        };

        var id = await CreateCampaignAsync();

        Assert.Single(_deliveryRepository.Items);
        Assert.Equal(CampaignStatus.Draft, (await _service.GetCampaignAsync(id, CancellationToken.None))!.Status);
        await _service.StartCampaignAsync(id, CancellationToken.None);
        Assert.Equal(CampaignStatus.InProgress, (await _service.GetCampaignAsync(id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task CreateCampaign_WhenInitialWriteLosesAcknowledgment_RemovesStoredCampaign()
    {
        var writeError = new OperationCanceledException("Внутренняя отмена записи.");
        _campaignRepository.AfterCreate = () => throw writeError;

        var error = await Assert.ThrowsAsync<CampaignFormationException>(() => CreateCampaignAsync());

        Assert.Same(writeError, error.InnerException);
        Assert.Empty((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task CreateCampaign_WhenFormationLosesAcknowledgment_RemovesCampaignAndDeliveries()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var writeError = new InvalidOperationException("Подтверждение записи доставок потеряно.");
        var form = _deliveryRepository.OnFormSnapshotDeliveries!;
        _deliveryRepository.OnFormSnapshotDeliveries = async (id, ct) =>
        {
            Assert.Equal(1, await form(id, ct));
            throw writeError;
        };

        var error = await Assert.ThrowsAsync<CampaignFormationException>(() => CreateCampaignAsync());
        Assert.Same(writeError, error.InnerException);

        Assert.Empty((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
        Assert.Empty(_deliveryRepository.Items);
    }

    [Fact]
    public async Task CreateCampaign_WhenCancelledAfterFormation_RemovesCampaignAndDeliveries()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        using var cancellation = new CancellationTokenSource();
        var form = _deliveryRepository.OnFormSnapshotDeliveries!;
        _deliveryRepository.OnFormSnapshotDeliveries = async (id, ct) =>
        {
            Assert.Equal(cancellation.Token, ct);
            var inserted = await form(id, ct);
            cancellation.Cancel();
            return inserted;
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => CreateCampaignAsync(cancellation.Token));

        Assert.Empty((await _service.GetCampaignsAsync(1, 10, CancellationToken.None)).Items);
        Assert.Empty(_deliveryRepository.Items);
    }

    [Fact]
    public async Task StartCampaign_WhenAlreadyStarted_DoesNotChangeDatesOrDeliveries()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignAsync();
        await _service.StartCampaignAsync(id, CancellationToken.None);
        var campaign = (await _service.GetCampaignAsync(id, CancellationToken.None))!;
        var startedAt = campaign.StartedAt;
        var updatedAt = campaign.UpdatedAt;
        var delivery = _deliveryRepository.Items.Single();
        delivery.SetCapturedForTest("worker-1", DateTime.UtcNow.AddMinutes(2));

        await _service.StartCampaignAsync(id, CancellationToken.None);

        Assert.Equal(startedAt, campaign.StartedAt);
        Assert.Equal(updatedAt, campaign.UpdatedAt);
        Assert.Same(delivery, Assert.Single(_deliveryRepository.Items));
        Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus);
    }

    [Fact]
    public async Task StartCampaign_WhenCompleted_RejectsRestart()
    {
        var id = await CreateCampaignAsync();
        await _service.StartCampaignAsync(id, CancellationToken.None);
        var campaign = (await _service.GetCampaignAsync(id, CancellationToken.None))!;

        await Assert.ThrowsAsync<InvalidStatusTransitionException>(() =>
            _service.StartCampaignAsync(id, CancellationToken.None));

        Assert.Equal(CampaignStatus.Completed, campaign.Status);
    }

    [Fact]
    public async Task DeleteCampaign_InProgress_Throws()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignAsync();
        await _service.StartCampaignAsync(id, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeleteCampaignAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task StartHistoricalCampaign_WithoutChannelsCompletesWithNoOperatorsAvailable()
    {
        var service = new CampaignService(_campaignRepository, _deliveryRepository, _recipientRepository,
            new TestCatalog());
        var campaign = Campaign.Create("Историческая кампания", "Текст");
        await _campaignRepository.Create(campaign, default);

        var result = await service.StartCampaignAsync(campaign.Id, default);

        Assert.Equal(CampaignStatus.Completed, result.Status);
        Assert.NotNull(result.StartedAt);
        Assert.NotNull(result.CompletedAt);
        Assert.Empty(_deliveryRepository.Items);
    }

    [Fact]
    public async Task StartResponseUsesSavedCompletionWhenCampaignIsDeletedBeforeReread()
    {
        var id = await CreateCampaignAsync();
        var reads = 0;
        _campaignRepository.OnGet = () =>
        {
            if (++reads == 2)
                _ = _campaignRepository.DeleteIfInactiveAsync(id, default);
        };

        var response = await new CampaignsController(_service).StartCampaign(id, default);

        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var body = Assert.IsType<CampaignResponse>(ok.Value);
        Assert.Equal(id, body.Id);
        Assert.Equal(CampaignStatus.Completed, body.Status);
        Assert.NotNull(body.StartedAt);
        Assert.NotNull(body.CompletedAt);
        Assert.Null(await _service.GetCampaignAsync(id, default));
    }

    [Fact]
    public async Task ResumeFinishesAfterCancellationAtSuccessfulStatusWrite()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignAsync();
        var started = await _service.StartCampaignAsync(id, default);
        var startedAt = started.StartedAt;
        var delivery = Assert.Single(_deliveryRepository.Items);
        delivery.SetCapturedForTest("worker", DateTime.UtcNow.AddMinutes(1));
        await _service.PauseCampaignAsync(id, default);

        using var request = new CancellationTokenSource();
        _campaignRepository.OnTryUpdateStatus = () =>
        {
            _campaignRepository.OnTryUpdateStatus = null;
            delivery.StatusFromInProgressToSent(DateTime.UtcNow);
            request.Cancel();
        };

        var resumed = await _service.ResumeCampaignAsync(id, request.Token);

        Assert.True(request.IsCancellationRequested);
        Assert.Equal(CampaignStatus.Completed, resumed.Status);
        Assert.Equal(startedAt, resumed.StartedAt);
        Assert.NotNull(resumed.CompletedAt);
        Assert.Equal(CampaignStatus.Completed, (await _service.GetCampaignAsync(id, default))!.Status);
    }

    [Fact]
    public async Task CreateCampaign_ExplicitOperators_PersistDifferentKeysPerCampaign()
    {
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));

        var first = await CreateCampaignWithOperatorsAsync((ContactChannel.Email, "EmailMockAgnostic"));
        var second = await CreateCampaignWithOperatorsAsync((ContactChannel.Email, "EmailMockAgnosticHttp"));

        Assert.Equal("EmailMockAgnostic", Assert.Single(await _campaignRepository.GetRoutesAsync(first, default)).Operator);
        Assert.Equal("EmailMockAgnosticHttp", Assert.Single(await _campaignRepository.GetRoutesAsync(second, default)).Operator);
        await _service.StartCampaignAsync(first, default);
        await _service.StartCampaignAsync(second, default);
        Assert.Equal("EmailMockAgnostic", Assert.Single(await _campaignRepository.GetRoutesAsync(first, default)).Operator);
        Assert.Equal("EmailMockAgnosticHttp", Assert.Single(await _campaignRepository.GetRoutesAsync(second, default)).Operator);
    }

    [Fact]
    public async Task CreateCampaign_UnknownOrForeignPair_RejectsBeforeCreation()
    {
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Telegram, "telegram-bot", true));
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));

        // Неизвестное имя, пара другого канала и канал вне channels — до создания кампании.
        foreach (var operators in new (string Channel, string Name)[][]
        {
            [(ContactChannel.Email, "NoSuchOperator")],
            [(ContactChannel.Email, "telegram-bot")],
            [(ContactChannel.Telegram, "telegram-bot")]
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Email], default, operators));
        }
        Assert.Empty((await _service.GetCampaignsAsync(1, 10, default)).Items);
        Assert.Empty(_deliveryRepository.Items);
    }

    [Fact]
    public async Task CreateCampaign_DuplicateOperatorChannel_RejectsBeforeCreation()
    {
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Email], default,
                [(ContactChannel.Email, "EmailMockAgnostic"), (ContactChannel.Email, "EmailMockAgnosticHttp")]));
        Assert.Empty((await _service.GetCampaignsAsync(1, 10, default)).Items);
    }

    [Fact]
    public async Task CreateCampaign_AmbiguousEnabledOperators_RejectsBeforeCreation()
    {
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));

        var error = await Assert.ThrowsAsync<CampaignRouteAmbiguousException>(() => CreateCampaignAsync());

        Assert.Equal(ContactChannel.Email, error.Channel);
        Assert.Equal(["EmailMockAgnostic", "EmailMockAgnosticHttp"], error.Operators);
        Assert.Contains("EmailMockAgnostic", error.Message);
        Assert.Contains("EmailMockAgnosticHttp", error.Message);
        // Подсказку операции добавляет контроллер, сообщение исключения хранит только имена.
        Assert.DoesNotContain("Укажите оператора явно", error.Message);
        Assert.Empty((await _service.GetCampaignsAsync(1, 10, default)).Items);
        Assert.Empty(_deliveryRepository.Items);
    }

    [Fact]
    public async Task StartCampaign_AmbiguousAfterSettingsChange_KeepsDraftAndUnpinnedRoute()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignAsync();
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));

        var error = await Assert.ThrowsAsync<CampaignRouteAmbiguousException>(() => _service.StartCampaignAsync(id, default));
        Assert.Equal(ContactChannel.Email, error.Channel);
        Assert.Equal(["EmailMockAgnostic", "EmailMockAgnosticHttp"], error.Operators);

        Assert.Equal(CampaignStatus.Draft, (await _service.GetCampaignAsync(id, default))!.Status);
        Assert.Null(Assert.Single(await _campaignRepository.GetRoutesAsync(id, default)).Operator);
        Assert.All(_deliveryRepository.Items, delivery => Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus));
    }

    [Fact]
    public async Task StartCampaign_SingleEnabledOperator_PinsRouteOnFirstStart()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignAsync();
        Assert.Null(Assert.Single(await _campaignRepository.GetRoutesAsync(id, default)).Operator);

        await _service.StartCampaignAsync(id, default);

        Assert.Equal("EmailMockAgnostic", Assert.Single(await _campaignRepository.GetRoutesAsync(id, default)).Operator);
    }

    [Fact]
    public async Task StartCampaign_DisabledPinnedOperator_RejectsWithoutSubstitution()
    {
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignWithOperatorsAsync((ContactChannel.Email, "EmailMockAgnostic"));
        _catalog.Items.Clear();
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnostic", false));
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));

        await Assert.ThrowsAsync<ChannelOperatorUnavailableException>(() => _service.StartCampaignAsync(id, default));

        var stored = await _service.GetCampaignAsync(id, default);
        Assert.Equal(CampaignStatus.Draft, stored!.Status);
        Assert.Null(stored.StartedAt);
        Assert.Equal("EmailMockAgnostic", Assert.Single(await _campaignRepository.GetRoutesAsync(id, default)).Operator);
    }

    [Fact]
    public async Task StartCampaign_ZeroEnabledOperators_DraftCreatedAndStartRejected()
    {
        var service = new CampaignService(_campaignRepository, _deliveryRepository, _recipientRepository, new TestCatalog());
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));

        var id = (await service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Email], default)).Id;

        Assert.Equal(CampaignStatus.Draft, (await service.GetCampaignAsync(id, default))!.Status);
        await Assert.ThrowsAsync<ChannelOperatorUnavailableException>(() => service.StartCampaignAsync(id, default));
        Assert.Equal(CampaignStatus.Draft, (await service.GetCampaignAsync(id, default))!.Status);
    }

    [Fact]
    public async Task CreateCampaign_InvalidTextRejectsBeforeCallingRepository()
    {
        _campaignRepository.OnCreateSnapshot = (_, _, _) => Assert.Fail("Проверка текста должна предшествовать записи.");

        var error = await Assert.ThrowsAsync<CampaignMessageValidationException>(() =>
            _service.CreateCampaignAsync("Кампания", new string('t', 4096) + "😀", null, [ContactChannel.Telegram], default));

        Assert.Equal("messageText", error.ParamName);
        Assert.Contains("4096 символов", error.Reason);
    }

    [Theory]
    [InlineData(" \t")]
    [InlineData("te\0xt")]
    public async Task UpdateCampaign_InvalidTextRejectsEvenWithoutSavedChannels(string messageText)
    {
        var campaign = await _campaignRepository.Create(Campaign.Create("Кампания", "Текст"), default);

        var error = await Assert.ThrowsAsync<CampaignMessageValidationException>(() =>
            _service.UpdateCampaignAsync(campaign.Id, "Новое имя", messageText, default));

        Assert.Equal("messageText", error.ParamName);
        Assert.Equal("Кампания", campaign.Name);
        Assert.Equal("Текст", campaign.MessageText);
        Assert.Equal(0, _campaignRepository.UpdateCount);
    }

    [Fact]
    public async Task UpdateCampaign_TextOverTelegramLimit_RejectsBeforeSave()
    {
        _deliveryRepository.OnFormSnapshotDeliveries = (_, _) => Task.FromResult(0);
        var id = (await _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Telegram], default)).Id;
        var updatesBefore = _campaignRepository.UpdateCount;

        var error = await Assert.ThrowsAsync<CampaignMessageValidationException>(() =>
            _service.UpdateCampaignAsync(id, "Новое имя", new string('t', 4096) + "😀", default));

        Assert.Equal("messageText", error.ParamName);
        Assert.Contains("Для telegram текст сообщения должен содержать не более 4096 символов.", error.Message);
        var stored = (await _service.GetCampaignAsync(id, default))!;
        Assert.Equal("Текст", stored.MessageText);
        Assert.Equal("Кампания", stored.Name);
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Equal(updatesBefore, _campaignRepository.UpdateCount);
    }

    [Fact]
    public async Task UpdateCampaign_TextAtTelegramLimitAndNameOnly_KeepsText()
    {
        _deliveryRepository.OnFormSnapshotDeliveries = (_, _) => Task.FromResult(0);
        var id = (await _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Telegram], default)).Id;
        var boundary = new string('t', 4095) + "😀";

        var updated = await _service.UpdateCampaignAsync(id, "Кампания", boundary, default);
        Assert.Equal(boundary, updated.MessageText);

        var renamed = await _service.UpdateCampaignAsync(id, "Новое имя", updated.MessageText, default);
        Assert.Equal("Новое имя", renamed.Name);
        Assert.Equal(boundary, renamed.MessageText);
        Assert.Equal(boundary, (await _service.GetCampaignAsync(id, default))!.MessageText);
    }

    [Fact]
    public async Task ResumeCampaign_AfterSettingsChange_KeepsPinnedRoute()
    {
        _recipientRepository.Items.Add(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow));
        var id = await CreateCampaignAsync();
        await _service.StartCampaignAsync(id, default);
        await _service.PauseCampaignAsync(id, default);
        _catalog.Items.Clear();
        _catalog.Items.Add(new OperatorRoute(ContactChannel.Email, "EmailMockAgnosticHttp", true));

        await _service.ResumeCampaignAsync(id, default);

        Assert.Equal(CampaignStatus.InProgress, (await _service.GetCampaignAsync(id, default))!.Status);
        Assert.Equal("EmailMockAgnostic", Assert.Single(await _campaignRepository.GetRoutesAsync(id, default)).Operator);
    }
}
