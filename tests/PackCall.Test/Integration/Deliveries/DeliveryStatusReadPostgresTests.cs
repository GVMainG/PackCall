using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #148 (3.1): клиенты читают новые статусы и счётчики попыток до включения порождающего их поведения.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class DeliveryStatusReadPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task ApiReadsUnknownAndCancelledStatusesAndAttemptCounters()
    {
        var id = await CreateStartedCampaignAsync(4);
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deliveries = await db.Deliveries.AsNoTracking().Where(delivery => delivery.CampaignId == id)
            .OrderBy(delivery => delivery.Id).ToArrayAsync();
        // Строки готовит SQL: домен ещё не порождает новые статусы, но схема и клиенты обязаны их читать.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.Unknown}, attempt_count = 3, unknown_count = 3,
                next_attempt_at = clock_timestamp() + interval '2 minutes'
            WHERE id = {deliveries[0].Id}
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.Cancelled} WHERE id = {deliveries[1].Id}
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.Sent}, completed_at = clock_timestamp()
            WHERE id = {deliveries[2].Id}
            """);

        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var stats = details.GetProperty("deliveries");
        Assert.Equal(4, stats.GetProperty("total").GetInt32());
        Assert.Equal(1, stats.GetProperty("waiting").GetInt32());
        Assert.Equal(0, stats.GetProperty("inProgress").GetInt32());
        Assert.Equal(1, stats.GetProperty("sent").GetInt32());
        Assert.Equal(0, stats.GetProperty("failed").GetInt32());
        Assert.Equal(1, stats.GetProperty("unknown").GetInt32());
        Assert.Equal(1, stats.GetProperty("cancelled").GetInt32());

        var unknown = await client.GetFromJsonAsync<JsonElement>($"/api/deliveries/{deliveries[0].Id}");
        Assert.Equal("Unknown", unknown.GetProperty("status").GetString());
        var cancelled = await client.GetFromJsonAsync<JsonElement>($"/api/deliveries/{deliveries[1].Id}");
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());

        var stored = await ReadDelivery(deliveries[0].Id);
        Assert.Equal(DeliveryStatus.Unknown, stored.DeliveryStatus);
        Assert.Equal(3, stored.AttemptCount);
        Assert.Equal(3, stored.UnknownCount);
        Assert.NotNull(stored.NextAttemptAt);
        Assert.Equal(0, stored.TransitionCount);
    }
}
