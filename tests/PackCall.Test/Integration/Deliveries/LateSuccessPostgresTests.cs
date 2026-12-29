using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #150 (3.6): смена Worker, пропуск журнала, отрицательный ответ старой попытки и двойное подтверждение.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class LateSuccessPostgresTests : PostgresTestBase
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task LateSuccessAfterWorkerChange_SentWinsAndStaleRejectionDoesNotDowngrade()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _sender.AsyncHandler = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                enteredA.TrySetResult();
                return releaseA.Task;
            }
            enteredB.TrySetResult();
            return releaseB.Task;
        };

        // Worker A регистрирует попытку 1 и теряет закрепление во время вызова.
        var first = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        var processingA = processor.ProcessAsync(first, CancellationToken.None);
        await enteredA.Task.WaitAsync(Timeout);
        await ExpireLease(first.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        await AdvanceRetry(first.Id);

        // Worker B регистрирует попытку 2, пока ответ A ещё в пути.
        var second = Assert.Single(await processor.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));
        Assert.Equal(first.Id, second.Id);
        var processingB = processor.ProcessAsync(second, CancellationToken.None);
        await enteredB.Task.WaitAsync(Timeout);

        releaseA.SetResult(SendResult.Success());
        await processingA.WaitAsync(Timeout);
        var afterLate = await ReadDelivery(first.Id);
        Assert.Equal(DeliveryStatus.Sent, afterLate.DeliveryStatus);
        Assert.Equal(2, afterLate.AttemptCount);
        Assert.Equal(1, afterLate.OutcomeCount);
        Assert.Equal(1, afterLate.UnknownCount);

        // Устаревший отказ второй попытки не понижает Sent и не удваивает счётчики.
        releaseB.SetResult(SendResult.Failure("LateRejected"));
        await processingB.WaitAsync(Timeout);
        var final = await ReadDelivery(first.Id);
        Assert.Equal(DeliveryStatus.Sent, final.DeliveryStatus);
        Assert.Equal(2, final.AttemptCount);
        Assert.Equal(1, final.OutcomeCount);
        Assert.Equal(1, final.UnknownCount);
        Assert.Equal(2, _sender.Requests.Count);

        var rows = await DeliveryJournal(first.Id);
        var terminal = Assert.Single(rows, row => row.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        Assert.Equal(1, terminal.GetProperty("attempt_no").GetInt32());
        // Поздний успех пришёл, пока вторая попытка была в работе.
        Assert.Equal((int)DeliveryStatus.InProgress, terminal.GetProperty("previous_status").GetInt32());
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IDeliveryRepository>()
            .GetJournalGapsAsync(campaignId, CancellationToken.None));
    }

    [PostgresFact]
    public async Task LateSuccessWithJournalGap_PreservesSentAndShowsGap()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var journal = new FailingTerminalJournal(scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>());
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender, journal);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.AsyncHandler = (_, _) => { entered.TrySetResult(); return release.Task; };

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        var processing = service.ProcessAsync(delivery, CancellationToken.None);
        await entered.Task.WaitAsync(Timeout);
        await ExpireLease(delivery.Id);
        Assert.Equal(1, await service.ReleaseExpiredLocksAsync(CancellationToken.None));

        release.SetResult(SendResult.Success());
        await processing.WaitAsync(Timeout);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Single(_sender.Requests);
        // Пропуск журнала не отменяет поздний успех и виден диагностике.
        var gap = Assert.Single(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
        Assert.Equal(delivery.Id, gap.DeliveryId);
        Assert.True(gap.TransitionCount > gap.MaxJournalTransitionNo);
    }

    [PostgresFact]
    public async Task DoubleLateConfirmation_DoesNotDoubleCounters()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        Assert.Equal(1, await repository.RegisterAttemptAsync(
            delivery.Id, "worker-A", delivery.LockExpiresAt!.Value, CancellationToken.None));

        var first = await repository.TryApplyLateSuccessAsync(delivery.Id, 1, CancellationToken.None);
        var second = await repository.TryApplyLateSuccessAsync(delivery.Id, 1, CancellationToken.None);

        Assert.NotNull(first);
        Assert.Null(second);
        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Equal(first.TransitionCount, stored.TransitionCount);
        Assert.Equal(first.CompletedAt, stored.CompletedAt);
    }

    private async Task<List<JsonElement>> DeliveryJournal(Guid deliveryId)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT coalesce(json_agg(j ORDER BY id)::text, '[]') FROM delivery_status_journal j WHERE delivery_id = @id", connection);
        command.Parameters.AddWithValue("id", deliveryId);
        var json = (string)(await command.ExecuteScalarAsync())!;
        return JsonDocument.Parse(json).RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
    }

    private async Task ExpireLease(Guid deliveryId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
    }

    private async Task AdvanceRetry(Guid deliveryId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
    }

    private sealed class FailingTerminalJournal(IDeliveryStatusJournal inner) : IDeliveryStatusJournal
    {
        public Task AppendAsync(StatusChangeEntry entry, CancellationToken ct) =>
            entry.NewStatus is DeliveryStatus.Sent or DeliveryStatus.Failed
                ? throw new IOException("injected_terminal_journal_failure") : inner.AppendAsync(entry, ct);

        public Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct) =>
            inner.AppendBatchAsync(entries, ct);
    }
}
