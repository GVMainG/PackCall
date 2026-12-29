using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignEditApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task PatchTelegramTextChecksLimitAndRejectedPatchKeepsDraftAndSnapshot()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var id = await CreateDraftAsync(client, "Telegram draft", "Исходный текст", ["telegram"]);
        var boundary = new string('t', 4095) + "😀";
        using var accepted = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { messageText = boundary });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(boundary, (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("messageText").GetString());

        var deliveriesBefore = await db.Deliveries.AsNoTracking().Where(d => d.CampaignId == id).ToListAsync();
        Assert.NotEmpty(deliveriesBefore);
        var snapshotBefore = deliveriesBefore.Select(Snapshot).Order().ToArray();
        var channelsBefore = await db.CampaignChannels.Where(row => row.CampaignId == id).Select(row => row.Channel).ToListAsync();
        var contactsBefore = await db.CampaignContacts.Where(row => row.CampaignId == id).Select(row => row.ContactId).ToListAsync();
        var updatedAt = await db.Campaigns.Where(row => row.Id == id).Select(row => row.UpdatedAt).SingleAsync();

        using var rejected = await client.PatchAsJsonAsync($"/api/campaigns/{id}",
            new { name = "Отклонённое имя", messageText = new string('t', 4096) + "😀" });
        await AssertTextProblemAsync(rejected, "4096 символов");

        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var campaign = details.GetProperty("campaign");
        Assert.Equal("Telegram draft", campaign.GetProperty("name").GetString());
        Assert.Equal(boundary, campaign.GetProperty("messageText").GetString());
        Assert.Equal("Draft", campaign.GetProperty("status").GetString());
        Assert.Equal(updatedAt, await db.Campaigns.Where(row => row.Id == id).Select(row => row.UpdatedAt).SingleAsync());
        Assert.Equal(["telegram"], details.GetProperty("formation").GetProperty("channels")
            .EnumerateArray().Select(channel => channel.GetString()!).ToArray());
        // INV-1: отклонённый PATCH не меняет снимок выборки и адреса доставок.
        Assert.Equal(snapshotBefore, (await db.Deliveries.AsNoTracking().Where(d => d.CampaignId == id).ToListAsync())
            .Select(Snapshot).Order().ToArray());
        Assert.Equal(channelsBefore, await db.CampaignChannels.Where(row => row.CampaignId == id).Select(row => row.Channel).ToListAsync());
        Assert.Equal(contactsBefore, await db.CampaignContacts.Where(row => row.CampaignId == id).Select(row => row.ContactId).ToListAsync());

        using var renamed = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { name = "Новое имя" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var body = await renamed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Новое имя", body.GetProperty("name").GetString());
        Assert.Equal(boundary, body.GetProperty("messageText").GetString());
    }

    [PostgresTheory]
    [InlineData("Старый текст")]
    [InlineData(" \t")]
    public async Task PatchNameOnlyKeepsLegacyTextWithoutCallingChannel(string legacyText)
    {
        var format = new FormatChannel();
        using var registration = ChannelRegistry.Register(format);
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        await contacts.CreateAsync(Contact.Create([(format.Name, "42")], DateTime.UtcNow), default);
        var id = await CreateDraftAsync(client, "Черновик", "[text] Текст", [format.Name]);
        Assert.Equal(1, format.ValidationCount);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync();
        Assert.Equal(1, await db.Campaigns.Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.MessageText, legacyText)));

        using var renamed = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { name = "Новое имя" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var campaign = details.GetProperty("campaign");
        Assert.Equal("Новое имя", campaign.GetProperty("name").GetString());
        Assert.Equal(legacyText, campaign.GetProperty("messageText").GetString());
        Assert.Equal("Draft", campaign.GetProperty("status").GetString());
        Assert.Equal(1, format.ValidationCount);
        Assert.Equal(Snapshot(delivery), Snapshot(await db.Deliveries.AsNoTracking().SingleAsync()));
        Assert.Equal(format.Name, await db.CampaignChannels.Select(row => row.Channel).SingleAsync());
        Assert.Equal(delivery.ContactId, await db.CampaignContacts.Select(row => row.ContactId).SingleAsync());
    }

    [PostgresFact]
    public async Task PatchPausedCampaignReturnsConflictEvenWhenTextExceedsLimit()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var id = await CreateDraftAsync(client, "Telegram campaign", "Текст", ["telegram"]);
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Campaigns.Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Status, CampaignStatus.Paused)));

        using var rejected = await client.PatchAsJsonAsync($"/api/campaigns/{id}",
            new { name = "Отклонённое имя", messageText = new string('t', 4096) + "😀" });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var campaign = details.GetProperty("campaign");
        Assert.Equal("Telegram campaign", campaign.GetProperty("name").GetString());
        Assert.Equal("Текст", campaign.GetProperty("messageText").GetString());
        Assert.Equal("Paused", campaign.GetProperty("status").GetString());
    }

    [PostgresFact]
    public async Task PostAndPatchCheckStandaloneChannelFormat()
    {
        var format = new FormatChannel();
        using var registration = ChannelRegistry.Register(format);
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        using var invalidCreate = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Draft", messageText = "text", selection = "all", channels = new[] { format.Name } });
        await AssertTextProblemAsync(invalidCreate, FormatChannel.InvalidMessage, "MessageText");
        await AssertEmptyCampaigns(db);

        var id = await CreateDraftAsync(client, "Draft", "[text] Original", [format.Name]);
        using var invalidEdit = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { messageText = "invalid" });
        await AssertTextProblemAsync(invalidEdit, FormatChannel.InvalidMessage);
        Assert.Equal("[text] Original", await db.Campaigns.Where(row => row.Id == id).Select(row => row.MessageText).SingleAsync());

        using var validEdit = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { messageText = "[text] Replacement" });
        Assert.Equal(HttpStatusCode.OK, validEdit.StatusCode);
        Assert.Equal("[text] Replacement", await db.Campaigns.Where(row => row.Id == id).Select(row => row.MessageText).SingleAsync());
        Assert.Equal(4, format.ValidationCount);
    }

    [PostgresFact]
    public async Task PostAndPatchCheckChannelFormatAndKeepDeliveryRoutes()
    {
        var format = new FormatChannel();
        using var registration = ChannelRegistry.Register(format);
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var contact = await contacts.CreateAsync(Contact.Create(
            [(format.Name, "42"), (ContactChannel.Email, "user@example.com")], DateTime.UtcNow), default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var channels = new[] { ContactChannel.Email, format.Name, format.Name };
        var operators = new[] { new { channel = ContactChannel.Email, name = "EmailMockAgnostic" } };
        using var invalidCreate = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Mixed draft", messageText = "text", selection = "all", channels, operators });
        await AssertTextProblemAsync(invalidCreate, FormatChannel.InvalidMessage, "MessageText");
        Assert.Equal(1, format.ValidationCount);
        await AssertEmptyCampaigns(db);

        using var created = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Mixed draft", messageText = "[text] Original", selection = "all", channels, operators });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(2, format.ValidationCount);
        var before = await ReadDeliveriesAsync();
        var email = Assert.Single(before, row => row.Channel == ContactChannel.Email);
        Assert.Equal("EmailMockAgnostic", email.Operator);
        Assert.Equal("user@example.com", email.AddressSnapshot);
        Assert.Equal("42", Assert.Single(before, row => row.Channel == format.Name).AddressSnapshot);
        Assert.Equal(2, before.Length);
        Assert.All(before, row => Assert.Equal(contact.Id, row.ContactId));
        var routes = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();
        var pinned = await routes.GetRoutesAsync(id, default);
        Assert.Contains((ContactChannel.Email, "EmailMockAgnostic"), pinned);

        var saved = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        using var invalidEdit = await client.PatchAsJsonAsync($"/api/campaigns/{id}",
            new { name = "Rejected", messageText = "different text" });
        await AssertTextProblemAsync(invalidEdit, FormatChannel.InvalidMessage);
        Assert.Equal(3, format.ValidationCount);
        var after = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal((saved.Name, saved.MessageText, saved.UpdatedAt), (after.Name, after.MessageText, after.UpdatedAt));
        Assert.Equal(before.Select(Snapshot), (await ReadDeliveriesAsync()).Select(Snapshot));

        using var changed = await client.PatchAsJsonAsync($"/api/campaigns/{id}",
            new { messageText = "[text] " + new string('t', 4096) + "😀" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(4, format.ValidationCount);
        Assert.Equal(before.Select(Snapshot), (await ReadDeliveriesAsync()).Select(Snapshot));
        Assert.Equal(pinned, await routes.GetRoutesAsync(id, default));

        using var renamed = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { name = "Renamed" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(4, format.ValidationCount);
        Assert.Equal(before.Select(Snapshot), (await ReadDeliveriesAsync()).Select(Snapshot));
        Assert.Equal(pinned, await routes.GetRoutesAsync(id, default));

        Task<Delivery[]> ReadDeliveriesAsync() => db.Deliveries.AsNoTracking()
            .Where(row => row.CampaignId == id).OrderBy(row => row.Channel).ToArrayAsync();
    }

    [PostgresFact]
    public async Task PatchEmailAcceptsLongTextAndRejectsWhitespaceAndNullCharacter()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var id = await CreateDraftAsync(client, "Email draft", "text", [ContactChannel.Email]);
        var messageText = new string('t', 4096) + "😀";
        using var accepted = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { messageText });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(messageText, (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("messageText").GetString());

        var invalid = new[] { (Text: " \t", Reason: "Укажите текст"), (Text: "te\0xt", Reason: "нулевой символ") };
        foreach (var (text, reason) in invalid)
        {
            using var rejected = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { messageText = text });
            await AssertTextProblemAsync(rejected, reason);
        }
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(messageText, await db.Campaigns.Where(row => row.Id == id).Select(row => row.MessageText).SingleAsync());
    }

    private static async Task<Guid> CreateDraftAsync(HttpClient client, string name, string messageText, string[] channels)
    {
        using var created = await client.PostAsJsonAsync("/api/campaigns",
            new { name, messageText, selection = "all", channels });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task AssertTextProblemAsync(
        HttpResponseMessage response, string reason, string field = "messageText")
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        var error = Assert.Single(problem.GetProperty("errors").EnumerateObject());
        Assert.Equal(field, error.Name);
        Assert.Contains(reason, Assert.Single(error.Value.EnumerateArray()).GetString());
    }
}

internal sealed class FormatChannel : IChannel
{
    public const string InvalidMessage = "Сообщение должно начинаться с [text].";
    public string Name => "formatted";
    public int ValidationCount { get; private set; }

    public string? ValidateMessage(string text)
    {
        ValidationCount++;
        return text.StartsWith("[text]", StringComparison.Ordinal) ? null : InvalidMessage;
    }

    public string NormalizeAddress(string? address)
    {
        var value = address?.Trim() ?? "";
        if (value.Length == 0)
            throw new ContactValidationException("Укажите адрес пробного канала.");
        return value;
    }
}
