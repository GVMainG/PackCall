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

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignExpiryPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task CampaignExpiry_StopsNewAttemptsButAllowsAlreadyRegisteredSend()
    {
        var id = await CreateStartedCampaignAsync(3);
        await using var worker = _provider!.CreateAsyncScope();
        await using var control = _provider!.CreateAsyncScope();
        var workerService = worker.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var controlService = control.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var campaigns = control.ServiceProvider.GetRequiredService<ICampaignService>();
        var db = control.ServiceProvider.GetRequiredService<AppDbContext>();
        var started = (await campaigns.GetCampaignAsync(id, default))!;
        Assert.Equal(TimeSpan.FromHours(2), started.ExpiresAt - started.StartedAt);

        var captured = await workerService.CaptureBatchAsync(2, "expiry-worker", TimeSpan.FromMinutes(2), default);
        Assert.Equal(2, captured.Count);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.AsyncHandler = (_, _) =>
        {
            entered.TrySetResult();
            return response.Task;
        };
        var inFlight = workerService.ProcessAsync(captured[0], default);
        await entered.Task.WaitAsync(Timeout);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaigns SET expires_at = statement_timestamp() WHERE id = {id}");
            Assert.Empty(await controlService.CaptureBatchAsync(3, "new-worker", TimeSpan.FromMinutes(2), default));

            var repository = control.ServiceProvider.GetRequiredService<IDeliveryRepository>();
            Assert.Null(await repository.RegisterAttemptAsync(captured[1].Id, "expiry-worker",
                captured[1].LockExpiresAt!.Value, default));
            await controlService.ReleaseExpiredLocksAsync(default);
            Assert.Equal(CampaignStatus.Paused, (await campaigns.GetCampaignAsync(id, default))!.Status);
        }
        finally
        {
            response.TrySetResult(SendResult.Success());
            await inFlight.WaitAsync(Timeout);
        }

        Assert.Single(_sender.Requests);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(captured[0].Id)).DeliveryStatus);
        Assert.Equal(0, (await ReadDelivery(captured[1].Id)).AttemptCount);

        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var rejected = await client.PostAsync($"/api/campaigns/{id}/resume", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using var confirmed = await client.PostAsync($"/api/campaigns/{id}/resume?confirmCurrent=true", null);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var resumed = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("InProgress", resumed.GetProperty("status").GetString());
        Assert.Equal(started.StartedAt, resumed.GetProperty("startedAt").GetDateTimeOffset().UtcDateTime);
        Assert.True(resumed.GetProperty("expiresAt").GetDateTimeOffset().UtcDateTime > started.ExpiresAt);
    }

    [PostgresFact]
    public async Task CampaignExpiry_PausedCampaignWithLastResultCompletesOnRecovery()
    {
        var id = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var processing = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        await campaigns.PauseCampaignAsync(id, default);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE campaigns SET expires_at = statement_timestamp() WHERE id = {id};
            UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.Sent} WHERE campaign_id = {id};
            """);

        await processing.ReleaseExpiredLocksAsync(default);
        var completed = (await campaigns.GetCampaignAsync(id, default))!;
        Assert.Equal(CampaignStatus.Completed, completed.Status);
        Assert.NotNull(completed.CompletedAt);
        await processing.ReleaseExpiredLocksAsync(default);
        Assert.Equal(completed.CompletedAt, (await campaigns.GetCampaignAsync(id, default))!.CompletedAt);
    }

    [PostgresFact]
    public async Task CampaignExpiry_SavesConfiguredAgeAndRetainsItOnPauseAndResume()
    {
        var id = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = DateTimeOffset.UtcNow;
        var time = new FixedTimeProvider(now);
        var campaigns = new CampaignService(services.GetRequiredService<ICampaignRepository>(),
            services.GetRequiredService<IDeliveryRepository>(), services.GetRequiredService<IContactRepository>(),
            services.GetRequiredService<IOperatorCatalog>(), new() { MaxSendingAge = TimeSpan.FromMinutes(15) }, time);
        var draft = await campaigns.CreateCampaignAsync("Новая", "Проверка срока", null, [ContactChannel.Email], default);
        Assert.NotEqual(id, draft.Id);
        Assert.Null(draft.ExpiresAt);
        var started = await campaigns.StartCampaignAsync(draft.Id, default);
        Assert.Equal(now.UtcDateTime.AddMinutes(15), started.ExpiresAt);

        var paused = await campaigns.PauseCampaignAsync(draft.Id, default);
        var resumed = await campaigns.ResumeCampaignAsync(draft.Id, default);
        Assert.Equal(paused.ExpiresAt, resumed.ExpiresAt);
        Assert.Equal(paused.StartedAt, resumed.StartedAt);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
