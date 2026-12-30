using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #149 (3.4): журнал пишется пакетами после сохранения результата, переходы нумеруются,
// ошибка журнала не отменяет результат и видна как пропуск.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class DeliveryJournalPostgresTests : PostgresTestBase
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task CaptureAndRecoveryOfTenDeliveriesWriteNumberedJournalBatches()
    {
        var campaignId = await CreateStartedCampaignAsync(10);
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var journal = new CountingJournal(scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>());
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender, journal);

        var captured = await service.CaptureBatchAsync(10, "worker-A", Lease, CancellationToken.None);
        Assert.Equal(10, captured.Count);
        // Захват пакета — одна пакетная запись журнала с номерами переходов.
        Assert.Equal(1, journal.BatchCount);
        Assert.Equal(0, journal.SingleCount);
        var entries = await CampaignJournal(campaignId);
        Assert.Equal(10, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal(0, entry.GetProperty("previous_status").GetInt32());
            Assert.Equal(1, entry.GetProperty("new_status").GetInt32());
            Assert.Equal(1, entry.GetProperty("transition_no").GetInt32());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("attempt_no").ValueKind);
        });

        await ExpireAll(campaignId);
        Assert.Equal(10, await service.ReleaseExpiredLocksAsync(CancellationToken.None));
        // Восстановление пакета — вторая пакетная запись; номера переходов продолжаются.
        Assert.Equal(2, journal.BatchCount);
        entries = await CampaignJournal(campaignId);
        Assert.Equal(20, entries.Count);
        var released = entries.Where(entry => entry.GetProperty("new_status").GetInt32() == 0).ToArray();
        Assert.Equal(10, released.Length);
        Assert.All(released, entry =>
        {
            Assert.Equal(2, entry.GetProperty("transition_no").GetInt32());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("attempt_no").ValueKind);
        });

        // Полный путь одной доставки: захват, регистрация, Sent — номера переходов последовательны.
        var one = Assert.Single(await service.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));
        await service.ProcessAsync(one, CancellationToken.None);
        var rows = await DeliveryJournal(one.Id);
        Assert.Equal(4, rows.Count);
        Assert.Equal(new[] { 1, 2, 3, 4 }, rows.Select(row => row.GetProperty("transition_no").GetInt32()));
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("attempt_no").ValueKind);
        Assert.Equal(1, rows[3].GetProperty("attempt_no").GetInt32());
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(one.Id)).DeliveryStatus);
        Assert.Empty(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
    }

    [PostgresFact]
    public async Task JournalFailureAfterSent_PreservesResultShowsGapAndNoNewCall()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();
        var journal = new FailingTerminalJournal(scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>());
        var service = new DeliveryProcessingService(repository, campaigns, (_, _) => _sender, journal);

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        // Ошибка журнала после Sent не прерывает обработку и не отменяет результат.
        await service.ProcessAsync(delivery, CancellationToken.None);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(2, stored.TransitionCount);
        Assert.Single(_sender.Requests);
        Assert.Equal(CampaignStatus.Completed, (await campaigns.GetAsync(campaignId, CancellationToken.None))!.Status);

        // Пропуск виден диагностикой: переходов больше, чем номеров в журнале.
        var gap = Assert.Single(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
        Assert.Equal(delivery.Id, gap.DeliveryId);
        Assert.Equal(2, gap.TransitionCount);
        Assert.Equal(1, gap.MaxJournalTransitionNo);
        Assert.Equal(1, gap.MissingTransitions);

        // Повторная сверка не вызывает оператора снова.
        Assert.Equal(0, await service.ReleaseExpiredLocksAsync(CancellationToken.None));
        Assert.Single(_sender.Requests);
    }

    [PostgresFact]
    public async Task RecoveryJournalFailure_PreservesWaitingAndShowsGap()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>());
        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await ExpireAll(campaignId);

        var failing = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            new FailingRecoveryJournal());
        Assert.Equal(1, await failing.ReleaseExpiredLocksAsync(CancellationToken.None));

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, stored.DeliveryStatus);
        Assert.Equal(2, stored.TransitionCount);
        var gap = Assert.Single(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
        Assert.Equal(delivery.Id, gap.DeliveryId);
        Assert.Equal(2, gap.TransitionCount);
        Assert.Equal(1, gap.MaxJournalTransitionNo);
        Assert.Equal(1, gap.MissingTransitions);
    }

    // #178 (3.1.3): первый, промежуточный и последний пропуски видны диагностике, Sent сохраняется.
    [PostgresFact]
    public async Task FirstMiddleAndLastGaps_DetectedWhileSentPreserved()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>());
        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await ExpireAll(campaignId);
        Assert.Equal(1, await service.ReleaseExpiredLocksAsync(CancellationToken.None));
        var recaptured = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(recaptured, CancellationToken.None);
        Assert.Equal(4, (await ReadDelivery(delivery.Id)).TransitionCount);

        await DeleteJournalRow(delivery.Id, 2);
        var gap = Assert.Single(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
        Assert.Equal(1, gap.MissingTransitions);
        Assert.Equal(4, gap.MaxJournalTransitionNo);
        await DeleteJournalRow(delivery.Id, 1);
        gap = Assert.Single(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
        Assert.Equal(2, gap.MissingTransitions);
        await DeleteJournalRow(delivery.Id, 4);
        gap = Assert.Single(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
        Assert.Equal(3, gap.MissingTransitions);
        Assert.Equal(3, gap.MaxJournalTransitionNo);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Single(_sender.Requests);
    }

    [PostgresFact]
    public async Task LegacyRowsWithoutNumber_DoNotCreateGap()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>());
        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None);

        // Строки до введения нумерации не входят в счётчик переходов и не создают пропуск.
        await InsertLegacyRow(delivery.Id, delivery.CampaignId);
        await InsertLegacyRow(delivery.Id, delivery.CampaignId);
        Assert.Empty(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));

        var legacyId = Guid.NewGuid();
        var legacyContactId = Guid.NewGuid();
        await using (var insert = _provider!.CreateAsyncScope())
        {
            var db = insert.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO contacts (id, created_at, updated_at)
                VALUES ({legacyContactId}, clock_timestamp(), clock_timestamp())
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO campaign_contacts (campaign_id, contact_id)
                VALUES ({campaignId}, {legacyContactId})
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deliveries (id, campaign_id, contact_id, channel, address_snapshot,
                    delivery_status, created_at, updated_at)
                VALUES ({legacyId}, {campaignId}, {legacyContactId}, 'email', 'legacy@example.com',
                    {(int)DeliveryStatus.Waiting}, clock_timestamp(), clock_timestamp())
                """);
        }
        await InsertLegacyRow(legacyId, campaignId);
        Assert.Empty(await repository.GetJournalGapsAsync(campaignId, CancellationToken.None));
    }

    private async Task DeleteJournalRow(Guid deliveryId, int transitionNo)
    {
        await using var scope = _provider!.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM delivery_status_journal WHERE delivery_id = {deliveryId} AND transition_no = {transitionNo}");
    }

    private async Task InsertLegacyRow(Guid deliveryId, Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO delivery_status_journal (campaign_id, delivery_id, previous_status, new_status,
                worker_id, occurred_at, operator_result, transition_no, attempt_no)
            VALUES ({campaignId}, {deliveryId}, 0, 1, 'legacy-worker', clock_timestamp(), NULL, NULL, NULL)
            """);
    }

    private async Task<List<JsonElement>> CampaignJournal(Guid campaignId)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT coalesce(json_agg(j ORDER BY id)::text, '[]') FROM delivery_status_journal j WHERE campaign_id = @id", connection);
        command.Parameters.AddWithValue("id", campaignId);
        var json = (string)(await command.ExecuteScalarAsync())!;
        return JsonDocument.Parse(json).RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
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

    private async Task ExpireAll(Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE campaign_id = {campaignId}");
    }

    private sealed class CountingJournal(IDeliveryStatusJournal inner) : IDeliveryStatusJournal
    {
        public int BatchCount { get; private set; }
        public int SingleCount { get; private set; }

        public Task AppendAsync(StatusChangeEntry entry, CancellationToken ct)
        {
            SingleCount++;
            return inner.AppendAsync(entry, ct);
        }

        public Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct)
        {
            BatchCount++;
            return inner.AppendBatchAsync(entries, ct);
        }
    }

    private sealed class FailingTerminalJournal(IDeliveryStatusJournal inner) : IDeliveryStatusJournal
    {
        public Task AppendAsync(StatusChangeEntry entry, CancellationToken ct) =>
            entry.NewStatus is DeliveryStatus.Sent or DeliveryStatus.Failed
                ? throw new IOException("injected_terminal_journal_failure") : inner.AppendAsync(entry, ct);

        public Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct) =>
            inner.AppendBatchAsync(entries, ct);
    }

    private sealed class FailingRecoveryJournal : IDeliveryStatusJournal
    {
        public Task AppendAsync(StatusChangeEntry entry, CancellationToken ct) =>
            throw new IOException("injected_recovery_journal_failure");

        public Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct) =>
            throw new IOException("injected_recovery_journal_failure");
    }
}
