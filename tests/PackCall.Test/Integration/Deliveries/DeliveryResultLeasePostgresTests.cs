using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class DeliveryResultLeasePostgresTests : PostgresTestBase
{
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Result_ActiveLease_CompletesWithJournal(bool success)
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", TimeSpan.FromMinutes(2), CancellationToken.None));
        _sender.Handler = _ => Result(success);
        await service.ProcessAsync(delivery, CancellationToken.None);
        await AssertTerminal(delivery, success);
        await using var fresh = _provider!.CreateAsyncScope();
        Assert.Equal(CampaignStatus.Completed, (await fresh.ServiceProvider.GetRequiredService<ICampaignService>().GetCampaignAsync(campaignId, CancellationToken.None))!.Status);
    }

    [PostgresTheory]
    [InlineData(true, "waiting", false)] [InlineData(false, "waiting", false)]
    [InlineData(true, "captured", false)] [InlineData(false, "captured", false)]
    [InlineData(true, "captured", true)] [InlineData(false, "captured", true)]
    [InlineData(true, "sent", false)] [InlineData(false, "sent", false)]
    [InlineData(true, "sent", true)] [InlineData(false, "sent", true)]
    [InlineData(true, "failed", false)] [InlineData(false, "failed", false)]
    [InlineData(true, "failed", true)] [InlineData(false, "failed", true)]
    [InlineData(true, "owner", false)] [InlineData(false, "owner", false)]
    [InlineData(true, "expired", false)] [InlineData(false, "expired", false)]
    public async Task Result_StaleLease_DoesNotChangeRowOrJournal(bool success, string state, bool sameWorker)
    {
        await CreateStartedCampaignAsync();
        await using var oldScope = _provider!.CreateAsyncScope();
        var oldRepository = oldScope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var oldService = oldScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var lease = TimeSpan.FromSeconds(state == "expired" ? 3 : 30);
        var old = Assert.Single(await oldRepository.CaptureBatchAsync(1, "worker-A", lease, CancellationToken.None));
        // Проверяем отслеживаемый снимок и последующий SaveChanges того же контекста.
        old = Assert.IsType<Delivery>(await oldRepository.Get(old.Id, CancellationToken.None));
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.AsyncHandler = (_, _) => { sending.TrySetResult(); return release.Task; };
        var late = oldService.ProcessAsync(old, CancellationToken.None);
        await sending.Task.WaitAsync(Timeout);
        await using var nextScope = _provider!.CreateAsyncScope();
        var nextRepository = nextScope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var nextService = nextScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Delivery? next = null;
        if (state == "owner")
        {
            await nextScope.ServiceProvider.GetRequiredService<AppDbContext>().Database
                .ExecuteSqlInterpolatedAsync($"UPDATE deliveries SET worker_id = {"worker-B"} WHERE id = {old.Id}");
            var changed = await ReadDelivery(old.Id);
            Assert.Equal(old.LockExpiresAt, changed.LockExpiresAt);
            Assert.NotEqual(old.WorkerId, changed.WorkerId);
        }
        else if (state != "expired")
        {
            await nextScope.ServiceProvider.GetRequiredService<AppDbContext>().Database
                .ExecuteSqlInterpolatedAsync($"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {old.Id}");
            Assert.Single(await nextRepository.ReleaseExpiredLocksAsync(CancellationToken.None));
            // Политика повторов назначает задержку после зарегистрированной попытки; сдвигаем её для повторного захвата.
            await nextScope.ServiceProvider.GetRequiredService<AppDbContext>().Database
                .ExecuteSqlInterpolatedAsync($"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {old.Id}");
            if (state != "waiting")
            {
                next = Assert.Single(await nextRepository.CaptureBatchAsync(1, sameWorker ? "worker-A" : "worker-B", TimeSpan.FromMinutes(2), CancellationToken.None));
                Assert.NotEqual(old.LockExpiresAt, next.LockExpiresAt);
                if (state is "sent" or "failed")
                {
                    _sender.AsyncHandler = null;
                    _sender.Handler = _ => Result(state == "sent");
                    await nextService.ProcessAsync(next, CancellationToken.None);
                }
            }
        }
        if (state == "expired")
        {
            // Дождаться истечения именно исходного закрепления после допуска отправителя.
            var oldExpiry = old.LockExpiresAt!.Value;
            await nextScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_sleep(greatest(0, extract(epoch FROM ({oldExpiry} - clock_timestamp()))))");
            Assert.True(await DatabaseNow() >= oldExpiry);
        }
        var before = Snapshot(await ReadDelivery(old.Id));
        var history = await Journal(old.Id);
        release.SetResult(Result(success));
        await late.WaitAsync(Timeout);
        await oldScope.ServiceProvider.GetRequiredService<AppDbContext>().SaveChangesAsync();
        if (success)
        {
            // Проверенный поздний успех применяется без действующего закрепления.
            Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(old.Id)).DeliveryStatus);
            using var journalNow = JsonDocument.Parse(await Journal(old.Id));
            Assert.Contains(journalNow.RootElement.EnumerateArray(), entry =>
                entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        }
        else
        {
            // Устаревший отказ не меняет ни строку, ни журнал.
            Assert.Equal(before, Snapshot(await ReadDelivery(old.Id)));
            Assert.Equal(history, await Journal(old.Id));
        }
        if (state == "captured")
        {
            if (success)
            {
                // Поздний успех уже завершил доставку и кампанию: повторная обработка не выполняется.
                Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(old.Id)).DeliveryStatus);
            }
            else
            {
                _sender.AsyncHandler = null;
                _sender.Handler = _ => SendResult.Success();
                await nextService.ProcessAsync(next!, CancellationToken.None);
                Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(old.Id)).DeliveryStatus);
            }
        }
    }
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_StorageErrorOrCancellation_DetachesBeforeSqlFailure(bool cancelBlocked)
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var service = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        await context.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
        await using var blocker = new NpgsqlConnection(_connectionString);
        await blocker.OpenAsync();
        await using var observer = new NpgsqlConnection(_connectionString);
        await observer.OpenAsync();
        var captured = Assert.Single(await repository.CaptureBatchAsync(1, "worker-A", TimeSpan.FromMinutes(2), CancellationToken.None));
        var tracked = Assert.IsType<Delivery>(await repository.Get(captured.Id, CancellationToken.None));
        Assert.Equal(EntityState.Unchanged, context.Entry(tracked).State);
        var before = SnapshotExceptUpdatedAt(tracked);
        var history = await Journal(tracked.Id, observer);

        if (cancelBlocked)
        {
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var rowLock = new NpgsqlCommand("SELECT id FROM deliveries WHERE id = @id FOR UPDATE", blocker, transaction))
            {
                rowLock.Parameters.AddWithValue("id", tracked.Id);
                await rowLock.ExecuteScalarAsync();
            }
            using var cancellation = new CancellationTokenSource();
            var processing = service.ProcessAsync(tracked, cancellation.Token);
            await WaitBlocked(pid, observer);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing.WaitAsync(Timeout));
            await transaction.RollbackAsync();
        }
        else
        {
            // Ограничение временно отвергает terminal UPDATE на стороне PostgreSQL.
            await using var constraint = new NpgsqlCommand(
                "ALTER TABLE deliveries ADD CONSTRAINT reject_terminal CHECK (delivery_status <> 2)", blocker);
            await constraint.ExecuteNonQueryAsync();
            // Повтор записи из памяти ограничен коротким сроком: ошибка фиксации доходит до вызывающего.
            var retryService = new DeliveryProcessingService(repository,
                scope.ServiceProvider.GetRequiredService<ICampaignRepository>(),
                (_, _) => _sender,
                scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>(),
                persistRetryTimeout: TimeSpan.FromSeconds(2));
            var error = await Assert.ThrowsAsync<PostgresException>(() => retryService.ProcessAsync(tracked, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            // Убираем причину ошибки до SaveChanges: оставшийся tracked-снимок теперь
            // смог бы записать ложный terminal и сделать проверку красной.
            constraint.CommandText = "ALTER TABLE deliveries DROP CONSTRAINT reject_terminal";
            await constraint.ExecuteNonQueryAsync();
        }

        await context.SaveChangesAsync(CancellationToken.None);
        Assert.Equal(before, SnapshotExceptUpdatedAt(await ReadDelivery(tracked.Id)));
        Assert.Equal(history, await Journal(tracked.Id));
        // Отмена может наступить на регистрации до TryComplete: сущность не изменена и не сохранит ложный terminal.
        Assert.True(context.Entry(tracked).State is EntityState.Detached or EntityState.Unchanged);
    }

    [PostgresFact]
    public async Task Result_CompletesBeforeExpiry_RecoveryWaitingOnCommitCannotRequeueTerminal()
    {
        await CreateStartedCampaignAsync();
        await using var completing = _provider!.CreateAsyncScope();
        await using var recovering = _provider!.CreateAsyncScope();
        var completeRepository = completing.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var completeContext = completing.ServiceProvider.GetRequiredService<AppDbContext>();
        var recoveryContext = recovering.ServiceProvider.GetRequiredService<AppDbContext>();
        await completeContext.Database.OpenConnectionAsync();
        await recoveryContext.Database.OpenConnectionAsync();
        await using var observer = new NpgsqlConnection(_connectionString);
        await observer.OpenAsync();
        var delivery = Assert.Single(await completeRepository.CaptureBatchAsync(1, "worker-A", TimeSpan.FromSeconds(3), CancellationToken.None));
        var expiry = delivery.LockExpiresAt!.Value;
        var recoveryPid = ((NpgsqlConnection)recoveryContext.Database.GetDbConnection()).ProcessID;
        await using var transaction = await completeContext.Database.BeginTransactionAsync();
        await completing.ServiceProvider.GetRequiredService<IDeliveryProcessingService>().ProcessAsync(delivery, CancellationToken.None).WaitAsync(Timeout);
        {
            await using var wait = new NpgsqlCommand("SELECT pg_sleep(greatest(0, extract(epoch FROM (@expiry - clock_timestamp()))) + 0.02)", observer);
            wait.Parameters.AddWithValue("expiry", expiry);
            await wait.ExecuteNonQueryAsync();
        }
        var recovery = recovering.ServiceProvider.GetRequiredService<IDeliveryRepository>()
            .ReleaseExpiredLocksAsync(CancellationToken.None);
        await WaitBlocked(recoveryPid, observer);
        await transaction.CommitAsync();
        Assert.Empty(await recovery.WaitAsync(Timeout));
        await AssertTerminal(delivery, true);
        Assert.Empty(await completeRepository.CaptureBatchAsync(1, "worker-B", TimeSpan.FromMinutes(1), CancellationToken.None));
    }

    [PostgresTheory]
    [InlineData("double")]
    [InlineData("recovery")]
    [InlineData("expiry")]
    public async Task Result_ConcurrentSql_RespectsWinnerAndTimeAfterLock(string mode)
    {
        await CreateStartedCampaignAsync();
        await using var a = _provider!.CreateAsyncScope();
        await using var b = _provider!.CreateAsyncScope();
        var ra = a.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var rb = b.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var sa = a.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var sb = b.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var ca = a.ServiceProvider.GetRequiredService<AppDbContext>();
        var cb = b.ServiceProvider.GetRequiredService<AppDbContext>();
        await ca.Database.OpenConnectionAsync();
        await cb.Database.OpenConnectionAsync();
        var pidA = ((NpgsqlConnection)ca.Database.GetDbConnection()).ProcessID;
        var pidB = ((NpgsqlConnection)cb.Database.GetDbConnection()).ProcessID;
        await using var blocker = new NpgsqlConnection(_connectionString);
        await blocker.OpenAsync();
        await using var observer = new NpgsqlConnection(_connectionString);
        await observer.OpenAsync();
        var original = Assert.Single(await ra.CaptureBatchAsync(1, "worker-A", TimeSpan.FromSeconds(mode == "double" ? 60 : 4), CancellationToken.None));
        var second = Assert.IsType<Delivery>(await rb.Get(original.Id, CancellationToken.None));
        var before = Snapshot(original);
        var history = await Journal(original.Id, observer);
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var rowLock = new NpgsqlCommand("SELECT id FROM deliveries WHERE id = @id FOR UPDATE", blocker, transaction))
        {
            rowLock.Parameters.AddWithValue("id", original.Id);
            await rowLock.ExecuteScalarAsync();
        }
        var count = 0;
        _sender.Handler = _ => Result(Interlocked.Increment(ref count) == 1);
        var first = sa.ProcessAsync(original, CancellationToken.None);
        await WaitBlocked(pidA, observer);
        Task? concurrent = null;
        if (mode == "double")
        {
            concurrent = sb.ProcessAsync(second, CancellationToken.None);
            await WaitBlocked(pidB, observer);
        }
        else
        {
            // Проверка и ожидание используют часы PostgreSQL, а не часы приложения.
            await using var wait = new NpgsqlCommand("SELECT @expiry > clock_timestamp()", blocker, transaction);
            wait.Parameters.AddWithValue("expiry", original.LockExpiresAt ?? second.LockExpiresAt!.Value);
            Assert.True((bool)(await wait.ExecuteScalarAsync())!);
            wait.CommandText = "SELECT pg_sleep(greatest(0, extract(epoch FROM (@expiry - clock_timestamp()))) + 0.02)";
            await wait.ExecuteNonQueryAsync();
            if (mode == "recovery")
            {
                concurrent = rb.ReleaseExpiredLocksAsync(CancellationToken.None);
                await WaitBlocked(pidB, observer);
            }
        }
        await transaction.CommitAsync();
        await first.WaitAsync(Timeout);
        if (concurrent is not null) await concurrent.WaitAsync(Timeout);
        if (mode == "double")
        {
            var stored = await ReadDelivery(original.Id);
            await AssertTerminal(original, stored.DeliveryStatus == DeliveryStatus.Sent);
        }
        else if (mode == "expiry")
        {
            Assert.Equal(before, Snapshot(await ReadDelivery(original.Id)));
            Assert.Equal(history, await Journal(original.Id));
        }
        else
        {
            Assert.Equal(DeliveryStatus.Waiting, (await ReadDelivery(original.Id)).DeliveryStatus);
            Assert.Equal(history, await Journal(original.Id));
            var next = Assert.Single(await rb.CaptureBatchAsync(1, "worker-B", TimeSpan.FromMinutes(2), CancellationToken.None));
            _sender.Handler = _ => SendResult.Success();
            await sb.ProcessAsync(next, CancellationToken.None);
            Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(original.Id)).DeliveryStatus);
        }
    }

}

internal sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES")))
            Skip = "Задайте PACKCALL_TEST_POSTGRES для проверки на PostgreSQL.";
    }
}
