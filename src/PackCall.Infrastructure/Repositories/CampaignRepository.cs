using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PackCall.Core;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;

namespace PackCall.Infrastructure.Repositories;

/// <summary>Реализует хранилище кампаний в PostgreSQL: атомарное создание со снимком и условные смены статусов.</summary>
public sealed class CampaignRepository(AppDbContext dbContext, IDbContextFactory<AppDbContext> factory) : ICampaignRepository
{
    /// <inheritdoc/>
    public Task<Campaign?> GetAsync(Guid id, CancellationToken ct) =>
        dbContext.Campaigns
            .AsNoTracking()
            .SingleOrDefaultAsync(campaign => campaign.Id == id, ct);

    /// <inheritdoc/>
    public Task<Campaign?> GetByIdempotencyKeyAsync(string key, CancellationToken ct) =>
        dbContext.Campaigns.AsNoTracking()
            .SingleOrDefaultAsync(campaign => campaign.IdempotencyKey == key, ct);

    /// <inheritdoc/>
    public async Task<CampaignDetails?> GetDetailsAsync(Guid id, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var campaign = await GetAsync(id, ct);
        if (campaign is null)
            return null;

        var contacts = await dbContext.CampaignContacts.LongCountAsync(contact => contact.CampaignId == id, ct);
        var channels = await GetChannelsAsync(id, ct);
        var summary = await ReadDeliverySummaryAsync(id, ct);
        var notices = campaign.Status == CampaignStatus.InProgress ? await GetRouteNoticesAsync(campaign, ct) : [];
        var retryBases = campaign.ParentCampaignId.HasValue ? await dbContext.Database.SqlQuery<RetryCancellationBasis>($"""
            SELECT d.cancelled_by_delivery_id AS "DeliveryId", accepted_campaign.id AS "CampaignId",
                count(*)::int AS "DeliveryCount"
            FROM deliveries AS d
            LEFT JOIN campaigns AS accepted_campaign ON accepted_campaign.id = d.cancelled_by_campaign_id
            WHERE d.campaign_id = {id} AND d.cancelled_by_delivery_id IS NOT NULL
              AND d.delivery_status IN ({(int)DeliveryStatus.Cancelled}, {(int)DeliveryStatus.Unknown})
            GROUP BY d.cancelled_by_delivery_id, accepted_campaign.id
            ORDER BY d.cancelled_by_delivery_id
            """).ToListAsync(ct) : [];
        await transaction.CommitAsync(ct);
        var deliveries = new DeliveryStatusCounts(checked((int)summary.Total), summary.Waiting, summary.InProgress,
            summary.Sent, summary.Failed, summary.Unknown, summary.Cancelled);
        return new CampaignDetails(campaign, deliveries, contacts, channels.Order(StringComparer.Ordinal).ToArray(),
            summary.PlannedReach, summary.ConfirmedReach) { RouteNotices = notices, RetryCancellationBases = retryBases };
    }

    private Task<List<CampaignRouteNotice>> GetRouteNoticesAsync(Campaign campaign, CancellationToken ct) =>
        dbContext.Database.SqlQuery<CampaignRouteNotice>($"""
            WITH activity AS (
                SELECT channel, operator, max(last_progress_at) AS progressed_at,
                    min(CASE
                        WHEN delivery_status = {(int)DeliveryStatus.Waiting}
                            AND (next_attempt_at IS NULL OR next_attempt_at <= statement_timestamp())
                            AND nullif(btrim(address_snapshot), '') IS NOT NULL
                        THEN greatest(next_attempt_at, created_at)
                        WHEN delivery_status = {(int)DeliveryStatus.InProgress} AND lock_expires_at <= statement_timestamp()
                        THEN lock_expires_at
                    END) AS ready_at,
                    bool_or(delivery_status = {(int)DeliveryStatus.Waiting} AND next_attempt_at > statement_timestamp()) AS retry_wait,
                    bool_or(delivery_status = {(int)DeliveryStatus.InProgress} AND next_attempt_at > statement_timestamp()) AS quota_wait
                FROM deliveries
                WHERE campaign_id = {campaign.Id}
                GROUP BY channel, operator
            ),
            notices AS (
                SELECT activity.channel, activity.operator, CASE
                    WHEN quota_wait OR (greatest(quota.next_request_at, quota.limited_until,
                        quota.circuit_open_until, quota.probe_expires_at) > statement_timestamp()
                        AND (ready_at IS NOT NULL OR retry_wait)) THEN 'Quota'
                    WHEN ready_at IS NOT NULL AND
                        greatest(ready_at, progressed_at, {campaign.UpdatedAt}) <= statement_timestamp() - interval '5 minutes'
                    THEN 'Idle'
                    WHEN ready_at IS NULL AND retry_wait THEN 'Retry'
                END AS reason
                FROM activity
                LEFT JOIN operator_route_quotas AS route ON route.channel = activity.channel
                    AND (activity.operator IS NULL OR route.operator = activity.operator)
                LEFT JOIN telegram_bot_quotas AS quota ON quota.bot_id = route.quota_id
                WHERE {campaign.ExpiresAt} > statement_timestamp()
            )
            SELECT channel AS "Channel", operator AS "Operator", reason AS "Reason"
            FROM notices WHERE reason IS NOT NULL
            ORDER BY channel, operator
            """).ToListAsync(ct);

