using Microsoft.EntityFrameworkCore;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

/// <summary>Выдаёт разрешения на отправку и паузы квоты в PostgreSQL по часам базы данных.</summary>
public sealed class PostgresSendQuotaStore(IDbContextFactory<AppDbContext> factory) : ISendQuotaStore
{
    private const decimal MaximumTelegramMessageCost = 0.1m;
    private static readonly TimeSpan ProbeLease = TimeSpan.FromSeconds(20);

    public async Task<bool> TryReserveTelegramStarsAsync(Guid campaignId, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH locked AS MATERIALIZED (
                    SELECT id FROM campaigns WHERE id = {campaignId} FOR NO KEY UPDATE
                )
                UPDATE campaigns AS campaign
                SET telegram_reserved_stars = telegram_reserved_stars + {MaximumTelegramMessageCost}
                FROM locked
                WHERE campaign.id = locked.id AND campaign.status = {(int)CampaignStatus.InProgress}
                  AND campaign.expires_at > clock_timestamp()
                  AND telegram_reserved_stars <= telegram_budget_stars - {MaximumTelegramMessageCost}
                """, ct) == 1;
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("reserve-stars", error);
        }
    }

    public async Task RefundTelegramStarsAsync(Guid campaignId, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE campaigns SET telegram_reserved_stars = telegram_reserved_stars - {MaximumTelegramMessageCost}
                WHERE id = {campaignId} AND telegram_reserved_stars >= {MaximumTelegramMessageCost}
                """, ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("refund-stars", error);
        }
    }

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
    public async Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct) =>
        await WaitForSlotAsync(quotaId, interval, deferOnLimit: false, ct);

    public Task<TelegramSendPermit> WaitForDeliveryPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct) =>
        WaitForSlotAsync(quotaId, interval, deferOnLimit: true, ct);

    private async Task<TelegramSendPermit> WaitForSlotAsync(long quotaId, TimeSpan interval, bool deferOnLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var probeId = Guid.NewGuid();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Слот выдаётся только на текущий момент. Будущее разрешение нельзя использовать после наступления общей паузы.
                var slot = await db.Database.SqlQuery<Slot>($"""
                    WITH permit AS (
                        INSERT INTO telegram_bot_quotas (bot_id, next_request_at)
                        VALUES ({quotaId}, clock_timestamp() + {interval})
                        ON CONFLICT (bot_id) DO UPDATE SET next_request_at = clock_timestamp() + {interval},
                            probe_id = CASE WHEN telegram_bot_quotas.circuit_open_until IS NOT NULL THEN {probeId} END,
                            probe_expires_at = CASE WHEN telegram_bot_quotas.circuit_open_until IS NOT NULL
                                THEN clock_timestamp() + {ProbeLease} END
                        WHERE telegram_bot_quotas.next_request_at <= clock_timestamp()
                          AND (telegram_bot_quotas.circuit_open_until IS NULL OR {deferOnLimit}
                            AND telegram_bot_quotas.circuit_open_until <= clock_timestamp()
                            AND coalesce(telegram_bot_quotas.probe_expires_at, '-infinity') <= clock_timestamp())
                        RETURNING probe_id
                    )
                    SELECT CASE WHEN EXISTS (SELECT 1 FROM permit) THEN interval '0'
                                ELSE LEAST(interval '1 second', GREATEST(interval '1 millisecond',
                                    (SELECT next_request_at FROM telegram_bot_quotas WHERE bot_id = {quotaId})
                                    - clock_timestamp()))
                           END AS "Delay",
                           (SELECT greatest(limited_until, circuit_open_until, probe_expires_at) - clock_timestamp()
                               FROM telegram_bot_quotas WHERE bot_id = {quotaId}) AS "LimitDelay",
                           (SELECT probe_id FROM permit) AS "ProbeId"
                    """).AsAsyncEnumerable().SingleAsync(ct);
                if (slot.Delay == TimeSpan.Zero)
                {
                    ct.ThrowIfCancellationRequested();
                    return new(null, slot.ProbeId);
                }
                if (deferOnLimit && slot.LimitDelay is { } limit && limit > TimeSpan.Zero)
                    return new(limit);
                await Task.Delay(slot.Delay, ct);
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
                INSERT INTO telegram_bot_quotas (bot_id, next_request_at, limited_until)
                VALUES ({quotaId}, clock_timestamp() + {retryAfter}, clock_timestamp() + {retryAfter})
                ON CONFLICT (bot_id) DO UPDATE
                SET next_request_at = GREATEST(telegram_bot_quotas.next_request_at, clock_timestamp() + {retryAfter}),
                    limited_until = GREATEST(telegram_bot_quotas.limited_until, clock_timestamp() + {retryAfter})
                """, ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("pause", error);
        }
    }

    public async Task<TimeSpan?> GetTelegramDispatchDelayAsync(long quotaId, Guid? probeId, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return await db.Database.SqlQuery<TimeSpan?>($"""
                SELECT CASE
                    WHEN limited_until > statement_timestamp() THEN limited_until - statement_timestamp()
                    WHEN (CAST({probeId} AS uuid) IS NULL AND circuit_open_until IS NULL)
                         OR (probe_id = CAST({probeId} AS uuid) AND probe_expires_at > statement_timestamp()) THEN NULL
                    ELSE greatest(interval '1 second', circuit_open_until - statement_timestamp(),
                        probe_expires_at - statement_timestamp())
                END AS "Value"
                FROM telegram_bot_quotas WHERE bot_id = {quotaId}
                """).SingleAsync(ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("verify-probe", error);
        }
    }

    public async Task RecordTelegramFeedbackAsync(long quotaId, Guid? probeId, TelegramFeedback feedback,
        TimeSpan[] circuitIntervals, CancellationToken ct)
    {
        var definitive = feedback == TelegramFeedback.Definitive;
        var missing = feedback == TelegramFeedback.RateLimitedWithoutDelay;
        var temporary = feedback == TelegramFeedback.TemporaryFailure;
        var limited = feedback is TelegramFeedback.RateLimited or TelegramFeedback.RateLimitedWithoutDelay;
        var probing = probeId.HasValue;
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH locked AS MATERIALIZED (
                    SELECT * FROM telegram_bot_quotas WHERE bot_id = {quotaId}
                        AND (NOT {definitive} OR {probing} OR consecutive_failures > 0 OR missing_retry_after)
                    FOR NO KEY UPDATE
                ), observed AS MATERIALIZED (
                    SELECT locked.*, clock_timestamp() AS now,
                        {temporary} OR {missing} AND missing_retry_after AS failed
                    FROM locked
                ), decision AS MATERIALIZED (
                    SELECT observed.*,
                        CASE WHEN {definitive} THEN 0
                             WHEN failed THEN LEAST(consecutive_failures + 1, 3)
                             ELSE consecutive_failures END AS failures,
                        {probing} AND failed OR NOT {probing} AND failed AND consecutive_failures = 2 AS open_circuit
                    FROM observed
                    WHERE ({probing} AND probe_id = CAST({probeId} AS uuid) AND probe_expires_at > now)
                       OR (NOT {probing} AND circuit_open_until IS NULL)
                )
                UPDATE telegram_bot_quotas AS bot
                SET consecutive_failures = decision.failures,
                    circuit_step = CASE WHEN {definitive} THEN 0
                        WHEN decision.open_circuit THEN LEAST(decision.circuit_step + 1, cardinality({circuitIntervals}) - 1)
                        ELSE decision.circuit_step END,
                    circuit_open_until = CASE
                        WHEN {definitive} THEN NULL
                        WHEN decision.open_circuit OR {probing} AND NOT {limited}
                            THEN decision.now + ({circuitIntervals}::interval[])[LEAST(decision.circuit_step + 1, cardinality({circuitIntervals}))]
                        ELSE decision.circuit_open_until END,
                    probe_id = NULL, probe_expires_at = NULL,
                    missing_retry_after = {missing} OR NOT ({definitive} OR {limited}) AND decision.missing_retry_after
                FROM decision WHERE bot.bot_id = decision.bot_id
                """, ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw Wrap("telegram-feedback", error);
        }
    }

    private sealed record Slot(TimeSpan Delay, TimeSpan? LimitDelay, Guid? ProbeId);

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
