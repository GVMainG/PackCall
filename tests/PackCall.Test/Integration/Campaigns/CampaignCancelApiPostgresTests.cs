using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignCancelApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task CancelFormingDeletesCampaignAndDeliveries()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var service = GetCampaignService(scope);
        await service.CreateRecipientAsync("cancel-forming@example.com", CancellationToken.None);
        var id = await service.CreateCampaignSnapshotAsync("Отмена", "Текст", null, [ContactChannel.Email], CancellationToken.None);

        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var cancelled = await client.PostAsync($"/api/campaigns/{id}/cancel", null);
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        using var missing = await client.GetAsync($"/api/campaigns/{id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var again = await client.PostAsync($"/api/campaigns/{id}/cancel", null);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        await AssertEmptyCampaigns(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    [PostgresFact]
    public async Task CancelDraftConflictsAndKeepsDraft()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var created = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Черновик", messageText = "Текст", selection = "all", channels = new[] { "email" } });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var conflict = await client.PostAsync($"/api/campaigns/{id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var card = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        Assert.Equal("Draft", card.GetProperty("campaign").GetProperty("status").GetString());
    }

    [PostgresFact]
    public async Task CancelRaceWithCreationKeepsConsistentState()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var records = Enumerable.Range(1, 3000).Select(number =>
            new { channels = new[] { new { channel = "email", address = $"cancel-race{number}@example.com" } } }).ToArray();
        using var import = await client.PostAsJsonAsync("/api/contacts/import", new { contacts = records });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var createTask = client.PostAsJsonAsync("/api/campaigns",
            new { name = "Гонка отмены", messageText = "Текст", selection = "all", channels = new[] { "email" } });
        Guid id = default;
        using var deadline = new CancellationTokenSource(Timeout);
        while (!deadline.IsCancellationRequested)
        {
            await using var scope = _provider!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(deadline.Token);
            if (campaign is not null)
            {
                id = campaign.Id;
                break;
            }
            await Task.Delay(5, deadline.Token);
        }
        Assert.NotEqual(default, id);
        using var cancel = await client.PostAsync($"/api/campaigns/{id}/cancel", null);
        using var created = await createTask;

        await using var final = _provider!.CreateAsyncScope();
        var database = final.ServiceProvider.GetRequiredService<AppDbContext>();
        if (cancel.StatusCode == HttpStatusCode.NoContent)
        {
            // Отмена выиграла: создание завершается ошибкой, кампания и доставки удалены.
            Assert.Equal(HttpStatusCode.InternalServerError, created.StatusCode);
            Assert.False(await database.Campaigns.AnyAsync());
            Assert.False(await database.Deliveries.AnyAsync());
        }
        else
        {
            // Формирование завершилось первым: черновик сохранён, отмена получает конфликт.
            Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var campaign = await database.Campaigns.AsNoTracking().SingleAsync();
            Assert.Equal(CampaignStatus.Draft, campaign.Status);
            Assert.Equal(3000, await database.Deliveries.CountAsync(delivery => delivery.CampaignId == id));
        }
    }
}
