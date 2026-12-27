using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Sending;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class TelegramQuotaPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task ConcurrentSendersShareOneBotAndKeepOtherBotsIndependent()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var first = new PostgresTelegramQuota(factory, 123);
        var second = new PostgresTelegramQuota(factory, 123);
        var otherBot = new PostgresTelegramQuota(factory, 456);

        var started = Stopwatch.GetTimestamp();
        async Task AcquireEight(ITelegramQuota quota)
        {
            for (var i = 0; i < 8; i++)
                await quota.WaitForPermitAsync(default);
        }
        await Task.WhenAll(AcquireEight(first), AcquireEight(second));
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(500));

        await first.PauseAsync(TimeSpan.FromSeconds(2), default);
        await second.PauseAsync(TimeSpan.FromMilliseconds(1), default);
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await otherBot.WaitForPermitAsync(budget.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitForPermitAsync(budget.Token));
    }
}
