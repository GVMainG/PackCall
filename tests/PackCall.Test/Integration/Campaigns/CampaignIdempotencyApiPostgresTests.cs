using FakeItEasy;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignIdempotencyApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task SameKeyReplaysSameIdAndChangedRequestGets409()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await SeedContactsAsync(client, 3);
        var body = new { name = "Идемпотентность", messageText = "Текст", selection = "all", channels = new[] { "email" } };

        using var first = await PostWithKeyAsync(client, body, "key-1");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Draft", created.GetProperty("status").GetString());
        var createdId = created.GetProperty("id").GetGuid();

        using var replay = await PostWithKeyAsync(client, body, "key-1");
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(createdId, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());

        using var changed = await PostWithKeyAsync(client,
            new { name = "Идемпотентность", messageText = "Другой текст", selection = "all", channels = new[] { "email" } }, "key-1");
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);

        var page = await client.GetFromJsonAsync<JsonElement>("/api/campaigns");
        Assert.Equal(1, page.GetProperty("totalCount").GetInt32());
    }

    [PostgresFact]
    public async Task CatalogChangesDoNotBreakReplayButNewAmbiguousRequestFails()
    {
        OperatorRoute[] routes = [new(ContactChannel.Telegram, "telegram-bot", true)];
        var catalog = A.Fake<IOperatorCatalog>();
        A.CallTo(() => catalog.Routes).ReturnsLazily(() => routes);
        await using var app = await StartApiAsync(configureServices: services =>
        {
            services.RemoveAll<IOperatorCatalog>();
            services.AddSingleton(catalog);
        });
        using var client = CreateClient(app);
        using var imported = await client.PostAsJsonAsync("/api/contacts/import", new
        {
            contacts = new[] { new { channels = new[] { new { channel = "telegram", address = "42" } } } }
        });
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        var body = new { name = "Каталог", messageText = "Текст", selection = "all", channels = new[] { "telegram" } };
        using var first = await PostWithKeyAsync(client, body, "catalog-key");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var id = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        routes = [routes[0], new OperatorRoute(ContactChannel.Telegram, "telegram-bot-live", true)];
        using var replay = await PostWithKeyAsync(client, body, "catalog-key");
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(id, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        using var changed = await PostWithKeyAsync(client,
            new { name = "Каталог", messageText = "Другой текст", selection = "all", channels = new[] { "telegram" } }, "catalog-key");
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        using var ambiguous = await PostWithKeyAsync(client, body, "new-catalog-key");
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);

        routes = [routes[0] with { Enabled = false }, routes[1]];
        using var afterDisable = await PostWithKeyAsync(client, body, "catalog-key");
        Assert.Equal(HttpStatusCode.Created, afterDisable.StatusCode);
        Assert.Equal(id, (await afterDisable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

    [PostgresFact]
    public async Task ConcurrentRequestsWithSameKeyReturnOneId()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await SeedContactsAsync(client, 2000);
        var body = new { name = "Конкуренция", messageText = "Текст", selection = "all", channels = new[] { "email" } };

        var responses = await Task.WhenAll(
            PostWithKeyAsync(client, body, "race-key"),
            PostWithKeyAsync(client, body, "race-key"));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            var ids = await Task.WhenAll(responses.Select(async response =>
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid()));
            Assert.Equal(ids[0], ids[1]);

            await using var scope = _provider!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var campaign = await db.Campaigns.AsNoTracking().SingleAsync();
            Assert.Equal(ids[0], campaign.Id);
            Assert.Equal(CampaignStatus.Draft, campaign.Status);
            Assert.Equal(2000, await db.Deliveries.CountAsync(delivery => delivery.CampaignId == ids[0]));
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    [PostgresFact]
    public async Task WithoutKeyPreviousContractCreatesTwoCampaigns()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var body = new { name = "Без ключа", messageText = "Текст", selection = "all", channels = new[] { "email" } };
        using var first = await client.PostAsJsonAsync("/api/campaigns", body);
        using var second = await client.PostAsJsonAsync("/api/campaigns", body);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var secondId = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.NotEqual(firstId, secondId);
    }

    [PostgresFact]
    public async Task DeleteFreesKeyAndInvalidKeysAreRejected()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var body = new { name = "Освобождение", messageText = "Текст", selection = "all", channels = new[] { "email" } };
        using var first = await PostWithKeyAsync(client, body, "free-key");
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var deleted = await client.DeleteAsync($"/api/campaigns/{firstId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var recreated = await PostWithKeyAsync(client, body, "free-key");
        Assert.Equal(HttpStatusCode.Created, recreated.StatusCode);
        Assert.NotEqual(firstId, (await recreated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());

        // Пробельное значение заголовка эквивалентно отсутствию ключа.
        using var blank = await PostWithKeyAsync(client, body, "   ");
        Assert.Equal(HttpStatusCode.Created, blank.StatusCode);
        using var oversized = await PostWithKeyAsync(client, body, new string('k', 256));
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
    }

    // #178 (3.1.4): коллизия представления полей и совместимость с ключами, сохранёнными до beta.3.1.
    [PostgresFact]
    public async Task NewlineShiftGets409AndLegacyFingerprintStillReplays()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await SeedContactsAsync(client, 2);
        var body = new { name = "A", messageText = "B\nC", selection = "all", channels = new[] { "email" } };
        using var first = await PostWithKeyAsync(client, body, "shift-key");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var createdId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var shifted = await PostWithKeyAsync(client,
            new { name = "A\nB", messageText = "C", selection = "all", channels = new[] { "email" } }, "shift-key");
        Assert.Equal(HttpStatusCode.Conflict, shifted.StatusCode);
        using var replay = await PostWithKeyAsync(client, body, "shift-key");
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(createdId, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());

        // Ключ, сохранённый прежней формулой отпечатка: повтор исходного запроса воспроизводит кампанию.
        var legacyBody = new { name = "Наследие", messageText = "Текст", selection = "all", channels = new[] { "email" } };
        using var legacyFirst = await PostWithKeyAsync(client, legacyBody, "legacy-key");
        Assert.Equal(HttpStatusCode.Created, legacyFirst.StatusCode);
        var legacyId = (await legacyFirst.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var legacyFingerprint = LegacyFingerprint("Наследие", "Текст");
        await using (var scope = _provider!.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaigns SET idempotency_fingerprint = {legacyFingerprint} WHERE id = {legacyId}");
        using var legacyReplay = await PostWithKeyAsync(client, legacyBody, "legacy-key");
        Assert.Equal(HttpStatusCode.Created, legacyReplay.StatusCode);
        Assert.Equal(legacyId, (await legacyReplay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        using var legacyChanged = await PostWithKeyAsync(client,
            new { name = "Наследие", messageText = "Другой текст", selection = "all", channels = new[] { "email" } }, "legacy-key");
        Assert.Equal(HttpStatusCode.Conflict, legacyChanged.StatusCode);
    }

    // Формула отпечатка до beta.3.1: склейка полей переводом строки, выборка всех контактов и канал email.
    private static string LegacyFingerprint(string name, string messageText)
    {
        var canonical = string.Join('\n', name, messageText, "all", "email", "");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)));
    }

    private static async Task SeedContactsAsync(HttpClient client, int count)
    {
        var records = Enumerable.Range(1, count).Select(number =>
            new { channels = new[] { new { channel = "email", address = $"idempotency{number}@example.com" } } }).ToArray();
        using var import = await client.PostAsJsonAsync("/api/contacts/import", new { contacts = records });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal(count, (await import.Content.ReadFromJsonAsync<ImportContactsResponse>())!.ImportedCount);
    }

    private static async Task<HttpResponseMessage> PostWithKeyAsync(HttpClient client, object body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/campaigns") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }
}
