using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PackCall.Api.Controllers;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Api")]
public class ApiControllerTests
{
    private readonly FakeDeliveryRepository _deliveries = new();
    private readonly FakeContactRepository _recipients = new();
    private readonly FakeCampaignRepository _campaigns;
    private readonly ICampaignService _service;

    public ApiControllerTests()
    {
        _campaigns = new FakeCampaignRepository(_deliveries, _recipients);
        _service = new CampaignService(_campaigns, _deliveries, _recipients,
            TestCatalog.WithEmail("EmailMockAgnostic"));
    }

    [Fact]
    public async Task CreateRecipient_ReturnsCreatedResourceAndIncludesItInNewCampaign()
    {
        var recipients = new RecipientsController(_service);
        var created = await recipients.CreateRecipient(
            new CreateRecipientRequest { Email = " User@Example.com " }, CancellationToken.None);

        var result = Assert.IsType<CreatedAtActionResult>(created.Result);
        var recipient = Assert.IsType<RecipientResponse>(result.Value);
        Assert.Equal(nameof(RecipientsController.GetRecipient), result.ActionName);
        Assert.Equal(recipient.Id, result.RouteValues!["id"]);
        Assert.Equal("user@example.com", recipient.Email);

        var campaign = await _service.CreateCampaignAsync("Кампания", "Текст", null, [ContactChannel.Email], default);
        var delivery = Assert.Single(_deliveries.Items);
        Assert.Equal(campaign.Id, delivery.CampaignId);
        Assert.Equal(recipient.Id, delivery.ContactId);
        Assert.Equal(recipient.Email, delivery.AddressSnapshot);
    }

    [Fact]
    public async Task CampaignEndpoints_CreateReadAndPatchPreserveOtherField()
    {
        var controller = new CampaignsController(_service);
        var contact = Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow);
        _recipients.Items.Add(contact);
        _campaigns.OnCreateSnapshot = (campaign, contactIds, channels) =>
        {
            Assert.NotNull(contactIds);
            Assert.Equal(contact.Id, Assert.Single(contactIds));
            Assert.Equal(ContactChannel.Email, Assert.Single(channels));
            Assert.Equal(CampaignStatus.Forming, campaign.Status);
        };
        _campaigns.OnGet = () => throw new InvalidOperationException("POST не должен повторно читать кампанию.");
        var created = await controller.CreateCampaign(
            new CreateCampaignRequest
            {
                Name = "Название", MessageText = "Текст", Selection = "contactIds",
                ContactIds = [contact.Id], Channels = [ContactChannel.Email]
            }, CancellationToken.None);
        _campaigns.OnGet = null;
        var result = Assert.IsType<CreatedAtActionResult>(created.Result);
        var campaign = Assert.IsType<CampaignResponse>(result.Value);
        Assert.Equal(CampaignStatus.Draft, campaign.Status);
        Assert.Equal(nameof(CampaignsController.GetCampaign), result.ActionName);
        Assert.Equal(campaign.Id, result.RouteValues!["id"]);

        var detail = await controller.GetCampaign(campaign.Id, CancellationToken.None);
        var response = Assert.IsType<CampaignDetailsResponse>(Assert.IsType<OkObjectResult>(detail.Result).Value);
        Assert.Equal(1, response.Deliveries.Total);
        Assert.Equal(1, response.Deliveries.Waiting);

