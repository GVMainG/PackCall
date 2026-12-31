using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Sending;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class TelegramQuotaPostgresTests : PostgresTestBase
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(33.5);

    [PostgresFact]
    public async Task ConcurrentSendersShareOneBotAndKeepOtherBotsIndependent()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var first = new PostgresSendQuotaStore(factory);
        var second = new PostgresSendQuotaStore(factory);
        var otherBot = new PostgresSendQuotaStore(factory);

        var started = Stopwatch.GetTimestamp();
        async Task AcquireEight(PostgresSendQuotaStore quota)
        {
            for (var i = 0; i < 8; i++)
                await quota.WaitForPermitAsync(123, Interval, default);
        }
        await Task.WhenAll(AcquireEight(first), AcquireEight(second));
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(500));

        await first.PauseAsync(123, TimeSpan.FromSeconds(2), default);
        await second.PauseAsync(123, TimeSpan.FromMilliseconds(1), default);
        using var otherBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await otherBot.WaitForPermitAsync(456, Interval, otherBudget.Token);
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => second.WaitForPermitAsync(123, Interval, budget.Token));
        Assert.Equal(budget.Token, canceled.CancellationToken);
    }

    [PostgresFact]
    public async Task PermitWaitsForSharedPauseInsteadOfUsingFutureSlot()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var store = new PostgresSendQuotaStore(factory);
        await store.WaitForPermitAsync(123, Interval, default);
        await store.PauseAsync(123, TimeSpan.FromMilliseconds(400), default);

        var started = Stopwatch.GetTimestamp();
        await store.WaitForPermitAsync(123, Interval, default);
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(300));
    }

    [PostgresFact]
    public async Task LongerPauseSurvivesClientRecreationAndShorterPause()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var first = new PostgresSendQuotaStore(factory);
        await first.PauseAsync(123, TimeSpan.FromSeconds(2), default);

        var recreated = new PostgresSendQuotaStore(factory);
        await recreated.PauseAsync(123, TimeSpan.FromMilliseconds(1), default);
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => recreated.WaitForPermitAsync(123, Interval, budget.Token));
        Assert.Equal(budget.Token, canceled.CancellationToken);
    }

    [PostgresFact]
    public async Task DeliveryPermitReportsFullSharedPauseAcrossWorkersAndRestarts()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var firstWorker = new PostgresSendQuotaStore(factory);
        await firstWorker.PauseAsync(123, TimeSpan.FromHours(36), default);

        var secondWorker = new PostgresSendQuotaStore(factory);
        await secondWorker.PauseAsync(123, TimeSpan.FromSeconds(60), default);
        var paused = await secondWorker.WaitForDeliveryPermitAsync(123, Interval, default);
        Assert.InRange(paused.RetryAfter!.Value, TimeSpan.FromHours(35.9), TimeSpan.FromHours(36));
        Assert.Equal(default, await secondWorker.WaitForDeliveryPermitAsync(124, Interval, default));
    }

    [PostgresFact]
    public async Task CircuitSharesBackoffAndFencesExpiredProbeAcrossWorkers()
    {
        const long botId = 123;
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var workerA = new PostgresSendQuotaStore(factory);
        var workerB = new PostgresSendQuotaStore(factory);
        var intervals = TelegramQuota.DefaultCircuitIntervals;
        await using var db = await factory.CreateDbContextAsync();

        for (var index = 0; index < 3; index++)
        {
            var worker = index == 1 ? workerB : workerA;
            Assert.Equal(default, await worker.WaitForDeliveryPermitAsync(botId, Interval, default));
            await worker.RecordTelegramFeedbackAsync(botId, null, TelegramFeedback.TemporaryFailure, intervals, default);
        }

        foreach (var seconds in new[] { 30, 60, 120, 240, 300, 300 })
        {
            var closed = await workerA.WaitForDeliveryPermitAsync(botId, Interval, default);
            Assert.InRange(closed.RetryAfter!.Value.TotalSeconds, seconds - 3, seconds);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE telegram_bot_quotas SET circuit_open_until = clock_timestamp() - interval '1 second',
                    next_request_at = clock_timestamp() - interval '1 second'
                WHERE bot_id = {botId}
                """);

            var contenders = await Task.WhenAll(
                workerA.WaitForDeliveryPermitAsync(botId, Interval, default),
                workerB.WaitForDeliveryPermitAsync(botId, Interval, default));
            var owner = Assert.Single(contenders, permit => permit.ProbeId.HasValue);
            var waiting = Assert.Single(contenders, permit => permit.RetryAfter.HasValue);
            Assert.InRange(waiting.RetryAfter!.Value.TotalSeconds, 17, 20);
            Assert.Null(await workerA.GetTelegramDispatchDelayAsync(botId, owner.ProbeId, default));

            if (seconds == 30)
            {
                var previous = owner;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE telegram_bot_quotas SET probe_expires_at = clock_timestamp() - interval '1 second',
                        next_request_at = clock_timestamp() - interval '1 second' WHERE bot_id = {botId}
                    """);
                owner = await workerB.WaitForDeliveryPermitAsync(botId, Interval, default);
                Assert.NotNull(owner.ProbeId);
                Assert.NotEqual(previous.ProbeId, owner.ProbeId);
                Assert.NotNull(await workerA.GetTelegramDispatchDelayAsync(botId, previous.ProbeId, default));
                await workerA.RecordTelegramFeedbackAsync(botId, previous.ProbeId, TelegramFeedback.Definitive, intervals, default);
                Assert.NotNull((await workerA.WaitForDeliveryPermitAsync(botId, Interval, default)).RetryAfter);
            }

            await workerB.RecordTelegramFeedbackAsync(botId, owner.ProbeId, TelegramFeedback.TemporaryFailure, intervals, default);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE telegram_bot_quotas SET circuit_open_until = clock_timestamp() - interval '1 second',
                next_request_at = clock_timestamp() - interval '1 second' WHERE bot_id = {botId}
            """);
        var last = await workerA.WaitForDeliveryPermitAsync(botId, Interval, default);
        Assert.NotNull(last.ProbeId);
        await workerA.RecordTelegramFeedbackAsync(botId, last.ProbeId, TelegramFeedback.Definitive, intervals, default);
        Assert.Equal(default, await workerB.WaitForDeliveryPermitAsync(botId, Interval, default));
    }

    [PostgresFact]
    public async Task RepeatedRateLimitWithoutDeadlineEntersCircuitAndSuccessDoesNotShortenSharedPause()
    {
        const long botId = 321;
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var store = new PostgresSendQuotaStore(factory);
        var intervals = TelegramQuota.DefaultCircuitIntervals;
        await store.PauseAsync(botId, TimeSpan.FromSeconds(60), default);
        await store.RecordTelegramFeedbackAsync(botId, null, TelegramFeedback.RateLimitedWithoutDelay, intervals, default);
        await store.RecordTelegramFeedbackAsync(botId, null, TelegramFeedback.Definitive, intervals, default);
        Assert.InRange((await store.WaitForDeliveryPermitAsync(botId, Interval, default)).RetryAfter!.Value.TotalSeconds, 57, 60);

        for (var failure = 0; failure < 4; failure++)
            await store.RecordTelegramFeedbackAsync(botId, null, TelegramFeedback.RateLimitedWithoutDelay, intervals, default);
        await using var db = await factory.CreateDbContextAsync();
        var circuitSeconds = await db.Database.SqlQuery<double>($"""
            SELECT extract(epoch FROM circuit_open_until - clock_timestamp())::float8 AS "Value"
            FROM telegram_bot_quotas WHERE bot_id = {botId}
            """).SingleAsync();
        Assert.InRange(circuitSeconds, 27, 30);
    }

    [PostgresFact]
    public async Task CallerCancellationIsNotWrappedAndKeepsCallerToken()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var store = new PostgresSendQuotaStore(factory);
        await store.PauseAsync(123, TimeSpan.FromSeconds(5), default);

        using var waitBudget = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.WaitForPermitAsync(123, Interval, waitBudget.Token));
        Assert.Equal(waitBudget.Token, canceled.CancellationToken);

        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();
        var waitCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.WaitForPermitAsync(123, Interval, alreadyCanceled.Token));
        Assert.Equal(alreadyCanceled.Token, waitCanceled.CancellationToken);
        var pauseCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.PauseAsync(123, TimeSpan.FromSeconds(1), alreadyCanceled.Token));
        Assert.Equal(alreadyCanceled.Token, pauseCanceled.CancellationToken);
    }

    [PostgresFact]
    public async Task DatabaseFailureBecomesCoreStoreErrorWithSafeReason()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE telegram_bot_quotas RENAME TO telegram_bot_quotas_unavailable");
        var store = new PostgresSendQuotaStore(factory);

        var wait = await Assert.ThrowsAsync<SendQuotaStoreException>(
            () => store.WaitForPermitAsync(123, Interval, default));
        var waitInner = Assert.IsType<PostgresException>(wait.InnerException);
        Assert.Equal("wait", wait.Operation);
        Assert.Equal("PostgresError:42P01", wait.Reason);
        Assert.DoesNotContain(waitInner.MessageText, wait.Message);

        var pause = await Assert.ThrowsAsync<SendQuotaStoreException>(
            () => store.PauseAsync(123, TimeSpan.FromSeconds(1), default));
        var pauseInner = Assert.IsType<PostgresException>(pause.InnerException);
        Assert.Equal("pause", pause.Operation);
        Assert.Equal("PostgresError:42P01", pause.Reason);
        Assert.DoesNotContain(pauseInner.MessageText, pause.Message);
    }
}
