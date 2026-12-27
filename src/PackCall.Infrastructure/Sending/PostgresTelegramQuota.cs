using Microsoft.EntityFrameworkCore;

namespace PackCall.Infrastructure.Sending;

public sealed class PostgresTelegramQuota(IDbContextFactory<AppDbContext> factory, long botId) : ITelegramQuota
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(33.5);

    public async Task WaitForPermitAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        while (true)
        {
            // Слот выдаётся только на текущий момент. Будущее разрешение нельзя использовать после наступления общей паузы.
            var delay = await db.Database.SqlQuery<TimeSpan>($"""
                WITH permit AS (
                    INSERT INTO telegram_bot_quotas (bot_id, next_request_at)
                    VALUES ({botId}, clock_timestamp() + {Interval})
                    ON CONFLICT (bot_id) DO UPDATE SET next_request_at = clock_timestamp() + {Interval}
                    WHERE telegram_bot_quotas.next_request_at <= clock_timestamp()
                    RETURNING 1
                )
                SELECT CASE WHEN EXISTS (SELECT 1 FROM permit) THEN interval '0'
                            ELSE LEAST(interval '1 second', GREATEST(interval '1 millisecond',
                                (SELECT next_request_at FROM telegram_bot_quotas WHERE bot_id = {botId})
                                - clock_timestamp()))
                       END AS "Value"
                """).AsAsyncEnumerable().SingleAsync(ct);
            if (delay == TimeSpan.Zero) return;
            await Task.Delay(delay, ct);
        }
    }

    public async Task PauseAsync(TimeSpan retryAfter, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_bot_quotas (bot_id, next_request_at)
            VALUES ({botId}, clock_timestamp() + {retryAfter})
            ON CONFLICT (bot_id) DO UPDATE
            SET next_request_at = GREATEST(telegram_bot_quotas.next_request_at, clock_timestamp() + {retryAfter})
            """, ct);
    }
}