        var patched = await controller.UpdateCampaign(campaign.Id,
            new UpdateCampaignRequest { Name = "Новое название" }, CancellationToken.None);
        var updated = Assert.IsType<CampaignResponse>(Assert.IsType<OkObjectResult>(patched.Result).Value);
        Assert.Equal("Новое название", updated.Name);
        Assert.Equal("Текст", updated.MessageText);
    }

    [Fact]
    public async Task GetCampaign_CountsUnknownStatusesAndOnlyOwnDeliveries()
    {
        var campaign = Campaign.Create("A", "Текст");
        var other = Campaign.Create("B", "Текст");
        await _campaigns.Create(campaign, default);
        await _campaigns.Create(other, default);

        await AssertStatistics(campaign, new(0, 0, 0, 0, 0, 0, 0));
        AddDelivery(campaign, (DeliveryStatus)99);
        await AssertStatistics(campaign, new(1, 0, 0, 0, 0, 0, 0));

        AddDelivery(other, DeliveryStatus.Waiting);
        AddDelivery(campaign, DeliveryStatus.Waiting);
        for (var i = 0; i < 2; i++) AddDelivery(campaign, DeliveryStatus.InProgress);
        AddDelivery(other, DeliveryStatus.Failed);
        for (var i = 0; i < 3; i++) AddDelivery(campaign, DeliveryStatus.Sent);
        for (var i = 0; i < 4; i++) AddDelivery(campaign, DeliveryStatus.Failed);
        AddDelivery(campaign, DeliveryStatus.Unknown);
        AddDelivery(campaign, DeliveryStatus.Cancelled);

        await AssertStatistics(campaign, new(13, 1, 2, 3, 4, 1, 1));
        await AssertStatistics(other, new(2, 1, 0, 0, 1, 0, 0));
    }

    [Fact]
    public async Task GetCampaign_CountsAllStatusesForLargeCampaign()
    {
        var campaign = Campaign.Create("Кампания", "Текст");
        await _campaigns.Create(campaign, default);

        for (var i = 0; i < 1024; i++)
        {
            AddDelivery(campaign, DeliveryStatus.Waiting);
            AddDelivery(campaign, DeliveryStatus.InProgress);
            AddDelivery(campaign, DeliveryStatus.Sent);
            AddDelivery(campaign, DeliveryStatus.Failed);
        }

        await AssertStatistics(campaign, new(4096, 1024, 1024, 1024, 1024, 0, 0));
    }

    private void AddDelivery(Campaign campaign, DeliveryStatus status)
    {
        var delivery = DeliveryTestData.CreateDelivery(campaign.Id, Guid.NewGuid(), "user@example.com", DateTime.UnixEpoch);
        typeof(Delivery).GetProperty(nameof(Delivery.DeliveryStatus))!.SetValue(delivery, status);
        _deliveries.Add(delivery);
    }

    private async Task AssertStatistics(Campaign campaign, DeliveryStatusCounts expected)
    {
        (Guid Id, DeliveryStatus Status)[] Snapshot() =>
            _deliveries.Items.Select(delivery => (delivery.Id, delivery.DeliveryStatus)).ToArray();

        var before = Snapshot();
        Assert.Equal(expected, _deliveries.CountStatuses(campaign.Id));
        Assert.Equal(before, Snapshot());

        var detail = await new CampaignsController(_service).GetCampaign(campaign.Id, default);
        var response = Assert.IsType<CampaignDetailsResponse>(Assert.IsType<OkObjectResult>(detail.Result).Value);
        var properties = JsonSerializer.SerializeToElement(response.Deliveries, JsonSerializerOptions.Web).EnumerateObject();
        (string Name, int Count)[] counts =
        [
            ("total", expected.Total), ("waiting", expected.Waiting), ("inProgress", expected.InProgress),
            ("sent", expected.Sent), ("failed", expected.Failed),
            ("unknown", expected.Unknown), ("cancelled", expected.Cancelled)
        ];
        Assert.Equal(counts, properties.Select(field => (field.Name, field.Value.GetInt32())).ToArray());
        Assert.Equal(expected.Total, response.Formation.CreatedDeliveryCount);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task ReadEndpoints_ReportMissingResourcesAndPageTotals()
    {
        var campaigns = new CampaignsController(_service);
        var deliveries = new DeliveriesController(_service);
        var recipients = new RecipientsController(_service);

        Assert.IsType<NotFoundResult>((await campaigns.GetCampaign(Guid.NewGuid(), CancellationToken.None)).Result);
        Assert.IsType<NotFoundResult>((await deliveries.GetDelivery(Guid.NewGuid(), CancellationToken.None)).Result);
        Assert.IsType<NotFoundResult>((await recipients.GetRecipient(Guid.NewGuid(), CancellationToken.None)).Result);

        _recipients.Items.AddRange(Enumerable.Range(0, 3)
            .Select(index => Contact.Create([(ContactChannel.Email, $"user{index}@example.com")], DateTime.UtcNow)));
        var page = await recipients.GetRecipients(2, 2, CancellationToken.None);
        var response = Assert.IsType<PageResponse<RecipientResponse>>(
            Assert.IsType<OkObjectResult>(page.Result).Value);
        Assert.Single(response.Items);
        Assert.Equal(3, response.TotalCount);
        Assert.Equal(2, response.TotalPages);
    }
}
