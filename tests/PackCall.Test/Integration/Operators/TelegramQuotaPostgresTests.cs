using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Exceptions;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Sending;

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
