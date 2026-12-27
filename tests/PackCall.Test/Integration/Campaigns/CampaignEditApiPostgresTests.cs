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

// Регрессия E08-REQ-04: лимиты сохранённых каналов применяются и при PATCH текста черновика.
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

        using var rejected = await client.PatchAsJsonAsync($"/api/campaigns/{id}",
            new { name = "Отклонённое имя", messageText = new string('t', 4096) + "😀" });
        await AssertLimitProblemAsync(rejected, "telegram", 4096);

        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var campaign = details.GetProperty("campaign");
        Assert.Equal("Telegram draft", campaign.GetProperty("name").GetString());
        Assert.Equal(boundary, campaign.GetProperty("messageText").GetString());
        Assert.Equal("Draft", campaign.GetProperty("status").GetString());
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

    [PostgresFact]
    public async Task PatchNameOnlyKeepsLegacyTelegramTextOverLimit()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var id = await CreateDraftAsync(client, "Telegram draft", "Текст", ["telegram"]);
        var legacyText = new string('t', 4096) + "😀";
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Campaigns.Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.MessageText, legacyText)));

        using var renamed = await client.PatchAsJsonAsync($"/api/campaigns/{id}", new { name = "Новое имя" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var campaign = details.GetProperty("campaign");
        Assert.Equal("Новое имя", campaign.GetProperty("name").GetString());
        Assert.Equal(legacyText, campaign.GetProperty("messageText").GetString());
        Assert.Equal("Draft", campaign.GetProperty("status").GetString());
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
    public async Task PatchChecksThirdChannelLimitAloneAndMixedWithEmail()
    {
        using var registration = ChannelRegistry.Register(new LimitedChannel());
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        await contacts.CreateAsync(Contact.Create([("limited", "42"), (ContactChannel.Email, "user@example.com")], DateTime.UtcNow), default);

        string[][] channelSets = [["limited"], ["email", "limited"]];
        foreach (var channels in channelSets)
        {
            using var invalidCreate = await client.PostAsJsonAsync("/api/campaigns",
                new { name = "Limited draft", messageText = "abcde", selection = "all", channels });
            await AssertLimitProblemAsync(invalidCreate, "limited", 4, "MessageText");
        }
        await AssertEmptyCampaigns(scope.ServiceProvider.GetRequiredService<AppDbContext>());

        var limitedId = await CreateDraftAsync(client, "Limited draft", "text", ["limited"]);
        using var atLimit = await client.PatchAsJsonAsync($"/api/campaigns/{limitedId}", new { messageText = "abcd" });
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
        using var overLimit = await client.PatchAsJsonAsync($"/api/campaigns/{limitedId}", new { messageText = "abcde" });
        await AssertLimitProblemAsync(overLimit, "limited", 4);
        Assert.Equal("abcd", (await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{limitedId}"))
            .GetProperty("campaign").GetProperty("messageText").GetString());

        var mixedId = await CreateDraftAsync(client, "Mixed draft", "abcd", ["email", "limited"]);
        using var mixedOver = await client.PatchAsJsonAsync($"/api/campaigns/{mixedId}", new { messageText = "abcde" });
        await AssertLimitProblemAsync(mixedOver, "limited", 4);
        Assert.Equal("abcd", (await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{mixedId}"))
            .GetProperty("campaign").GetProperty("messageText").GetString());
        using var mixedAtLimit = await client.PatchAsJsonAsync($"/api/campaigns/{mixedId}", new { messageText = "ab😀c" });
        Assert.Equal(HttpStatusCode.OK, mixedAtLimit.StatusCode);

        var emailId = await CreateDraftAsync(client, "Email draft", "text", [ContactChannel.Email]);
        using var emailLong = await client.PatchAsJsonAsync($"/api/campaigns/{emailId}", new { messageText = new string('t', 4097) });
        Assert.Equal(HttpStatusCode.OK, emailLong.StatusCode);
        Assert.Equal(new string('t', 4097), (await emailLong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("messageText").GetString());
    }

    [PostgresFact]
    public async Task CreateStillRejectsTelegramTextOverLimit()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var response = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Create regression", messageText = new string('t', 4097), selection = "all", channels = new[] { "telegram" } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        var reasons = string.Join(" ", problem.GetProperty("errors").EnumerateObject()
            .SelectMany(field => field.Value.EnumerateArray()).Select(message => message.GetString()));
        Assert.Contains("4096 символов", reasons);
        await using var scope = _provider!.CreateAsyncScope();
        await AssertEmptyCampaigns(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static async Task<Guid> CreateDraftAsync(HttpClient client, string name, string messageText, string[] channels)
    {
        using var created = await client.PostAsJsonAsync("/api/campaigns",
            new { name, messageText, selection = "all", channels });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task AssertLimitProblemAsync(
        HttpResponseMessage response, string channel, int limit, string field = "messageText")
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        // ArgumentException.Message добавляет суффикс имени параметра: сверяем базовое сообщение create как подстроку.
        var messages = string.Join(" ", problem.GetProperty("errors").GetProperty(field)
            .EnumerateArray().Select(message => message.GetString()));
        Assert.Contains($"Для {channel} текст сообщения должен содержать не более {limit} символов.", messages);
    }
}

// Пробный третий канал с собственным лимитом 4: общий ProbeChannel лимита не имеет.
internal sealed class LimitedChannel : IChannel
{
    public string Name => "limited";
    public int? MaxMessageLength => 4;

    public string NormalizeAddress(string? address)
    {
        var value = address?.Trim() ?? "";
        if (value.Length == 0)
            throw new ContactValidationException("Укажите адрес пробного канала.");
        return value;
    }
}
