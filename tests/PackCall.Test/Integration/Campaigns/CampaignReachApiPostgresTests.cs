using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignReachApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task CampaignReach_ReportsIdleOnlyWhenRouteHasReadyWorkAndNoProgressForFiveMinutes()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await CreateAsync(client, ("email", "idle@example.test"), ("telegram", "253"));
        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Простой", messageText = "Текст", selection = "all", channels = new[] { "email", "telegram" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE campaigns SET status = {(int)CampaignStatus.InProgress}, updated_at = now() - interval '7 minutes',
                started_at = now() - interval '7 minutes', expires_at = now() + interval '1 hour' WHERE id = {id};
            UPDATE deliveries SET created_at = now() - interval '7 minutes',
                last_progress_at = now() - interval '6 minutes',
                operator = CASE WHEN channel = 'telegram' THEN 'telegram-bot' ELSE 'EmailMockAgnostic' END
                WHERE campaign_id = {id};
            INSERT INTO operator_route_quotas (channel, operator, quota_id) VALUES ('telegram', 'telegram-bot', 12);
            INSERT INTO telegram_bot_quotas (bot_id, next_request_at) VALUES (12, now() + interval '1 minute');
            """);

        async Task<string[]> ReadNoticesAsync()
        {
            var card = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
            Assert.Equal("InProgress", card.GetProperty("campaign").GetProperty("status").GetString());
            return card.GetProperty("summary").GetProperty("routeNotices").EnumerateArray()
                .Select(notice => notice.GetProperty("channel").GetString() + ":" + notice.GetProperty("reason").GetString())
                .ToArray();
        }

        Assert.Equal(["email:Idle", "telegram:Quota"], await ReadNoticesAsync());
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE deliveries SET last_progress_at = now() - interval '4 minutes' WHERE campaign_id = {id} AND channel = 'email';
            UPDATE deliveries SET next_attempt_at = now() + interval '1 minute' WHERE campaign_id = {id} AND channel = 'telegram';
            UPDATE telegram_bot_quotas SET next_request_at = now() WHERE bot_id = 12;
            """);
        Assert.Equal(["telegram:Retry"], await ReadNoticesAsync());
    }

    [PostgresFact]
    public async Task CampaignReach_SingleDeferredWaitingReportsActiveQuotaThenRetry()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await CreateAsync(client, ("telegram", "253"));
        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Ожидание", messageText = "Текст", selection = "all", channels = new[] { "telegram" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var expiresAt = (await DatabaseNow()).AddMinutes(5);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE campaigns SET status = {(int)CampaignStatus.InProgress}, expires_at = now() + interval '1 hour' WHERE id = {id};
            UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.InProgress}, operator = 'telegram-bot',
                worker_id = 'worker-A', lock_expires_at = {expiresAt}, attempt_count = 1, outcome_count = 0 WHERE campaign_id = {id};
            INSERT INTO operator_route_quotas (channel, operator, quota_id) VALUES ('telegram', 'telegram-bot', 12);
            """);
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(row => row.CampaignId == id);
        await scope.ServiceProvider.GetRequiredService<ISendQuotaStore>().PauseAsync(12, TimeSpan.FromHours(1), default);
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<IDeliveryRepository>().RescheduleCapturedAsync(
            delivery.Id, "worker-A", expiresAt, TimeSpan.FromHours(1), attempted: true, default));

        async Task<string> ReasonAsync()
        {
            var card = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
            var notice = Assert.Single(card.GetProperty("summary").GetProperty("routeNotices").EnumerateArray());
            return notice.GetProperty("reason").GetString()!;
        }

        Assert.Equal("Quota", await ReasonAsync());
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE telegram_bot_quotas SET next_request_at = now(), limited_until = NULL,
                circuit_open_until = now() + interval '1 hour' WHERE bot_id = 12
            """);
        Assert.Equal("Quota", await ReasonAsync());
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE telegram_bot_quotas SET circuit_open_until = now(), probe_expires_at = now() + interval '1 hour' WHERE bot_id = 12
            """);
        Assert.Equal("Quota", await ReasonAsync());
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE telegram_bot_quotas SET next_request_at = now(), limited_until = NULL,
                circuit_open_until = NULL, probe_expires_at = NULL WHERE bot_id = 12
            """);
        Assert.Equal("Retry", await ReasonAsync());
    }

    [PostgresFact]
    public async Task CampaignReach_SeparatesTerminalDeliveryProgressFromUniqueConfirmedContacts()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var first = await CreateAsync(client, ("email", "summary-first@example.com"), ("telegram", "251"));
        var second = await CreateAsync(client, ("email", "summary-second@example.com"), ("telegram", "252"));
        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Сводка", messageText = "Текст", selection = "contactIds",
            contactIds = new[] { first, second }, channels = new[] { "email", "telegram" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE deliveries SET delivery_status = CASE
                WHEN contact_id = {first} THEN {(int)DeliveryStatus.Sent}
                WHEN channel = 'email' THEN {(int)DeliveryStatus.Unknown}
                ELSE {(int)DeliveryStatus.Waiting} END
            WHERE campaign_id = {id}
            """);

        var card = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        Assert.Equal(2, card.GetProperty("formation").GetProperty("plannedReachCount").GetInt64());
        var summary = card.GetProperty("summary");
        Assert.Equal(75, summary.GetProperty("deliveryProgressPercent").GetDecimal());
        Assert.Equal(1, summary.GetProperty("confirmedReachCount").GetInt64());
        Assert.Equal(50, summary.GetProperty("reachPercent").GetDecimal());
    }

    [PostgresFact]
    public async Task CampaignReach_ReportsZeroPercentForEmptySelection()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Пустая", messageText = "Текст", selection = "all", channels = new[] { "email" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var summary = (await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}")).GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("deliveryProgressPercent").GetDecimal());
        Assert.Equal(0, summary.GetProperty("confirmedReachCount").GetInt64());
        Assert.Equal(0, summary.GetProperty("reachPercent").GetDecimal());
    }

    [PostgresFact]
    public async Task PlannedReachCountsContactOnceWithAnyAvailableChannel()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var both = await CreateAsync(client, ("email", "reach-both@example.com"), ("telegram", "41"));
        var emailOnly = await CreateAsync(client, ("email", "reach-email@example.com"));
        var telegramOnly = await CreateAsync(client, ("telegram", "42"));

        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Охват", messageText = "Текст", selection = "contactIds",
            contactIds = new[] { both, emailOnly, telegramOnly }, channels = new[] { "email" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var card = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var formation = card.GetProperty("formation");
        Assert.Equal(3, formation.GetProperty("selectedContactCount").GetInt64());
        Assert.Equal(2, formation.GetProperty("createdDeliveryCount").GetInt32());
        Assert.Equal(2, formation.GetProperty("plannedReachCount").GetInt64());
        Assert.Equal(1, formation.GetProperty("skippedDeliveryCount").GetInt64());
    }

    [PostgresFact]
    public async Task PlannedReachOfAllSelectionCountsContactsWithDeliveries()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await CreateAsync(client, ("email", "reach-all@example.com"));
        await CreateAsync(client, ("telegram", "43"));

        using var created = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Охват all", messageText = "Текст", selection = "all", channels = new[] { "email" } });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var formation = (await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}")).GetProperty("formation");
        Assert.Equal(2, formation.GetProperty("selectedContactCount").GetInt64());
        Assert.Equal(1, formation.GetProperty("plannedReachCount").GetInt64());
    }

    [PostgresFact]
    public async Task EnvironmentEndpointReturnsConfiguredValue()
    {
        var previous = Environment.GetEnvironmentVariable("PACKCALL_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("PACKCALL_ENVIRONMENT", "test");
            await using var app = await StartApiAsync();
            using var client = CreateClient(app);
            var body = await client.GetFromJsonAsync<JsonElement>("/api/environment");
            Assert.Equal("test", body.GetProperty("environment").GetString());

            Environment.SetEnvironmentVariable("PACKCALL_ENVIRONMENT", null);
            await using var unset = await StartApiAsync();
            using var unsetClient = CreateClient(unset);
            var unknown = await unsetClient.GetFromJsonAsync<JsonElement>("/api/environment");
            Assert.Equal("unknown", unknown.GetProperty("environment").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PACKCALL_ENVIRONMENT", previous);
        }
    }

    private static async Task<Guid> CreateAsync(HttpClient client, params (string Channel, string Address)[] channels)
    {
        using var response = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = channels.Select(pair => new { channel = pair.Channel, address = pair.Address }).ToArray()
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ContactResponse>())!.Id;
    }
}
