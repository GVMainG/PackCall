using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PackCall.Core;
using PackCall.Core.Entities;
using PackCall.Infrastructure.Hosting;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Repositories;

/// <summary>Реализует хранилище доставок в PostgreSQL: захват, возврат и фиксацию результата между воркерами.</summary>
public sealed class DeliveryRepository(
    AppDbContext dbContext, IDbContextFactory<AppDbContext> contextFactory, IOperatorCatalog catalog,
    IChannelOperatorAvailability availability, IOptions<DeliveryRetryOptions> retry) : IDeliveryRepository
{
    /// <inheritdoc/>
    public async Task<int> FormDeliveriesFromSnapshotAsync(Guid campaignId, CancellationToken ct)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        // Кампания должна оставаться в Forming до фиксации доставок.
        var status = await context.Database.SqlQuery<int?>($"""
            SELECT status FROM campaigns WHERE id = {campaignId} FOR NO KEY UPDATE
            """).AsAsyncEnumerable().SingleOrDefaultAsync(ct);
        if (status is null)
            throw new KeyNotFoundException($"Кампания {campaignId} не найдена.");
        if (status != (int)CampaignStatus.Forming)
            throw new InvalidOperationException("Формирование доставок доступно только для кампании в статусе Forming.");

        var inserted = await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO deliveries (id, campaign_id, contact_id, channel, operator, address_snapshot, delivery_status, created_at, updated_at)
            SELECT gen_random_uuid(), selected_contact.campaign_id, selected_contact.contact_id,
                   selected_channel.channel, selected_channel.operator, address.address, {(int)DeliveryStatus.Waiting},
                   statement_timestamp(), statement_timestamp()
            FROM campaign_contacts AS selected_contact
            INNER JOIN contact_channels AS address ON address.contact_id = selected_contact.contact_id
            INNER JOIN campaign_channels AS selected_channel
                ON selected_channel.campaign_id = selected_contact.campaign_id
                AND selected_channel.channel = address.channel
            WHERE selected_contact.campaign_id = {campaignId}
            """, ct);

        await transaction.CommitAsync(ct);
        return inserted;
    }

    /// <inheritdoc/>
    public Task<Delivery?> Get(Guid id, CancellationToken ct) =>
        dbContext.Deliveries.SingleOrDefaultAsync(delivery => delivery.Id == id, ct);

    /// <inheritdoc/>
    public Task<Delivery?> GetFresh(Guid id, CancellationToken ct) =>
        dbContext.Deliveries.AsNoTracking().SingleOrDefaultAsync(delivery => delivery.Id == id, ct);

    /// <inheritdoc/>
    public Task<PageResult<Delivery>> GetPage(Guid campaignId, int pageNumber, int pageSize, CancellationToken ct) =>
        Pagination.ReadPageAsync(dbContext.Deliveries.AsNoTracking().Where(delivery => delivery.CampaignId == campaignId),
            delivery => delivery.Id, pageNumber, pageSize, ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
        int batchSize,
        string workerId,
        TimeSpan lockDuration,
        CancellationToken ct,
        IReadOnlySet<OperatorKey>? allowed = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        if (lockDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lockDuration));

        ct.ThrowIfCancellationRequested();
        var waiting = (int)DeliveryStatus.Waiting;
        var inProgress = (int)DeliveryStatus.InProgress;
        var campaignInProgress = (int)CampaignStatus.InProgress;
        // Явный набор пересекается с включённым каталогом; null означает все включённые пары, пустой набор — запрет.
        var routes = catalog.Routes.Where(route => route.Enabled &&
            (allowed is null || allowed.Contains(new OperatorKey(route.Channel, route.Name)))).ToArray();
        // Legacy NULL доступен только набору с владельцем зарегистрированного канального ключа этого канала.
        var legacyChannels = routes.Select(route => route.Channel).Where(channel =>
                availability.HasOperator(channel)
                && catalog.LegacyOwner(channel) is { } owner
                && availability.IsReady(owner)
                && routes.Any(route => route.Channel == owner.Channel && route.Name == owner.Name))
            .Distinct(StringComparer.Ordinal).ToArray();
        // Параллельные массивы сравнивают пару поэлементно: склеивание channel||'/'||operator давало коллизию (a/b,c)≡(a,b/c).
        var pairChannels = routes.Select(route => route.Channel).ToArray();
        var pairNames = routes.Select(route => route.Name).ToArray();
        if (routes.Length == 0)
            return [];

        // SKIP LOCKED позволяет воркерам брать непересекающиеся пакеты без ожидания чужих блокировок.
        // Срок закрепления отсчитывается после блокировки всего пакета.
        return await dbContext.Deliveries
            .FromSqlInterpolated($$"""
                WITH candidates AS MATERIALIZED (
                    SELECT delivery.id, campaign.expires_at
                    FROM deliveries AS delivery
                    INNER JOIN campaigns AS campaign ON campaign.id = delivery.campaign_id
                    WHERE delivery.delivery_status = {{waiting}}
                      AND campaign.status = {{campaignInProgress}}
                      AND campaign.expires_at > statement_timestamp()
                      AND NOT EXISTS (
                          SELECT 1 FROM deliveries AS root
                          WHERE root.id = delivery.root_delivery_id AND root.accepted_by_delivery_id IS NOT NULL)
                      AND ((delivery.operator IS NULL AND delivery.channel = ANY ({{legacyChannels}}))
                           OR (delivery.operator IS NOT NULL AND EXISTS (
                               SELECT 1 FROM unnest({{pairChannels}}, {{pairNames}}) AS r(channel, name)
                               WHERE r.channel = delivery.channel AND r.name = delivery.operator)))
                      AND delivery.address_snapshot IS NOT NULL
                      AND btrim(delivery.address_snapshot, U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000') <> ''
                      AND (delivery.next_attempt_at IS NULL OR delivery.next_attempt_at <= clock_timestamp())
                      AND NOT EXISTS (
                          SELECT 1 FROM operator_route_quotas AS route
                          JOIN telegram_bot_quotas AS quota ON quota.bot_id = route.quota_id
                          WHERE route.channel = delivery.channel
                            AND (route.operator = delivery.operator OR delivery.operator IS NULL)
                            AND greatest(quota.limited_until, quota.circuit_open_until, quota.probe_expires_at) > statement_timestamp())
                    ORDER BY delivery.id
                    LIMIT {{batchSize}}
                    FOR UPDATE OF delivery SKIP LOCKED
                ),
                lease_time AS MATERIALIZED (
                    SELECT clock_timestamp() AS now FROM (SELECT count(*) FROM candidates) AS locked_batch
                ),
                updated AS (
                    UPDATE deliveries AS delivery
                    SET delivery_status = {{inProgress}},
                        worker_id = {{workerId}},
                        lock_expires_at = lease_time.now + {{lockDuration}},
                        transition_count = delivery.transition_count + 1,
                        updated_at = lease_time.now
                    FROM candidates CROSS JOIN lease_time
                    WHERE delivery.id = candidates.id AND candidates.expires_at > lease_time.now
                    RETURNING delivery.*
                )
                SELECT * FROM updated
                ORDER BY id
                """)
            .AsNoTracking()
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<int?> RegisterAttemptAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, CancellationToken ct, long? subscriptionBotId = null)
    {
        var inProgress = (int)DeliveryStatus.InProgress;
        var campaignInProgress = (int)CampaignStatus.InProgress;
        // Регистрация под FOR UPDATE: номер попытки уникален и последователен, право проверяется до HTTP.
        var registered = await dbContext.Deliveries
            .FromSqlInterpolated($$"""
                WITH active_campaign AS MATERIALIZED (
                    SELECT campaign.id, campaign.expires_at
                    FROM campaigns AS campaign
                    JOIN deliveries AS delivery ON delivery.campaign_id = campaign.id
                    WHERE delivery.id = {{deliveryId}} AND campaign.status = {{campaignInProgress}}
                      AND campaign.expires_at > statement_timestamp()
                    FOR SHARE OF campaign
                ),
                root_state AS MATERIALIZED (
                    SELECT root.id, root.accepted_by_delivery_id
                    FROM active_campaign AS campaign
                    JOIN deliveries AS source ON source.campaign_id = campaign.id AND source.id = {{deliveryId}}
                    JOIN deliveries AS root ON root.id = coalesce(source.root_delivery_id, source.id)
                    FOR NO KEY UPDATE OF root
                ),
                locked AS MATERIALIZED (
                    SELECT delivery.id, delivery.lock_expires_at, campaign.expires_at
                    FROM deliveries AS delivery
                    INNER JOIN active_campaign AS campaign ON campaign.id = delivery.campaign_id
                    INNER JOIN root_state AS root ON root.id = coalesce(delivery.root_delivery_id, delivery.id)
                    WHERE delivery.id = {{deliveryId}} AND delivery.delivery_status = {{inProgress}}
                      AND delivery.worker_id = {{workerId}} AND delivery.lock_expires_at = {{lockExpiresAt}}
                      AND root.accepted_by_delivery_id IS NULL
                      AND ({{subscriptionBotId}}::bigint IS NULL OR EXISTS (
                          SELECT 1 FROM telegram_registration_sessions AS subscription
                          JOIN contact_channels AS address ON address.contact_id = delivery.contact_id
                            AND address.channel = 'telegram' AND address.address = delivery.address_snapshot
                          WHERE subscription.contact_id = delivery.contact_id
                            AND subscription.bot_id = {{subscriptionBotId}}::bigint
                            AND subscription.chat_id::text = delivery.address_snapshot
                            AND subscription.confirmed_at IS NOT NULL
                            AND subscription.unsubscribed_at IS NULL))
                    FOR UPDATE OF delivery
                ),
                decision AS MATERIALIZED (
                    SELECT locked.*, clock_timestamp() AS now FROM locked
                )
                UPDATE deliveries AS delivery
                SET attempt_count = CASE WHEN delivery.attempt_count > delivery.outcome_count
                        THEN delivery.attempt_count ELSE delivery.attempt_count + 1 END,
                    updated_at = decision.now, last_progress_at = decision.now
                FROM decision
                WHERE delivery.id = decision.id AND decision.lock_expires_at > decision.now
                  AND decision.expires_at > decision.now
                RETURNING delivery.*
                """)
            .AsNoTracking()
            .ToListAsync(ct);
        return registered.Count == 0 ? null : registered[0].AttemptCount;
    }

    /// <inheritdoc/>
    public async Task<bool> DeferCapturedAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, TimeSpan retryAfter, CancellationToken ct)
    {
        var updated = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            WITH locked AS MATERIALIZED (
                SELECT id, lock_expires_at FROM deliveries
                WHERE id = {deliveryId} AND delivery_status = {(int)DeliveryStatus.InProgress}
                  AND worker_id = {workerId} AND lock_expires_at = {lockExpiresAt}
                FOR UPDATE
            ), due AS MATERIALIZED (
                SELECT locked.*, clock_timestamp() AS now FROM locked
            )
            UPDATE deliveries SET lock_expires_at = due.now + {retryAfter},
                                  next_attempt_at = due.now + {retryAfter},
                                  outcome_count = outcome_count + 1,
                                  updated_at = due.now, last_progress_at = due.now
            FROM due WHERE deliveries.id = due.id AND due.lock_expires_at > due.now
            """, ct);
        return updated == 1;
    }

    public async Task<Delivery?> RescheduleCapturedAsync(Guid deliveryId, string workerId, DateTime lockExpiresAt,
        TimeSpan retryAfter, bool attempted, CancellationToken ct)
    {
        var rows = await dbContext.Deliveries.FromSqlInterpolated($"""
            WITH locked AS MATERIALIZED (
                SELECT id, lock_expires_at FROM deliveries
                WHERE id = {deliveryId} AND delivery_status = {(int)DeliveryStatus.InProgress}
                  AND worker_id = {workerId} AND lock_expires_at = {lockExpiresAt}
                FOR UPDATE
            ), due AS MATERIALIZED (
                SELECT locked.*, clock_timestamp() AS now FROM locked
            )
            UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.Waiting},
                worker_id = NULL, lock_expires_at = NULL, next_attempt_at = due.now + {retryAfter},
                outcome_count = outcome_count + {Convert.ToInt32(attempted)}, transition_count = transition_count + 1,
                updated_at = due.now, last_progress_at = CASE WHEN {attempted} THEN due.now ELSE last_progress_at END
            FROM due WHERE deliveries.id = due.id AND due.lock_expires_at > due.now
            RETURNING deliveries.*
            """).AsNoTracking().ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Delivery>> ReleaseExpiredLocksAsync(
        CancellationToken ct)
    {
        var waiting = (int)DeliveryStatus.Waiting;
        var inProgress = (int)DeliveryStatus.InProgress;
        var unknown = (int)DeliveryStatus.Unknown;
        var policy = retry.Value;
        var maxUnknown = policy.MaxUnknownOutcomes;
        var firstDelay = policy.BaseDelay(1).TotalSeconds;
        var firstJitter = (policy.MaxDelay(1) - policy.BaseDelay(1)).TotalSeconds;
        var secondDelay = policy.BaseDelay(2).TotalSeconds;
        var secondJitter = (policy.MaxDelay(2) - policy.BaseDelay(2)).TotalSeconds;

        // При восстановлении проверяем срок повторно после блокировки строки.
        // Зарегистрированная попытка без исхода расходует неопределённость; лимит даёт конечный Unknown.
        return await dbContext.Deliveries
            .FromSqlInterpolated($$"""
                WITH locked AS MATERIALIZED (
                    SELECT id, delivery_status, lock_expires_at FROM deliveries
                    WHERE delivery_status = {{inProgress}} AND lock_expires_at <= clock_timestamp()
                    ORDER BY id FOR UPDATE
                ),
                updated AS (
                    UPDATE deliveries AS delivery
                    SET delivery_status = CASE WHEN delivery.attempt_count > delivery.outcome_count
                            AND delivery.unknown_count + 1 >= {{maxUnknown}}
                        THEN {{unknown}} ELSE {{waiting}} END,
                        worker_id = NULL,
                        lock_expires_at = NULL,
                        transition_count = delivery.transition_count + 1,
                        unknown_count = delivery.unknown_count +
                            CASE WHEN delivery.attempt_count > delivery.outcome_count THEN 1 ELSE 0 END,
                        outcome_count = GREATEST(delivery.outcome_count, delivery.attempt_count),
                        last_progress_at = CASE WHEN delivery.attempt_count > delivery.outcome_count
                            THEN clock_timestamp() ELSE delivery.last_progress_at END,
                        completed_at = CASE WHEN delivery.attempt_count > delivery.outcome_count
                                AND delivery.unknown_count + 1 >= {{maxUnknown}}
                            THEN clock_timestamp() ELSE delivery.completed_at END,
                        next_attempt_at = CASE WHEN delivery.attempt_count <= delivery.outcome_count
                                OR delivery.unknown_count + 1 >= {{maxUnknown}}
                            THEN NULL
                            ELSE clock_timestamp() + (CASE WHEN delivery.unknown_count = 0
                                THEN {{firstDelay}} + random() * {{firstJitter}}
                                ELSE {{secondDelay}} + random() * {{secondJitter}} END) * interval '1 second' END,
                        updated_at = clock_timestamp()
                    FROM locked
                    WHERE delivery.id = locked.id AND locked.delivery_status = {{inProgress}}
                      AND locked.lock_expires_at <= clock_timestamp()
                    RETURNING delivery.*
                )
                SELECT * FROM updated
                ORDER BY id
                """)
            .AsNoTracking()
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<Delivery?> TryRecordUncertainRejectionAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, CancellationToken ct)
    {
        var inProgress = (int)DeliveryStatus.InProgress;
        var waiting = (int)DeliveryStatus.Waiting;
        var unknown = (int)DeliveryStatus.Unknown;
        var policy = retry.Value;
        var maxUnknown = policy.MaxUnknownOutcomes;
        var secondDelay = policy.BaseDelay(2).TotalSeconds;
        var secondJitter = (policy.MaxDelay(2) - policy.BaseDelay(2)).TotalSeconds;
        // Отказ не доказывает провал прежней неопределённой попытки: повтор в пределах лимита.
        var updated = await dbContext.Deliveries
            .FromSqlInterpolated($$"""
                WITH locked AS MATERIALIZED (
                    SELECT id, lock_expires_at FROM deliveries WHERE id = {{deliveryId}} FOR UPDATE
                )
                UPDATE deliveries AS delivery
                SET unknown_count = delivery.unknown_count + 1,
                    outcome_count = delivery.outcome_count + 1,
                    transition_count = delivery.transition_count + 1,
                    delivery_status = CASE WHEN delivery.unknown_count + 1 >= {{maxUnknown}}
                        THEN {{unknown}} ELSE {{waiting}} END,
                    completed_at = CASE WHEN delivery.unknown_count + 1 >= {{maxUnknown}}
                        THEN clock_timestamp() ELSE delivery.completed_at END,
                    worker_id = NULL, lock_expires_at = NULL,
                    next_attempt_at = CASE WHEN delivery.unknown_count + 1 >= {{maxUnknown}}
                        THEN NULL
                        ELSE clock_timestamp() + ({{secondDelay}} + random() * {{secondJitter}}) * interval '1 second' END,
                    updated_at = clock_timestamp(), last_progress_at = clock_timestamp()
                FROM locked
                WHERE delivery.id = locked.id AND delivery.delivery_status = {{inProgress}}
                  AND delivery.worker_id = {{workerId}} AND delivery.lock_expires_at = {{lockExpiresAt}}
                  AND locked.lock_expires_at > clock_timestamp()
                RETURNING delivery.*
                """)
            .AsNoTracking()
            .ToListAsync(ct);
        return updated.SingleOrDefault();
    }

    /// <inheritdoc/>
    public async Task<Delivery?> ReleaseCapturedAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, DateTime now, CancellationToken ct)
    {
        var waiting = (int)DeliveryStatus.Waiting;
        var inProgress = (int)DeliveryStatus.InProgress;
        var released = await dbContext.Deliveries
            .FromSqlInterpolated($$"""
                UPDATE deliveries
                SET delivery_status = {{waiting}}, worker_id = NULL, lock_expires_at = NULL,
                    transition_count = transition_count + 1, updated_at = {{now}}
                WHERE id = {{deliveryId}} AND delivery_status = {{inProgress}}
                  AND worker_id = {{workerId}} AND lock_expires_at = {{lockExpiresAt}}
                RETURNING *
                """)
            .AsNoTracking()
            .ToListAsync(ct);
        return released.SingleOrDefault();
    }

    /// <inheritdoc/>
    public async Task<bool> TryCompleteAsync(
        Delivery delivery, string? workerId, DateTime? lockExpiresAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        // Снимок Get() может отслеживаться EF. Отсоединяем до проверок и SQL, чтобы
        // после ошибки или отмены SaveChanges не сохранил отклонённый результат.
        dbContext.Entry(delivery).State = EntityState.Detached;
        ct.ThrowIfCancellationRequested();
        if (delivery.DeliveryStatus is not (DeliveryStatus.Sent or DeliveryStatus.Failed))
            throw new ArgumentException("Ожидается конечный результат доставки.", nameof(delivery));
        if (string.IsNullOrWhiteSpace(workerId) || lockExpiresAt is null)
            return false;

        var inProgress = (int)DeliveryStatus.InProgress;
        var terminal = (int)delivery.DeliveryStatus;
        var sent = (int)DeliveryStatus.Sent;
        var childSucceeded = delivery.RootDeliveryId.HasValue && terminal == sent;
        await using var transaction = childSucceeded && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(ct) : null;
        if (childSucceeded && await LockRootAsync(delivery.Id, ct) is null)
            return false;

        // Срок читается из locked после FOR UPDATE; поле целевой таблицы позволило бы
        // проверить условие до блокировки. clock_timestamp(), в отличие от now(),
        // учитывает время ожидания блокировки.
        var affected = await dbContext.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH locked AS MATERIALIZED (
                SELECT id, lock_expires_at FROM deliveries WHERE id = {{delivery.Id}} FOR UPDATE
            )
            UPDATE deliveries AS delivery
            SET delivery_status = {{terminal}}, updated_at = {{delivery.UpdatedAt}},
                last_progress_at = clock_timestamp(),
                completed_at = {{delivery.CompletedAt}}, worker_id = NULL, lock_expires_at = NULL,
                accepted_by_delivery_id = CASE WHEN delivery.root_delivery_id IS NULL AND {{terminal}} = {{sent}}
                    THEN coalesce(delivery.accepted_by_delivery_id, delivery.id) ELSE delivery.accepted_by_delivery_id END,
                accepted_by_campaign_id = CASE WHEN delivery.root_delivery_id IS NULL AND {{terminal}} = {{sent}}
                    THEN coalesce(delivery.accepted_by_campaign_id, delivery.campaign_id) ELSE delivery.accepted_by_campaign_id END,
                outcome_count = delivery.outcome_count + 1,
                transition_count = delivery.transition_count + 1
            FROM locked
            WHERE delivery.id = locked.id AND delivery.delivery_status = {{inProgress}}
              AND delivery.worker_id = {{workerId}} AND delivery.lock_expires_at = {{lockExpiresAt}}
              AND locked.lock_expires_at > clock_timestamp()
            """, ct);
        if (affected == 1 && childSucceeded)
            await RecordAcceptedRootAsync(delivery.RootDeliveryId!.Value, delivery.Id, delivery.CampaignId, ct);
        if (transaction is not null)
            await transaction.CommitAsync(CancellationToken.None);
        return affected == 1;
    }

    /// <inheritdoc/>
    public Task<bool> HasPendingDeliveriesAsync(Guid campaignId, CancellationToken ct) =>
        dbContext.Deliveries.AnyAsync(
            delivery => delivery.CampaignId == campaignId &&
                (delivery.DeliveryStatus == DeliveryStatus.Waiting ||
                 delivery.DeliveryStatus == DeliveryStatus.InProgress),
            ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DeliveryJournalGap>> GetJournalGapsAsync(Guid campaignId, CancellationToken ct)
    {
        // Пропуск — любое расхождение нумерованных строк с диапазоном 1..transition_count:
        // максимум выявляет последний пропуск, число уникальных номеров — первый и промежуточные.
        // Строки без номера (до введения нумерации) в счётчик переходов не входят.
        var gaps = await dbContext.Database.SqlQuery<DeliveryJournalGap>($"""
            SELECT delivery.id AS "DeliveryId",
                   delivery.transition_count AS "TransitionCount",
                   journal.max_no AS "MaxJournalTransitionNo",
                   delivery.transition_count - coalesce(journal.numbered_count, 0) AS "MissingTransitions"
            FROM deliveries AS delivery
            LEFT JOIN (
                SELECT delivery_id, max(transition_no) AS max_no, count(DISTINCT transition_no) AS numbered_count
                FROM delivery_status_journal
                WHERE transition_no IS NOT NULL
                GROUP BY delivery_id
            ) AS journal ON journal.delivery_id = delivery.id
            WHERE delivery.campaign_id = {campaignId}
              AND (coalesce(journal.max_no, 0) <> delivery.transition_count
                   OR coalesce(journal.numbered_count, 0) <> delivery.transition_count)
            ORDER BY delivery.id
            """).ToListAsync(ct);
        return gaps;
    }

    /// <inheritdoc/>
    public async Task<LateSuccessResult?> TryApplyLateSuccessAsync(Guid deliveryId, int attemptNo, CancellationToken ct)
    {
        var sent = (int)DeliveryStatus.Sent;
        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(ct) : null;
        if (await LockRootAsync(deliveryId, ct) is not { } rootId)
            return null;

        // Поздний успех — единственное исключение из правила закрепления: попытка зарегистрирована, доставка существует.
        var results = await dbContext.Database.SqlQuery<LateSuccessResult>($"""
            WITH locked AS MATERIALIZED (
                SELECT id, delivery_status, attempt_count FROM deliveries WHERE id = {deliveryId} FOR UPDATE
            ),
            updated AS (
                UPDATE deliveries AS delivery
                SET delivery_status = {sent},
                    completed_at = coalesce(delivery.completed_at, clock_timestamp()),
                    worker_id = NULL, lock_expires_at = NULL, next_attempt_at = NULL,
                    outcome_count = GREATEST(delivery.outcome_count, {attemptNo}),
                    accepted_by_delivery_id = CASE WHEN delivery.root_delivery_id IS NULL
                        THEN coalesce(delivery.accepted_by_delivery_id, delivery.id) ELSE delivery.accepted_by_delivery_id END,
                    accepted_by_campaign_id = CASE WHEN delivery.root_delivery_id IS NULL
                        THEN coalesce(delivery.accepted_by_campaign_id, delivery.campaign_id) ELSE delivery.accepted_by_campaign_id END,
                    transition_count = delivery.transition_count + 1,
                    updated_at = clock_timestamp(), last_progress_at = clock_timestamp()
                FROM locked
                WHERE delivery.id = locked.id
                  AND {attemptNo} >= 1 AND {attemptNo} <= locked.attempt_count
                  AND locked.delivery_status <> {sent}
                RETURNING delivery.id, delivery.campaign_id, locked.delivery_status AS previous_status,
                          delivery.transition_count, delivery.updated_at, delivery.completed_at
            )
            SELECT id AS "DeliveryId", campaign_id AS "CampaignId", previous_status AS "PreviousStatus",
                   transition_count AS "TransitionCount", updated_at AS "UpdatedAt", completed_at AS "CompletedAt"
            FROM updated
            """).ToListAsync(ct);
        var result = results.SingleOrDefault();
        if (result is not null && rootId != deliveryId)
            await RecordAcceptedRootAsync(rootId, deliveryId, result.CampaignId, ct);
        if (transaction is not null)
            await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    private Task<Guid?> LockRootAsync(Guid deliveryId, CancellationToken ct) =>
        dbContext.Database.SqlQuery<Guid?>($"""
            SELECT root.id
            FROM deliveries AS source
            JOIN deliveries AS root ON root.id = coalesce(source.root_delivery_id, source.id)
            WHERE source.id = {deliveryId} FOR NO KEY UPDATE OF root
            """).AsAsyncEnumerable().SingleOrDefaultAsync(ct).AsTask();

    private Task<int> RecordAcceptedRootAsync(Guid rootId, Guid deliveryId, Guid campaignId, CancellationToken ct) =>
        dbContext.Deliveries.Where(delivery => delivery.Id == rootId && delivery.AcceptedByDeliveryId == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(delivery => delivery.AcceptedByDeliveryId, deliveryId)
                .SetProperty(delivery => delivery.AcceptedByCampaignId, campaignId), ct);

    public async Task<IReadOnlyList<RetryCancellation>> CancelSupersededRetriesAsync(Guid? rootId, CancellationToken ct) =>
        await dbContext.Database.SqlQuery<RetryCancellation>($"""
            WITH ready AS MATERIALIZED (
                SELECT child.id, child.delivery_status, root.accepted_by_delivery_id, root.accepted_by_campaign_id
                FROM deliveries AS child JOIN deliveries AS root ON root.id = child.root_delivery_id
                WHERE ({rootId}::uuid IS NULL OR root.id = {rootId})
                  AND root.accepted_by_delivery_id IS NOT NULL
                  AND child.delivery_status IN ({(int)DeliveryStatus.Waiting}, {(int)DeliveryStatus.InProgress})
                  AND child.attempt_count = child.outcome_count
                ORDER BY child.id FOR UPDATE OF child SKIP LOCKED
            ), cancelled AS (
                UPDATE deliveries AS child
                SET delivery_status = CASE WHEN child.unknown_count = 0
                        THEN {(int)DeliveryStatus.Cancelled} ELSE {(int)DeliveryStatus.Unknown} END,
                    worker_id = NULL, lock_expires_at = NULL, next_attempt_at = NULL,
                    updated_at = statement_timestamp(), completed_at = statement_timestamp(),
                    cancelled_by_delivery_id = ready.accepted_by_delivery_id,
                    cancelled_by_campaign_id = ready.accepted_by_campaign_id,
                    transition_count = child.transition_count + 1
                FROM ready WHERE child.id = ready.id
                RETURNING child.campaign_id, child.id, ready.delivery_status AS previous_status, child.delivery_status,
                    child.cancelled_by_delivery_id, child.completed_at, child.transition_count, child.attempt_count
            )
            SELECT campaign_id AS "CampaignId", id AS "DeliveryId", previous_status AS "PreviousStatus",
                delivery_status AS "Status", cancelled_by_delivery_id AS "ConfirmedByDeliveryId",
                completed_at AS "CompletedAt", transition_count AS "TransitionNo", attempt_count AS "AttemptNo"
            FROM cancelled
            """).ToListAsync(ct);
}
