using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Operators.Email;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignRetryPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task CampaignRetry_ConcurrentCreationKeepsOneDeliveryAndTheOriginalSnapshot()
    {
        await using var app = await StartApiAsync(TestSenderMode.Http);
        using var client = CreateClient(app);
        var (parent, contact) = await SeedAsync(client, DeliveryStatus.Failed, DeliveryStatus.Sent);
        using var changedContact = await client.PatchAsJsonAsync($"/api/contacts/{contact}", new
        {
            channels = new[] { new { channel = "email", address = "changed@example.test" } }
        });
        Assert.Equal(HttpStatusCode.OK, changedContact.StatusCode);

        var requests = Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync($"/api/campaigns/{parent}/retry", new
        {
            operators = new[] { new { channel = "email", name = "EmailMockAgnosticHttp" } }
        }));
        var responses = await Task.WhenAll(requests);
        var children = new List<Guid>();
        foreach (var response in responses)
        {
            using (response)
            {
                Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(parent, body.GetProperty("parentCampaignId").GetGuid());
                Assert.Equal(parent, body.GetProperty("rootCampaignId").GetGuid());
                Assert.Equal("Исходный текст", body.GetProperty("messageText").GetString());
                Assert.Equal("Draft", body.GetProperty("status").GetString());
                children.Add(body.GetProperty("id").GetGuid());
            }
        }

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var original = await db.Deliveries.SingleAsync(delivery => delivery.CampaignId == parent && delivery.Channel == "email");
        var retry = await db.Deliveries.SingleAsync(delivery => children.Contains(delivery.CampaignId));
        Assert.Equal(original.Id, retry.ParentDeliveryId);
        Assert.Equal(original.Id, retry.RootDeliveryId);
        Assert.Equal("original@example.test", retry.AddressSnapshot);
        Assert.Equal("email", retry.Channel);
        Assert.Equal("EmailMockAgnosticHttp", retry.Operator);
        Assert.Equal(0, retry.AttemptCount);
        using var edit = await client.PatchAsJsonAsync($"/api/campaigns/{retry.CampaignId}", new { messageText = "Другая рассылка" });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        using var deletion = await client.DeleteAsync($"/api/campaigns/{parent}");
        Assert.Equal(HttpStatusCode.Conflict, deletion.StatusCode);
    }

    [PostgresFact]
    public async Task CampaignRetry_UnknownRequiresExplicitSelectionAndEachChannelIsIndependent()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var (parent, _) = await SeedAsync(client, DeliveryStatus.Sent, DeliveryStatus.Unknown);
        using var failedOnly = await client.PostAsync($"/api/campaigns/{parent}/retry", null);
        Assert.Equal(HttpStatusCode.Created, failedOnly.StatusCode);
        var empty = (await failedOnly.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var unknownOnly = await client.PostAsJsonAsync($"/api/campaigns/{parent}/retry", new { categories = new[] { "Unknown" } });
        Assert.Equal(HttpStatusCode.Created, unknownOnly.StatusCode);
        var selected = (await unknownOnly.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Deliveries.AnyAsync(delivery => delivery.CampaignId == empty));
        var delivery = await db.Deliveries.SingleAsync(candidate => candidate.CampaignId == selected);
        Assert.Equal("telegram", delivery.Channel);
        Assert.Equal("56", delivery.AddressSnapshot);
        Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
        Assert.Null((await db.Campaigns.SingleAsync(campaign => campaign.Id == selected)).StartedAt);
    }

    [PostgresFact]
    public async Task RetryChainConfirmation_SurvivesDeletionOfTheSuccessfulRetry()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var (parent, _) = await SeedAsync(client, DeliveryStatus.Failed, DeliveryStatus.Sent);
        var child = await CreateAndStartRetryAsync(client, parent, "Failed");
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var retry = Assert.Single(await processing.CaptureBatchAsync(1, "retry", TimeSpan.FromMinutes(2), default));
        await processing.ProcessAsync(retry, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(retry.Id)).DeliveryStatus);
        Assert.Equal(retry.Id, (await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == retry.RootDeliveryId)).AcceptedByDeliveryId);
        using var deleted = await client.DeleteAsync($"/api/campaigns/{child}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var created = await client.PostAsync($"/api/campaigns/{parent}/retry", null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var replacement = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.False(await db.Deliveries.AnyAsync(d => d.CampaignId == replacement));
        Assert.Single(_sender.Requests);
    }

    [PostgresTheory]
    [InlineData(0, DeliveryStatus.Cancelled)]
    [InlineData(1, DeliveryStatus.Unknown)]
    public async Task RetryChainConfirmation_AllowsRegisteredRequestToFinishAndKeepsItsUncertainty(
        int previousUnknown, DeliveryStatus expected)
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var (parent, _) = await SeedAsync(client, DeliveryStatus.Unknown, DeliveryStatus.Sent);
        var child = await CreateAndStartRetryAsync(client, parent, "Unknown");
        await using var scope = _provider!.CreateAsyncScope();
        await using var control = _provider!.CreateAsyncScope();
        var db = control.ServiceProvider.GetRequiredService<AppDbContext>();
        var repository = control.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE deliveries SET attempt_count = {previousUnknown}, outcome_count = {previousUnknown},
                unknown_count = {previousUnknown} WHERE campaign_id = {child};
            UPDATE deliveries SET attempt_count = 1, outcome_count = 1, unknown_count = 1
                WHERE campaign_id = {parent} AND channel = 'email';
            """);
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var retry = Assert.Single(await processing.CaptureBatchAsync(1, "retry", TimeSpan.FromMinutes(2), default));
        var firstRoot = retry.RootDeliveryId!.Value;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.AsyncHandler = (_, _) =>
        {
            entered.TrySetResult();
            return reply.Task;
        };
        var inFlight = processing.ProcessAsync(retry, default);
        await entered.Task.WaitAsync(Timeout);
        try
        {
            Assert.NotNull(await repository.TryApplyLateSuccessAsync(firstRoot, 1, default));
            Assert.Null(await repository.TryApplyLateSuccessAsync(firstRoot, 1, default));
            Assert.Empty(await repository.CancelSupersededRetriesAsync(firstRoot, default));
            Assert.Null(await repository.RegisterAttemptAsync(retry.Id, "retry", retry.LockExpiresAt!.Value, default));
            Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(retry.Id)).DeliveryStatus);
        }
        finally
        {
            reply.TrySetResult(SendResult.RateLimited(TimeSpan.FromMinutes(1)));
            await inFlight.WaitAsync(Timeout);
        }
        var terminal = await ReadDelivery(retry.Id);
        Assert.Equal(expected, terminal.DeliveryStatus);
        Assert.Equal(previousUnknown, terminal.UnknownCount);
        Assert.Equal(firstRoot, terminal.CancelledByDeliveryId);
        Assert.Equal(previousUnknown + 1, terminal.AttemptCount);
        Assert.Single(_sender.Requests);
    }

    [PostgresTheory]
    [InlineData(CampaignStatus.Draft, false)]
    [InlineData(CampaignStatus.Paused, false)]
    [InlineData(CampaignStatus.Draft, true)]
    public async Task RetryChainConfirmation_CompletionKeepsExistingStartAndPreservesEmptyDrafts(CampaignStatus mode, bool partial)
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var (parent, _) = await SeedAsync(client, DeliveryStatus.Unknown, partial ? DeliveryStatus.Unknown : DeliveryStatus.Sent);
        using var retry = await client.PostAsJsonAsync($"/api/campaigns/{parent}/retry", new { categories = new[] { "Unknown" } });
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var child = (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var failedOnly = await client.PostAsync($"/api/campaigns/{parent}/retry", null);
        Assert.Equal(HttpStatusCode.Created, failedOnly.StatusCode);
        var empty = (await failedOnly.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        if (mode == CampaignStatus.Paused)
        {
            using var started = await client.PostAsync($"/api/campaigns/{child}/start", null);
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
            using var paused = await client.PostAsync($"/api/campaigns/{child}/pause", null);
            Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        }

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var previous = await db.Campaigns.AsNoTracking().SingleAsync(campaign => campaign.Id == child);
        var root = await db.Deliveries.AsNoTracking().SingleAsync(delivery => delivery.CampaignId == parent && delivery.Channel == "email");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE deliveries SET attempt_count = 1, outcome_count = 1 WHERE id = {root.Id}");
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        Assert.NotNull(await repository.TryApplyLateSuccessAsync(root.Id, 1, default));
        if (mode == CampaignStatus.Draft && !partial)
        {
            using var blockedStart = await client.PostAsync($"/api/campaigns/{child}/start", null);
            Assert.Equal(HttpStatusCode.Conflict, blockedStart.StatusCode);
        }
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        await processing.ReleaseExpiredLocksAsync(default);
        var actual = await db.Campaigns.AsNoTracking().SingleAsync(campaign => campaign.Id == child);
        Assert.Equal(partial ? CampaignStatus.Draft : CampaignStatus.Completed, actual.Status);
        Assert.Equal(previous.StartedAt, actual.StartedAt);
        Assert.Equal(previous.ExpiresAt, actual.ExpiresAt);
        Assert.Equal(!partial, actual.CompletedAt.HasValue);
        var details = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{child}");
        var basis = Assert.Single(details.GetProperty("summary").GetProperty("retryCancellationBases").EnumerateArray());
        Assert.Equal(root.Id, basis.GetProperty("deliveryId").GetGuid());
        Assert.Equal(parent, basis.GetProperty("campaignId").GetGuid());
        var deliveries = details.GetProperty("deliveries");
        Assert.Equal(1, deliveries.GetProperty("cancelled").GetInt32());
        Assert.Equal(partial ? 1 : 0, deliveries.GetProperty("waiting").GetInt32());
        Assert.Equal(CampaignStatus.Draft, (await db.Campaigns.AsNoTracking().SingleAsync(campaign => campaign.Id == empty)).Status);

        await processing.ReleaseExpiredLocksAsync(default);
        Assert.Equal(actual.CompletedAt, (await db.Campaigns.AsNoTracking().SingleAsync(campaign => campaign.Id == child)).CompletedAt);
    }

    private static async Task<Guid> CreateAndStartRetryAsync(HttpClient client, Guid parent, string category)
    {
        using var created = await client.PostAsJsonAsync($"/api/campaigns/{parent}/retry", new { categories = new[] { category } });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var started = await client.PostAsync($"/api/campaigns/{id}/start", null);
        Assert.True(started.StatusCode == HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        return id;
    }

    private async Task<(Guid CampaignId, Guid ContactId)> SeedAsync(HttpClient client, DeliveryStatus email, DeliveryStatus telegram)
    {
        using var contact = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[] { new { channel = "email", address = "original@example.test" },
                new { channel = "telegram", address = "56" } }
        });
        Assert.Equal(HttpStatusCode.Created, contact.StatusCode);
        var contactId = (await contact.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var campaign = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Исходная", messageText = "Исходный текст", selection = "all", channels = new[] { "email", "telegram" }
        });
        Assert.Equal(HttpStatusCode.Created, campaign.StatusCode);
        var id = (await campaign.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE campaigns SET status = {(int)CampaignStatus.Completed}, started_at = now() - interval '1 minute',
                completed_at = now(), expires_at = now() + interval '1 hour' WHERE id = {id};
            UPDATE deliveries SET delivery_status = CASE WHEN channel = 'email' THEN {(int)email} ELSE {(int)telegram} END,
                completed_at = now(), operator = CASE WHEN channel = 'email' THEN 'EmailMockAgnostic' ELSE 'telegram-bot' END
                WHERE campaign_id = {id};
            UPDATE campaign_channels SET operator = CASE WHEN channel = 'email' THEN 'EmailMockAgnostic' ELSE 'telegram-bot' END
                WHERE campaign_id = {id};
            """);
        return (id, contactId);
    }
}
