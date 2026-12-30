using System.Text.Json;
using FakeItEasy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using Npgsql;

namespace PackCall.Core.Test;

[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Measurements")]
public class PerformancePostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task MeasurementRecoveryCommitSurvivesJournalFailure()
    {
        using var measurements = new MeasurementCollector(new() { Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused" });
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var normal = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await normal.CaptureBatchAsync(1, "old-worker", TimeSpan.FromSeconds(90), default));
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var expire = new NpgsqlCommand("UPDATE deliveries SET lock_expires_at=clock_timestamp()-interval '1 second' WHERE id=@id", connection);
        expire.Parameters.AddWithValue("id", delivery.Id);
        await expire.ExecuteNonQueryAsync();
        var service = new DeliveryProcessingService(scope.ServiceProvider.GetRequiredService<IDeliveryRepository>(),
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender, new FailingRecoveryJournal());
        // Журнал независим: ошибка записи не отменяет сохранённое восстановление.
        Assert.Equal(1, await service.ReleaseExpiredLocksAsync(default));
        Assert.Equal(DeliveryStatus.Waiting, (await ReadDelivery(delivery.Id)).DeliveryStatus);
        var window = measurements.Close()!;
        Assert.Equal(1, window.Counters[new((int)Event.RecoveryRows, Outcome.Success, Purpose.None)].Delta);
        Assert.Equal(1, window.Counters[new((int)Event.JournalFinished, Outcome.Error, Purpose.Recovery)].Delta);
    }

    private sealed class FailingRecoveryJournal : IDeliveryStatusJournal
    {
        public Task AppendAsync(StatusChangeEntry entry, CancellationToken ct) => throw new IOException("injected_recovery_journal_failure");
        public Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct) =>
            throw new IOException("injected_recovery_journal_failure");
    }

    [PostgresTheory]
    [InlineData("accepted")] [InlineData("rejected")] [InlineData("journal_error")]
    [InlineData("unknown_commit")] [InlineData("stale")] [InlineData("timeout")]
    public async Task MeasurementMatchesRealPostgresAndHttpIncludingUnknownCommit(string scenario)
    {
        using var collector = new MeasurementCollector(new() { Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused" });
        await CreateStartedCampaignAsync();
        await using var server = await OperatorServer.Start(async context =>
        {
            if (scenario == "timeout") { await Task.Delay(10000, context.RequestAborted); return; }
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(scenario == "rejected"
                ? "{\"result\":\"rejected\",\"code\":\"SimulatedOperatorRejected\"}"
                : "{\"result\":\"accepted\",\"code\":\"AcceptedByProvider\"}");
        });
        using var sender = server.Sender(scenario == "timeout" ? .1 : 5);
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        var completion = A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._));
        if (scenario is "stale" or "unknown_commit")
        {
            completion.ReturnsLazily(async (Delivery row, string? owner, DateTime? expiry, CancellationToken ct) =>
            {
                if (scenario == "stale") return false;
                Assert.True(await target.TryCompleteAsync(row, owner, expiry, ct));
                throw new IOException("injected_lost_acknowledgement");
            });
        }
        IDeliveryStatusJournal journal = scope.ServiceProvider.GetRequiredService<IDeliveryStatusJournal>();
        if (scenario == "journal_error") journal = new FailingTerminalJournal(journal);
        var service = new DeliveryProcessingService(repository, scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => sender, journal);
        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "performance-fixture", TimeSpan.FromSeconds(90), default));
        var capturedOwner = delivery.WorkerId;
        var capturedExpiry = delivery.LockExpiresAt;
        using var processingCancellation = new CancellationTokenSource();
        var processingToken = processingCancellation.Token;
        var exception = await Record.ExceptionAsync(() => service.ProcessAsync(delivery, processingToken));
        if (scenario is "stale" or "unknown_commit")
        {
            completion.MustHaveHappenedOnceExactly();
            // Фиксация использует независимый срок записи, а не токен закрепления.
            A.CallTo(() => repository.TryCompleteAsync(delivery, capturedOwner, capturedExpiry, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        }
        var window = collector.Close()!;
        long Count(Event metric, Outcome outcome) => window.Counters.GetValueOrDefault(new((int)metric, outcome, Purpose.None))?.Delta ?? 0;
        // Устаревшее закрепление с подтверждённым успехом применяется как поздний успех.
        var committed = scenario is not "timeout";
        // Перечитывание состояния подтверждает и потерянный ответ фиксации: коммит уже применён.
        var confirmed = committed;
        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(committed ? scenario == "rejected" ? DeliveryStatus.Failed : DeliveryStatus.Sent : DeliveryStatus.InProgress, stored.DeliveryStatus);
        Assert.Equal(confirmed && scenario != "rejected" ? 1 : 0, Count(Event.TerminalApplied, Outcome.Sent));
        Assert.Equal(confirmed && scenario == "rejected" ? 1 : 0, Count(Event.TerminalApplied, Outcome.Failed));
        Assert.Equal(committed ? 1 : 0, Count(Event.ProcessingFinished, Outcome.TerminalPathComplete));
        Assert.Equal(0, Count(Event.AfterTerminalApplied, Outcome.Error));
        Assert.Equal(scenario == "journal_error" ? 1 : 0,
            window.Counters.GetValueOrDefault(new((int)Event.JournalFinished, Outcome.Error, Purpose.Terminal))?.Delta ?? 0);
        if (scenario == "journal_error")
        {
            using var history = JsonDocument.Parse(await Journal(delivery.Id));
            Assert.DoesNotContain(history.RootElement.EnumerateArray(), entry =>
                (DeliveryStatus)entry.GetProperty("new_status").GetInt32() is DeliveryStatus.Sent or DeliveryStatus.Failed);
            // Замеры сверяют пропуск диагностикой: терминальный переход не записан.
            var gap = Assert.Single(await target.GetJournalGapsAsync(delivery.CampaignId, CancellationToken.None));
            Assert.Equal(1, gap.MissingTransitions);
        }
        if (scenario == "timeout") Assert.NotNull(exception);
        else Assert.Null(exception);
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
