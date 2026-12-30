using Microsoft.EntityFrameworkCore;
using Npgsql;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

/// <summary>Выдаёт разрешения на отправку и паузы квоты в PostgreSQL по часам базы данных.</summary>
public sealed class PostgresSendQuotaStore(IDbContextFactory<AppDbContext> factory) : ISendQuotaStore
{
    public async Task BindRouteAsync(OperatorKey route, long quotaId, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO operator_route_quotas (channel, operator, quota_id)
                SELECT {route.Channel}, {route.Name}, {quotaId}
                WHERE NOT EXISTS (SELECT 1 FROM operator_route_quotas
                    WHERE channel = {route.Channel} AND operator = {route.Name} AND quota_id = {quotaId})
                ON CONFLICT (channel, operator) DO UPDATE SET quota_id = EXCLUDED.quota_id
                """, ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("bind", error);
        }
    }

    /// <inheritdoc/>
    public async Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Слот выдаётся только на текущий момент. Будущее разрешение нельзя использовать после наступления общей паузы.
                var delay = await db.Database.SqlQuery<TimeSpan>($"""
                    WITH permit AS (
                        INSERT INTO telegram_bot_quotas (bot_id, next_request_at)
                        VALUES ({quotaId}, clock_timestamp() + {interval})
                        ON CONFLICT (bot_id) DO UPDATE SET next_request_at = clock_timestamp() + {interval}
                        WHERE telegram_bot_quotas.next_request_at <= clock_timestamp()
                        RETURNING 1
                    )
                    SELECT CASE WHEN EXISTS (SELECT 1 FROM permit) THEN interval '0'
                                ELSE LEAST(interval '1 second', GREATEST(interval '1 millisecond',
                                    (SELECT next_request_at FROM telegram_bot_quotas WHERE bot_id = {quotaId})
                                    - clock_timestamp()))
                           END AS "Value"
                    """).AsAsyncEnumerable().SingleAsync(ct);
                if (delay == TimeSpan.Zero)
                {
                    ct.ThrowIfCancellationRequested();
                    return;
                }
                await Task.Delay(delay, ct);
            }
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("wait", error);
        }
    }

    /// <inheritdoc/>
    public async Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_bot_quotas (bot_id, next_request_at)
                VALUES ({quotaId}, clock_timestamp() + {retryAfter})
                ON CONFLICT (bot_id) DO UPDATE
                SET next_request_at = GREATEST(telegram_bot_quotas.next_request_at, clock_timestamp() + {retryAfter})
                """, ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("pause", error);
        }
    }

    /// <summary>Оборачивает ошибку базы данных в SendQuotaStoreException с кодом причины.</summary>
    private static SendQuotaStoreException Wrap(string operation, Exception error)
    {
        var reason = error switch
        {
            PostgresException postgres => $"PostgresError:{postgres.SqlState}",
            TimeoutException => "Timeout",
            NpgsqlException { InnerException: TimeoutException } => "Timeout",
            _ => "DatabaseError"
        };
        return new SendQuotaStoreException(operation, reason, error);
    }
}
