using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators.Email;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Channels")]
public sealed class ChannelsApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task ListsSupportedChannelsInBothSenderModes()
    {
        foreach (var mode in new[] { TestSenderMode.Inprocess, TestSenderMode.Http })
        {
            await using var app = await StartApiAsync(mode);
            using var client = CreateClient(app);
            using var response = await client.GetAsync("/api/channels");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new[] { "email", "probe-demo", "telegram" }, await response.Content.ReadFromJsonAsync<string[]>());
        }
    }

    [PostgresFact]
    public async Task AllIncludesContactsWithoutASelectedAddressAndAllowsZeroDeliveries()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var contact = await contacts.CreateAsync(Contact.Create([("telegram", "42")], DateTime.UtcNow), default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        foreach (var fields in new[] { "", """, "contactIds":null""" })
        {
            using var request = CampaignRequest(""", "selection":"all", "channels":["email"]""" + fields);
            using var response = await client.PostAsync("/api/campaigns", request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var campaign = await response.Content.ReadFromJsonAsync<JsonElement>();
            var campaignId = campaign.GetProperty("id").GetGuid();
            Assert.Equal("Draft", campaign.GetProperty("status").GetString());
            var selected = await db.CampaignContacts.SingleAsync(row => row.CampaignId == campaignId);
            Assert.Equal(contact.Id, selected.ContactId);
            Assert.False(await db.Deliveries.AnyAsync(d => d.CampaignId == campaignId));
            var details = await client.GetFromJsonAsync<JsonElement>(response.Headers.Location);
            var formation = details.GetProperty("formation");
            Assert.Equal(1, formation.GetProperty("selectedContactCount").GetInt32());
            Assert.Equal(0, formation.GetProperty("createdDeliveryCount").GetInt32());
            Assert.Equal(1, formation.GetProperty("skippedDeliveryCount").GetInt32());

            using var started = await client.PostAsync($"/api/campaigns/{campaignId}/start", null);
            await AssertImmediatelyCompleted(started);
            Assert.False(await db.Deliveries.AnyAsync(d => d.CampaignId == campaignId));
            using var repeatedStart = await client.PostAsync($"/api/campaigns/{campaignId}/start", null);
            Assert.Equal(HttpStatusCode.Conflict, repeatedStart.StatusCode);
        }
    }

    [PostgresFact]
    public async Task InvalidCreationReturnsProblemDetailsWithoutWritingCampaignRows()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var contact = await campaigns.CreateRecipientAsync("test@example.com", default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var invalidFields = new[]
        {
            ("", "Укажите режим выборки"),
            (""", "channels":["email"]""", "Укажите режим выборки"),
            (""", "selection":null, "channels":["email"]""", "Укажите режим выборки"),
            (""", "selection":"all" """, "Укажите каналы кампании"),
            (""", "selection":"all", "channels":null """, "Укажите каналы кампании"),
            (""", "selection":"All", "channels":["email"]""", "Допустимые режимы выборки"),
            (""", "selection":"contactIds", "channels":["email"]""", "укажите хотя бы один контакт"),
            (""", "selection":"contactIds", "contactIds":[], "channels":["email"]""", "Укажите хотя бы один контакт"),
            ($$""", "selection":"all", "contactIds":["{{contact.Id}}"], "channels":["email"]""", "поле contactIds"),
            ($$""", "selection":"contactIds", "contactIds":["{{contact.Id}}","{{Guid.NewGuid()}}"], "channels":["email"]""",
                "выбранных контактов не найдены"),
            (""", "selection":"contactIds", "contactIds":["bad-uuid"], "channels":["email"]""", "$.contactIds[0]")
        };
        var invalidChannels = new[]
        {
            ("[]", "Укажите хотя бы один канал"), ("""["sms"]""", "Допустимые каналы"),
            ("""["Email"]""", "Допустимые каналы"), ("""[""]""", "Допустимые каналы"),
            ("[null]", "Допустимые каналы"), ("1", "$.channels")
        };
        foreach (var (fields, reason) in invalidFields.Concat(invalidChannels.Select(
            item => ($""", "selection":"all", "channels":{item.Item1}""", item.Item2))))
        {
            using var request = CampaignRequest(fields);
            using var response = await client.PostAsync("/api/campaigns", request);
            await AssertBadRequest(response, reason, db);
        }
    }

    [PostgresFact]
    public async Task PublicCreationValidatesNameAndTextLimitsBeforeWriting()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var overBoundary = new string('t', 4096) + "😀";
        var invalid = new (string? Name, string? Text, string Channel, string Reason)[]
        {
            (null, "text", "email", "Укажите название"), ("", "text", "email", "Укажите название"),
            (" \t", "text", "email", "Укажите название"), (new string('n', 256), "text", "email", "255 символов"),
            ("name", null, "email", "Укажите текст"), ("name", "", "email", "Укажите текст"),
            ("name", " \t", "email", "Укажите текст"), ("name", overBoundary, "telegram", "4096 символов"),
            ("na\0me", "text", "email", "нулевой символ"), ("name", "te\0xt", "email", "нулевой символ")
        };
        foreach (var (name, messageText, channel, reason) in invalid)
        {
            using var response = await client.PostAsJsonAsync("/api/campaigns",
                new { name, messageText, selection = "all", channels = new[] { channel } });
            await AssertBadRequest(response, reason, db);
        }
        using var mixed = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Mixed channels", messageText = overBoundary, selection = "all",
            channels = new[] { "email", "telegram" }
        });
        await AssertBadRequest(mixed, "4096 символов", db);

        // Повторяющийся канал учитывается один раз: одно сообщение о лимите.
        using var duplicated = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Duplicate channels", messageText = overBoundary, selection = "all",
            channels = new[] { "telegram", "telegram" }
        });
        Assert.Equal(HttpStatusCode.BadRequest, duplicated.StatusCode);
        var problem = await duplicated.Content.ReadFromJsonAsync<JsonElement>();
        var limitErrors = problem.GetProperty("errors").EnumerateObject()
            .SelectMany(field => field.Value.EnumerateArray())
            .Select(message => message.GetString())
            .Count(message => message!.Contains("4096 символов"));
        Assert.Equal(1, limitErrors);
        await AssertEmptyCampaigns(db);

        var boundaryName = new string('n', 254) + "😀";
        foreach (var (channel, length) in new[] { ("telegram", 4096), ("email", 4097) })
        {
            var messageText = new string('t', length - 1) + "😀";
            using var response = await client.PostAsJsonAsync("/api/campaigns",
                new { name = boundaryName, messageText, selection = "all", channels = new[] { channel } });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(boundaryName, body.GetProperty("name").GetString());
            Assert.Equal(messageText, body.GetProperty("messageText").GetString());
            Assert.Equal("Draft", body.GetProperty("status").GetString());
        }
        Assert.Equal(2, await db.Campaigns.CountAsync());
        Assert.False(await db.CampaignContacts.AnyAsync());
        Assert.False(await db.Deliveries.AnyAsync());
    }

    [PostgresFact]
    public async Task PostRejectsUnknownOperatorBeforeCallingMessageRule()
    {
        var format = new FormatChannel();
        using var registration = ChannelRegistry.Register(format);
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        using var response = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Campaign", messageText = "text", selection = "all",
            channels = new[] { format.Name, ContactChannel.Email },
            operators = new[] { new { channel = format.Name, name = "unknown" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = Assert.Single(problem.GetProperty("errors").EnumerateObject());
        Assert.Equal("operators", error.Name);
        Assert.Contains("Неизвестная пара оператора", Assert.Single(error.Value.EnumerateArray()).GetString());
        Assert.Equal(0, format.ValidationCount);
        await AssertEmptyCampaigns(db);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartRejectsMissingOperatorBeforeWorkerCanCapture(bool mixed)
    {
        await using var app = await StartApiAsync(recordEmailRequests: true);
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        await contacts.CreateAsync(Contact.Create([("email", "test@example.com"), ("telegram", "42")], DateTime.UtcNow), default);
        var channels = mixed ? new[] { "email", "telegram" } : ["telegram"];
        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Multiple channels", messageText = "text", selection = "all",
            channels
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var campaignId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.True(await db.CampaignChannels.AnyAsync(c => c.CampaignId == campaignId && c.Channel == "telegram"));

        using var rejected = await client.PostAsync($"/api/campaigns/{campaignId}/start", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("telegram", problem.GetProperty("detail").GetString());
        var stored = (await campaigns.GetCampaignAsync(campaignId, default))!;
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Null(stored.StartedAt);

        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Assert.Empty(await processing.CaptureBatchAsync(1, "worker", TimeSpan.FromSeconds(60), default));
        Assert.Empty(_sender.Requests);
        var deliveries = await db.Deliveries.AsNoTracking().Where(d => d.CampaignId == campaignId).ToListAsync();
        Assert.Equal(channels, deliveries.Select(delivery => delivery.Channel).Order());
        Assert.All(deliveries, delivery =>
        {
            Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
            Assert.Null(delivery.WorkerId);
            Assert.Null(delivery.LockExpiresAt);
        });
    }

    [PostgresFact]
    public async Task EmptyMigratedSnapshotStartsAndCompletesWithoutInventingDeliveries()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var campaign = Campaign.Create("Migrated draft", "Text");
        db.Campaigns.Add(campaign);
        await db.SaveChangesAsync();

        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var started = await client.PostAsync($"/api/campaigns/{campaign.Id}/start", null);
        await AssertImmediatelyCompleted(started);
        Assert.False(await db.CampaignChannels.AnyAsync());
        Assert.False(await db.CampaignContacts.AnyAsync());
        Assert.False(await db.Deliveries.AnyAsync());
    }

    [PostgresFact]
    public async Task UnavailableSavedChannelBlocksStartEvenWithoutDeliveries()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var request = CampaignRequest(""", "selection":"all", "channels":["telegram"]""");
        using var created = await client.PostAsync("/api/campaigns", request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("telegram", await db.CampaignChannels.Where(row => row.CampaignId == id)
            .Select(row => row.Channel).SingleAsync());
        Assert.False(await db.Deliveries.AnyAsync(row => row.CampaignId == id));

        using var result = await client.PostAsync($"/api/campaigns/{id}/start", null);

        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        var problem = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("telegram", problem.GetProperty("detail").GetString());
        var stored = await db.Campaigns.SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Null(stored.StartedAt);
    }

    private static async Task AssertImmediatelyCompleted(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Completed", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("completedAt").GetDateTime() >= body.GetProperty("startedAt").GetDateTime());
    }

    private static StringContent CampaignRequest(string fields) =>
        new($$"""{"name":"Campaign","messageText":"text"{{fields}}}""", Encoding.UTF8, "application/json");

    private static async Task AssertBadRequest(HttpResponseMessage response, string reason, AppDbContext db)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        var reasons = string.Join(" ", problem.GetProperty("errors").EnumerateObject()
            .SelectMany(field => field.Value.EnumerateArray()).Select(message => message.GetString()));
        Assert.Contains(reason, reasons);
        await AssertEmptyCampaigns(db);
    }
}