    private Task<DeliverySummary> ReadDeliverySummaryAsync(Guid campaignId, CancellationToken ct) =>
        dbContext.Database.SqlQuery<DeliverySummary>($"""
            SELECT count(*) AS "Total",
                count(*) FILTER (WHERE delivery_status = {(int)DeliveryStatus.Waiting})::int AS "Waiting",
                count(*) FILTER (WHERE delivery_status = {(int)DeliveryStatus.InProgress})::int AS "InProgress",
                count(*) FILTER (WHERE delivery_status = {(int)DeliveryStatus.Sent})::int AS "Sent",
                count(*) FILTER (WHERE delivery_status = {(int)DeliveryStatus.Failed})::int AS "Failed",
                count(*) FILTER (WHERE delivery_status = {(int)DeliveryStatus.Unknown})::int AS "Unknown",
                count(*) FILTER (WHERE delivery_status = {(int)DeliveryStatus.Cancelled})::int AS "Cancelled",
                count(DISTINCT contact_id) AS "PlannedReach",
                count(DISTINCT contact_id) FILTER (WHERE delivery_status = {(int)DeliveryStatus.Sent}) AS "ConfirmedReach"
            FROM deliveries WHERE campaign_id = {campaignId}
            """).SingleAsync(ct);

    private sealed record DeliverySummary(long Total, int Waiting, int InProgress, int Sent, int Failed, int Unknown,
        int Cancelled, long PlannedReach, long ConfirmedReach);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> GetChannelsAsync(Guid id, CancellationToken ct) =>
        await dbContext.CampaignChannels.Where(channel => channel.CampaignId == id)
            .Select(channel => channel.Channel).ToListAsync(ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<(string Channel, string? Operator)>> GetRoutesAsync(Guid id, CancellationToken ct) =>
        await dbContext.CampaignChannels.AsNoTracking()
            .Where(row => row.CampaignId == id)
            .OrderBy(row => row.Channel)
            .Select(row => new ValueTuple<string, string?>(row.Channel, row.Operator))
            .ToArrayAsync(ct);

    /// <inheritdoc/>
    public Task<PageResult<Campaign>> GetPage(int pageNumber, int pageSize, CancellationToken ct) =>
        Pagination.ReadPageAsync(dbContext.Campaigns.AsNoTracking(), campaign => campaign.Id, pageNumber, pageSize, ct);

    /// <inheritdoc/>
    public async Task<bool> CreateWithSnapshotAsync(Campaign campaign, Guid[]? contactIds,
        IReadOnlyList<string> channels, CancellationToken ct,
        IReadOnlyDictionary<string, string>? operators = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.Campaigns.Add(campaign);
        db.CampaignChannels.AddRange(channels.Select(channel => new CampaignChannel(campaign.Id, channel,
            operators?.GetValueOrDefault(channel))));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_campaigns_idempotency_key" })
        {
            throw new CampaignIdempotencyKeyTakenException(exception);
        }

        if (contactIds is null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO campaign_contacts (campaign_id, contact_id)
                SELECT {campaign.Id}, id FROM contacts
                """, ct);
        }
        else
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO campaign_contacts (campaign_id, contact_id)
                SELECT {campaign.Id}, id FROM contacts WHERE id = ANY({contactIds})
                """, ct);
            if (inserted != contactIds.Length)
                return false;
        }

        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    public async Task<Campaign> CreateRetryAsync(Guid parentId, IReadOnlyList<DeliveryStatus> statuses,
        IReadOnlyDictionary<string, string> operators, CancellationToken ct, decimal telegramBudgetStars = 0)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var parent = await db.Campaigns.FromSqlInterpolated($"""
            SELECT * FROM campaigns WHERE id = {parentId} FOR NO KEY UPDATE
            """).AsNoTracking().AsAsyncEnumerable().SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Кампания {parentId} не найдена.");
        if (parent.Status is CampaignStatus.Draft or CampaignStatus.Forming)
            throw new DomainException("Повтор доступен после запуска исходной кампании.");

        var selectedStatuses = statuses.Select(status => (int)status).Distinct().ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT root.id FROM deliveries AS root
            WHERE root.id IN (
                SELECT coalesce(source.root_delivery_id, source.id) FROM deliveries AS source
                WHERE source.campaign_id = {parentId} AND source.delivery_status = ANY({selectedStatuses}))
            ORDER BY root.id FOR NO KEY UPDATE
            """, ct);

        var retry = Campaign.CreateRetry(parent, telegramBudgetStars);
        db.Campaigns.Add(retry);
        await db.SaveChangesAsync(ct);
        var channels = operators.Keys.ToArray();
        var names = channels.Select(channel => operators[channel]).ToArray();
        var now = retry.CreatedAt!.Value;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH eligible AS MATERIALIZED (
                SELECT source.id, source.contact_id, source.channel, source.address_snapshot, root.id AS root_id
                FROM deliveries AS source
                JOIN deliveries AS root ON root.id = coalesce(source.root_delivery_id, source.id)
                WHERE source.campaign_id = {parent.Id} AND source.delivery_status = ANY({selectedStatuses})
                  AND root.delivery_status <> {(int)DeliveryStatus.Sent}
                  AND root.accepted_by_delivery_id IS NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM deliveries AS other
                      WHERE other.root_delivery_id = root.id
                      AND other.delivery_status IN ({(int)DeliveryStatus.Waiting}, {(int)DeliveryStatus.InProgress}))
            ),
            contacts AS (
                INSERT INTO campaign_contacts (campaign_id, contact_id)
                SELECT DISTINCT {retry.Id}, contact_id FROM eligible
                RETURNING contact_id
            ),
            routes AS (
                INSERT INTO campaign_channels (campaign_id, channel, operator)
                SELECT {retry.Id}, chosen.channel, coalesce(replacement.operator, saved.operator)
                FROM (SELECT DISTINCT channel FROM eligible) AS chosen
                JOIN campaign_channels AS saved ON saved.campaign_id = {parent.Id} AND saved.channel = chosen.channel
                LEFT JOIN unnest({channels}, {names}) AS replacement(channel, operator) ON replacement.channel = chosen.channel
                RETURNING channel, operator
            )
            INSERT INTO deliveries (id, campaign_id, contact_id, channel, operator, address_snapshot,
                delivery_status, created_at, updated_at, parent_delivery_id, root_delivery_id)
            SELECT gen_random_uuid(), {retry.Id}, contacts.contact_id, routes.channel, routes.operator,
                eligible.address_snapshot, {(int)DeliveryStatus.Waiting}, {now}, {now}, eligible.id, eligible.root_id
            FROM eligible JOIN contacts ON eligible.contact_id = contacts.contact_id
            JOIN routes ON eligible.channel = routes.channel
            """, ct);
        await transaction.CommitAsync(CancellationToken.None);
        return retry;
    }

    /// <inheritdoc/>
    public async Task<bool> TryUpdateDraftDetailsAsync(Campaign campaign, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(campaign);

        var updated = await dbContext.Campaigns
            .Where(row => row.Id == campaign.Id && row.Status == CampaignStatus.Draft)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Name, campaign.Name)
                .SetProperty(row => row.MessageText, campaign.MessageText)
                .SetProperty(row => row.UpdatedAt, campaign.UpdatedAt), ct);
        return updated == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryUpdateStatusAsync(Campaign campaign, CampaignStatus expectedStatus, CancellationToken ct)
    {
        var updated = await dbContext.Campaigns
            .Where(row => row.Id == campaign.Id && row.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, campaign.Status)
                .SetProperty(row => row.UpdatedAt, campaign.UpdatedAt)
                .SetProperty(row => row.StartedAt, campaign.StartedAt)
                .SetProperty(row => row.ExpiresAt,
                    row => expectedStatus == CampaignStatus.Draft || expectedStatus == CampaignStatus.Paused
                        ? campaign.ExpiresAt : row.ExpiresAt)
                .SetProperty(row => row.CompletedAt, campaign.CompletedAt), ct);
        return updated == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryStartAsync(Campaign campaign, CampaignStatus expectedStatus,
        IReadOnlyList<(string Channel, string Operator)> routes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var externalTransaction = dbContext.Database.CurrentTransaction;
        var transaction = externalTransaction ?? await dbContext.Database.BeginTransactionAsync(ct);
        await using var ownedTransaction = externalTransaction is null ? transaction : null;
        var savepoint = externalTransaction is null ? null : $"campaign_start_{Guid.NewGuid():N}";
        if (savepoint is not null)
            await transaction.CreateSavepointAsync(savepoint, CancellationToken.None);

        var started = false;
        Exception? startError = null;
        try
        {
            // Сначала CAS статуса, как у DeleteIfInactiveAsync: единый порядок блокировок исключает deadlock.
            if (campaign.ParentCampaignId.HasValue && !await CanStartRetryAsync(campaign.Id, ct))
                return false;
            if (!await TryUpdateStatusAsync(campaign, expectedStatus, ct))
                return false;
            foreach (var (channel, operatorName) in routes)
            {
                var pinned = await dbContext.CampaignChannels
                    .Where(row => row.CampaignId == campaign.Id && row.Channel == channel && row.Operator == null)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Operator, operatorName), ct);
                if (pinned != 1)
                    return false;
            }
            ct.ThrowIfCancellationRequested();
            // Доставки без ключа наследуют закреплённый маршрут, включая маршруты, заданные при создании.
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE deliveries AS delivery
                SET operator = route.operator
                FROM campaign_channels AS route
                WHERE delivery.campaign_id = {campaign.Id}
                  AND route.campaign_id = delivery.campaign_id
                  AND route.channel = delivery.channel
                  AND delivery.operator IS NULL
                  AND route.operator IS NOT NULL
                """, ct);
            ct.ThrowIfCancellationRequested();
            if (ownedTransaction is not null)
                await ownedTransaction.CommitAsync(CancellationToken.None);
            started = true;
            return true;
        }
        catch (Exception error)
        {
            startError = error;
            throw;
        }
        finally
        {
            if (savepoint is not null)
            {
                try
                {
                    if (!started)
                        await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                    await transaction.ReleaseSavepointAsync(savepoint, CancellationToken.None);
                }
                catch (Exception cleanupError) when (startError is not null)
                {
                    startError.Data["CampaignStartSavepointCleanupException"] = cleanupError;
                }
            }
        }
    }

    private async Task<bool> CanStartRetryAsync(Guid campaignId, CancellationToken ct)
    {
        var draft = await dbContext.Database.SqlQuery<Guid?>($"""
            SELECT id FROM campaigns WHERE id = {campaignId} AND status = {(int)CampaignStatus.Draft}
            FOR NO KEY UPDATE
            """).AsAsyncEnumerable().SingleOrDefaultAsync(ct);
        if (draft is null)
            return false;

        await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT root.id FROM deliveries AS root
            WHERE root.id IN (SELECT root_delivery_id FROM deliveries WHERE campaign_id = {campaignId})
            ORDER BY root.id FOR NO KEY UPDATE
            """, ct);
        return await dbContext.Database.SqlQuery<bool>($"""
            SELECT (NOT EXISTS (SELECT 1 FROM deliveries WHERE campaign_id = {campaignId})
                OR EXISTS (
                    SELECT 1 FROM deliveries AS child JOIN deliveries AS root ON root.id = child.root_delivery_id
                    WHERE child.campaign_id = {campaignId}
                      AND child.delivery_status IN ({(int)DeliveryStatus.Waiting}, {(int)DeliveryStatus.InProgress})
                      AND root.accepted_by_delivery_id IS NULL)) AS "Value"
            """).AsAsyncEnumerable().SingleAsync(ct);
    }

    /// <inheritdoc/>
    public Task<int> CompleteFinishedCampaignsAsync(CancellationToken ct) =>
        dbContext.Database.SqlQuery<int>($"""
            WITH candidates AS MATERIALIZED (
                SELECT campaign.id, campaign.status, campaign.expires_at, EXISTS (
                    SELECT 1 FROM deliveries delivery
                    WHERE delivery.campaign_id = campaign.id
                      AND delivery.delivery_status IN ({(int)DeliveryStatus.Waiting}, {(int)DeliveryStatus.InProgress})
                ) AS has_pending
                FROM campaigns campaign
                WHERE campaign.status = {(int)CampaignStatus.InProgress}
                   OR (campaign.status = {(int)CampaignStatus.Paused} AND campaign.expires_at <= statement_timestamp())
                   OR (campaign.parent_campaign_id IS NOT NULL
                       AND campaign.status IN ({(int)CampaignStatus.Draft}, {(int)CampaignStatus.Paused})
                       AND EXISTS (SELECT 1 FROM deliveries WHERE campaign_id = campaign.id))
            ),
            updated AS (
                UPDATE campaigns campaign
                SET status = CASE WHEN candidates.has_pending
                        THEN {(int)CampaignStatus.Paused} ELSE {(int)CampaignStatus.Completed} END,
                    completed_at = CASE WHEN candidates.has_pending THEN campaign.completed_at ELSE statement_timestamp() END,
                    updated_at = statement_timestamp()
                FROM candidates
                WHERE campaign.id = candidates.id AND campaign.status = candidates.status
                  AND campaign.expires_at IS NOT DISTINCT FROM candidates.expires_at
                  AND (NOT candidates.has_pending OR (campaign.status = {(int)CampaignStatus.InProgress}
                       AND campaign.expires_at <= statement_timestamp()))
                RETURNING campaign.status
            )
            SELECT count(*)::int AS "Value" FROM updated WHERE status = {(int)CampaignStatus.Completed}
            """).AsAsyncEnumerable().SingleAsync(ct).AsTask();

    public async Task<bool> TryCompleteFinishedRetryAsync(Guid campaignId, CancellationToken ct) =>
        await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE campaigns AS campaign
            SET status = {(int)CampaignStatus.Completed}, completed_at = statement_timestamp(), updated_at = statement_timestamp()
            WHERE campaign.id = {campaignId} AND campaign.parent_campaign_id IS NOT NULL
              AND campaign.status IN ({(int)CampaignStatus.Draft}, {(int)CampaignStatus.Paused})
              AND EXISTS (SELECT 1 FROM deliveries WHERE campaign_id = campaign.id)
              AND NOT EXISTS (
                  SELECT 1 FROM deliveries WHERE campaign_id = campaign.id
                  AND delivery_status IN ({(int)DeliveryStatus.Waiting}, {(int)DeliveryStatus.InProgress}))
            """, ct) == 1;

    /// <inheritdoc/>
    public async Task<CampaignDeleteResult> DeleteIfInactiveAsync(Guid id, CancellationToken ct)
    {
        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(ct) : null;
        var status = await dbContext.Database.SqlQuery<int?>($"""
            SELECT status FROM campaigns WHERE id = {id} FOR UPDATE
            """).AsAsyncEnumerable().SingleOrDefaultAsync(ct);
        if (status is null)
            return CampaignDeleteResult.NotFound;
        if ((CampaignStatus)status.Value is CampaignStatus.InProgress or CampaignStatus.Paused)
            return CampaignDeleteResult.Active;
        if (await dbContext.Campaigns.AnyAsync(campaign => campaign.ParentCampaignId == id, ct))
            return CampaignDeleteResult.HasRetries;

        await dbContext.Campaigns.Where(campaign => campaign.Id == id).ExecuteDeleteAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(CancellationToken.None);
        return CampaignDeleteResult.Deleted;
    }

    /// <inheritdoc/>
    public async Task<bool> TryPublishDraftAsync(Campaign campaign, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        if (!await TryUpdateStatusAsync(campaign, CampaignStatus.Forming, ct))
            return false;

        // После отправки COMMIT нужно дождаться результата независимо от отмены запроса.
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    /// <inheritdoc/>
    public Task DeleteIfFormingAsync(Guid id, CancellationToken ct) => TryCancelFormingAsync(id, ct);

    /// <inheritdoc/>
    public async Task<bool> TryCancelFormingAsync(Guid id, CancellationToken ct) =>
        await dbContext.Campaigns
            .Where(campaign => campaign.Id == id && campaign.Status == CampaignStatus.Forming)
            .ExecuteDeleteAsync(ct) == 1;
}
