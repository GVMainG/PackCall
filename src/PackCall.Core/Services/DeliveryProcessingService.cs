using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;

namespace PackCall.Core.Services;

/// <summary>
/// Сценарий обработки доставок: атомарный захват пакета, передача сообщения
/// оператору канала, фиксация результата, возврат истёкших закреплений
/// и завершение кампании.
/// </summary>
public sealed class DeliveryProcessingService : IDeliveryProcessingService
{
    private readonly IDeliveryRepository _deliveryRepository;
    private readonly ICampaignRepository _campaignRepository;
    private readonly Func<string, string?, IMessageSender?> _resolveSender;
    private readonly IDeliveryStatusJournal _journal;
    private readonly TimeProvider _time;
    private readonly TimeSpan _persistRetryTimeout;

    public DeliveryProcessingService(
        IDeliveryRepository deliveryRepository,
        ICampaignRepository campaignRepository,
        Func<string, string?, IMessageSender?> resolveSender,
        IDeliveryStatusJournal journal,
        TimeProvider? timeProvider = null,
        TimeSpan? persistRetryTimeout = null)
    {
        _deliveryRepository = deliveryRepository;
        _campaignRepository = campaignRepository;
        _resolveSender = resolveSender;
        _journal = journal;
        _time = timeProvider ?? TimeProvider.System;
        _persistRetryTimeout = persistRetryTimeout ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Атомарно захватывает не более <paramref name="batchSize"/> доставок со статусом
    /// "Ожидает" и закрепляет их за воркером на <paramref name="lockDuration"/>.
    /// </summary>
    /// <returns>Только успешно захваченные доставки.</returns>
    public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
        int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
        IReadOnlySet<OperatorKey>? allowed = null)
    {
        PerformanceMetrics.Count(Event.CaptureCalls);
        return MeasuredOperation.Run(Operation.CaptureTotal,
            () => CaptureCoreAsync(batchSize, workerId, lockDuration, ct, allowed), time: _time);
    }

    /// <summary>Захватывает пакет доставок, проверяя параметры, и записывает захват в журнал.</summary>
    private async Task<IReadOnlyList<Delivery>> CaptureCoreAsync(
        int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct, IReadOnlySet<OperatorKey>? allowed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        if (lockDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lockDuration), "Срок закрепления должен быть положительным.");

        ct.ThrowIfCancellationRequested();

        var captured = await MeasuredOperation.Run(Operation.CaptureStorage,
            () => _deliveryRepository.CaptureBatchAsync(batchSize, workerId, lockDuration, ct, allowed), time: _time);
        CaptureTiming.Record(captured, _time);
        PerformanceMetrics.Count(Event.CaptureRows, value: captured.Count);
        if (captured.Count == 0) PerformanceMetrics.Count(Event.CaptureEmpty);

        ct.ThrowIfCancellationRequested();

        // Захват пишет фактические переходы всего пакета одной записью журнала.
        var entries = captured.Select(delivery => new StatusChangeEntry(
            delivery.CampaignId,
            delivery.Id,
            DeliveryStatus.Waiting,
            DeliveryStatus.InProgress,
            workerId,
            delivery.UpdatedAt,
            OperatorResult: null,
            TransitionNo: delivery.TransitionCount,
            AttemptNo: null)).ToArray();
        await AppendBatchMeasuredAsync(entries, ct, Purpose.Capture);

        return captured;
    }

    /// <summary>
    /// Обрабатывает одну захваченную доставку: передаёт сообщение оператору канала,
    /// фиксирует ответ и проверяет завершение кампании.
    /// </summary>
    public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default,
        Func<bool>? canStart = null)
    {
        var outcome = Outcome.TerminalPathComplete;
        var applied = false;
        CancellationTokenSource? persistDeadline = null;
        PerformanceMetrics.Count(Event.ServiceStarted);
        try
        {
            ArgumentNullException.ThrowIfNull(delivery);
            if (delivery.DeliveryStatus != DeliveryStatus.InProgress)
                throw new DomainException(
                    $"Обрабатывать можно только доставку в статусе \"Отправляется\". Текущий статус: {delivery.DeliveryStatus}.");

            ct.ThrowIfCancellationRequested();

            var previousStatus = delivery.DeliveryStatus;
            // Сохраняем владельца и срок захвата: терминальный переход очистит оба поля.
            var workerId = delivery.WorkerId;
            var lockExpiresAt = delivery.LockExpiresAt;
            var campaignId = delivery.CampaignId;
            var campaign = await _campaignRepository.GetAsync(campaignId, ct)
                ?? throw new KeyNotFoundException($"Кампания {campaignId} не найдена.");
            if (campaign.Status == CampaignStatus.Paused)
            {
                // На паузе возвращаем доставку в очередь, если владелец и срок захвата ещё совпадают.
                outcome = Outcome.PausedNoRelease;
                if (workerId is null || lockExpiresAt is not { } expiresAt)
                    return;

                var releasedAt = DateTime.UtcNow;
                if (await _deliveryRepository.ReleaseCapturedAsync(
                        delivery.Id, workerId, expiresAt, releasedAt, ct) is not { } released)
                    return;

                outcome = Outcome.PausedRelease;
                await AppendMeasuredAsync(new StatusChangeEntry(
                    delivery.CampaignId, delivery.Id, DeliveryStatus.InProgress, DeliveryStatus.Waiting,
                    workerId, releasedAt, OperatorResult: null,
                    TransitionNo: released.TransitionCount, AttemptNo: AttemptOrNull(released.AttemptCount)), ct, Purpose.Pause);
                return;
            }
            if (campaign.Status != CampaignStatus.InProgress)
                throw new DomainException("Обрабатывать доставки можно только у запущенной кампании.");

            if (string.IsNullOrWhiteSpace(delivery.AddressSnapshot))
                throw new DomainException("Доставка не имеет снимка адреса; отправка запрещена.");
            // INV-2: закреплённая пара резолвится без fallback на канальный ключ; legacy NULL — по каналу.
            var sender = _resolveSender(delivery.Channel, delivery.Operator)
                ?? throw new ChannelOperatorUnavailableException(delivery.Channel);
            var request = new SendRequest(
                delivery.Id,
                delivery.CampaignId,
                delivery.ContactId,
                delivery.Channel,
                delivery.AddressSnapshot,
                campaign.MessageText);

            // Регистрация попытки — граница права на вызов: без подтверждённого закрепления HTTP запрещён.
            if (workerId is null || lockExpiresAt is not { } leaseExpiry)
            {
                outcome = Outcome.StaleResult;
                return;
            }
            var attemptNo = 0;
            async Task<bool> RegisterAttemptAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (canStart?.Invoke() == false ||
                    await _deliveryRepository.RegisterAttemptAsync(delivery.Id, workerId, leaseExpiry, token,
                        (sender as ISubscriptionAwareSender)?.SubscriptionBotId) is not { } number)
                    return false;

                attemptNo = number;
                delivery.RegisterAttempt(number);
                return true;
            }

            var controlled = sender as IQuotaControlledSender;
            if (controlled is null && !await RegisterAttemptAsync(ct))
            {
                outcome = Outcome.StaleResult;
                return;
            }

            ct.ThrowIfCancellationRequested();
            var result = await MeasuredOperation.Run(Operation.OperatorCall,
                async () => controlled is null ? await sender.SendAsync(request, ct)
                    : await controlled.SendWhenAdmittedAsync(request, RegisterAttemptAsync, ct),
                value => value is null ? Outcome.StaleResult : value.RetryAfter.HasValue ? Outcome.Deferred
                    : value.IsSuccess ? Outcome.Accepted : Outcome.Rejected,
                Event.OperatorFinished, time: _time);
            if (result is null)
            {
                outcome = Outcome.StaleResult;
                return;
            }

            // Провайдер уже ответил: результат сохраняется в пределах срока записи даже при отмене закрепления.
            persistDeadline = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
            persistDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            var persistCt = persistDeadline.Token;

            if (result.RetryAfter is { } retryAfter)
            {
                if (result.ReleaseCapture)
                {
                    var rescheduled = await _deliveryRepository.RescheduleCapturedAsync(
                        delivery.Id, workerId, leaseExpiry, retryAfter, attemptNo > 0, persistCt);
                    outcome = rescheduled is null ? Outcome.StaleResult : Outcome.Deferred;
                    if (rescheduled is not null)
                    {
                        await AppendMeasuredAsync(new StatusChangeEntry(delivery.CampaignId, delivery.Id, previousStatus,
                            DeliveryStatus.Waiting, workerId, rescheduled.UpdatedAt, "TelegramDeferred",
                            rescheduled.TransitionCount, AttemptOrNull(attemptNo)), persistCt, Purpose.Recovery);
                        if (delivery.RootDeliveryId is { } rescheduledRoot)
                            await CancelSupersededRetriesAsync(rescheduledRoot, persistCt);
                    }
                    return;
                }
                // Провайдер уже ответил. Сохраняем срок повтора даже при штатной остановке воркера.
                var deferred = workerId is not null && lockExpiresAt is { } expiresAt
                    && await _deliveryRepository.DeferCapturedAsync(delivery.Id, workerId, expiresAt, retryAfter, persistDeadline.Token);
                outcome = deferred ? Outcome.Deferred : Outcome.StaleResult;
                if (deferred && delivery.RootDeliveryId is { } deferredRoot)
                    await CancelSupersededRetriesAsync(deferredRoot, persistCt);
                return;
            }

            var now = DateTime.UtcNow;
            if (!result.IsSuccess && delivery.UnknownCount > 0)
            {
                // Отказ не доказывает провал прежней неопределённой попытки: повтор в пределах лимита.
                var continued = await MeasuredOperation.Run(Operation.ResultPersist,
                    () => _deliveryRepository.TryRecordUncertainRejectionAsync(delivery.Id, workerId, leaseExpiry, persistCt),
                    value => value is not null ? Outcome.Applied : Outcome.NotApplied, Event.ResultFinished, time: _time);
                if (continued is null)
                {
                    outcome = Outcome.StaleResult;
                    return;
                }
                var exhausted = continued.DeliveryStatus == DeliveryStatus.Unknown;
                outcome = exhausted ? Outcome.TerminalPathComplete : Outcome.Deferred;
                if (exhausted)
                {
                    applied = true;
                    PerformanceMetrics.Count(Event.TerminalApplied, Outcome.Unknown);
                }
                persistCt.ThrowIfCancellationRequested();
                await AppendMeasuredAsync(new StatusChangeEntry(
                    delivery.CampaignId, delivery.Id, previousStatus, continued.DeliveryStatus,
                    workerId, continued.UpdatedAt, OperatorResult: result.Error,
                    TransitionNo: continued.TransitionCount, AttemptNo: AttemptOrNull(continued.AttemptCount)), persistCt,
                    exhausted ? Purpose.Terminal : Purpose.Recovery);
                if (delivery.RootDeliveryId is { } declinedRoot)
                    await CancelSupersededRetriesAsync(declinedRoot, persistCt);
                await CompleteCampaignIfFinishedAsync(delivery.CampaignId, persistCt);
                return;
            }
            if (result.IsSuccess)
                delivery.StatusFromInProgressToSent(now);
            else
                delivery.StatusFromInProgressToFailed(now);

            // Пока оператор отвечал, закрепление могло истечь и перейти к другому обработчику.
            bool persisted;
            try
            {
                persisted = await MeasuredOperation.Run(Operation.ResultPersist,
                    () => _deliveryRepository.TryCompleteAsync(delivery, workerId, lockExpiresAt, persistCt),
                    value => value ? Outcome.Applied : Outcome.NotApplied, Event.ResultFinished, time: _time);
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                persistDeadline?.IsCancellationRequested == true && !shutdownCt.IsCancellationRequested)
            {
                // Неясный результат фиксации: перечитать состояние и повторить запись подтверждения из памяти без нового HTTP.
                // Повтор ограничен собственным сроком и остановкой процесса, а не окном одной записи:
                // краткий отказ БД не прерывает штатное сохранение подтверждения.
                persisted = await RetryPersistFromMemoryAsync(delivery, workerId, leaseExpiry, shutdownCt);
                // Журнал, поздний успех и сверка кампании после повтора получают новое окно записи.
                var retryWindow = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
                retryWindow.CancelAfter(TimeSpan.FromSeconds(5));
                persistDeadline.Dispose();
                persistDeadline = retryWindow;
                persistCt = retryWindow.Token;
            }
            if (!persisted)
            {
                // Проверенный поздний успех зарегистрированной попытки — исключение из правила закрепления.
                if (IsVerifiedLateSuccess(delivery, result) &&
                    await _deliveryRepository.TryApplyLateSuccessAsync(delivery.Id, attemptNo, persistCt) is { } late)
                {
                    applied = true;
                    PerformanceMetrics.Count(Event.TerminalApplied, Outcome.Sent);
                    persistCt.ThrowIfCancellationRequested();
                    await AppendMeasuredAsync(new StatusChangeEntry(
                        late.CampaignId, late.DeliveryId, late.PreviousStatus, DeliveryStatus.Sent,
                        workerId, late.UpdatedAt, OperatorResult: result.Error ?? "AcceptedByProvider",
                        TransitionNo: late.TransitionCount, AttemptNo: attemptNo), persistCt, Purpose.Terminal);
                    await CancelSupersededRetriesAsync(delivery.RootDeliveryId ?? delivery.Id, persistCt);
                    await CompleteCampaignIfFinishedAsync(late.CampaignId, persistCt);
                    return;
                }
                outcome = Outcome.StaleResult;
                return;
            }
            applied = true;
            PerformanceMetrics.Count(Event.TerminalApplied,
                delivery.DeliveryStatus == DeliveryStatus.Sent ? Outcome.Sent : Outcome.Failed);

            persistCt.ThrowIfCancellationRequested();

            await AppendMeasuredAsync(new StatusChangeEntry(
                delivery.CampaignId,
                delivery.Id,
                previousStatus,
                delivery.DeliveryStatus,
                workerId,
                now,
                OperatorResult: result.Error ?? "AcceptedByProvider",
                TransitionNo: delivery.TransitionCount, AttemptNo: AttemptOrNull(delivery.AttemptCount)), persistCt, Purpose.Terminal);

            await CompleteCampaignIfFinishedAsync(delivery.CampaignId, persistCt);
        }
        catch (Exception exception)
        {
            outcome = exception is OperationCanceledException ? Outcome.Cancelled : Outcome.Error;
            throw;
        }
        finally
        {
            persistDeadline?.Dispose();
            if (ProcessingObservation.Current is { } observation) observation.Outcome = outcome;
            PerformanceMetrics.Count(Event.ProcessingFinished, outcome);
            if (applied && outcome is Outcome.Cancelled or Outcome.Error)
                PerformanceMetrics.Count(Event.AfterTerminalApplied, outcome);
        }
    }

    /// <summary>
    /// Возвращает доставки с истёкшим сроком закрепления из "Отправляется" в "Ожидает".
    /// Завершает активные кампании, в которых больше нет незавершённых доставок.
    /// </summary>
    /// <returns>Количество возвращённых доставок.</returns>
    public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct)
    {
        PerformanceMetrics.Count(Event.RecoveryCalls);
        return MeasuredOperation.Run(Operation.RecoveryTotal, () => ReleaseExpiredCoreAsync(ct), time: _time);
    }

    /// <summary>Возвращает истёкшие закрепления в очередь, записывает возврат в журнал и завершает кампании.</summary>
    private async Task<int> ReleaseExpiredCoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var released = await MeasuredOperation.Run(Operation.RecoveryStorage,
            () => _deliveryRepository.ReleaseExpiredLocksAsync(ct), time: _time);
        PerformanceMetrics.Count(Event.RecoveryRows, value: released.Count);

        ct.ThrowIfCancellationRequested();

        foreach (var delivery in released)
            if (delivery.DeliveryStatus == DeliveryStatus.Unknown)
                PerformanceMetrics.Count(Event.TerminalApplied, Outcome.Unknown);
        // Восстановление пишет фактические переходы всего пакета одной записью журнала.
        var entries = released.Select(delivery => new StatusChangeEntry(
            delivery.CampaignId,
            delivery.Id,
            DeliveryStatus.InProgress,
            delivery.DeliveryStatus,
            delivery.WorkerId,
            delivery.UpdatedAt,
            OperatorResult: null,
            TransitionNo: delivery.TransitionCount,
            AttemptNo: AttemptOrNull(delivery.AttemptCount))).ToArray();
        await AppendBatchMeasuredAsync(entries, ct, Purpose.Recovery);
        await CancelSupersededRetriesAsync(null, ct);

        var completed = await _campaignRepository.CompleteFinishedCampaignsAsync(ct);
        if (completed > 0)
            PerformanceMetrics.Count(Event.CampaignCompleted, value: completed);

        return released.Count;
    }

    private async Task CancelSupersededRetriesAsync(Guid? rootId, CancellationToken ct)
    {
        var changes = await _deliveryRepository.CancelSupersededRetriesAsync(rootId, ct);
        if (changes.Count == 0)
            return;

        var entries = changes.Select(change => new StatusChangeEntry(
            change.CampaignId, change.DeliveryId, change.PreviousStatus, change.Status, null, change.CompletedAt,
            $"AcceptedInChain:{change.ConfirmedByDeliveryId}", change.TransitionNo, AttemptOrNull(change.AttemptNo))).ToArray();
        await AppendBatchMeasuredAsync(entries, ct, Purpose.Recovery);
        if (rootId.HasValue)
            foreach (var campaignId in changes.Select(change => change.CampaignId).Distinct())
                await CompleteCampaignIfFinishedAsync(campaignId, ct);
    }

    /// <summary>
    /// Переводит кампанию в "Завершена", если все её доставки получили конечный статус.
    /// </summary>
    /// <returns><see langword="true"/>, если кампания завершена этим вызовом.</returns>
    public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct)
    {
        PerformanceMetrics.Count(Event.CampaignChecks);
        return MeasuredOperation.Run(Operation.CampaignCheck, () => CompleteCampaignCoreAsync(campaignId, ct), time: _time);
    }

    /// <summary>Завершает запущенную кампанию без незавершённых доставок и возвращает признак завершения.</summary>
    private async Task<bool> CompleteCampaignCoreAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var campaign = await _campaignRepository.GetAsync(campaignId, ct);
        if (campaign is null)
            return false;
        if (campaign.Status != CampaignStatus.InProgress)
        {
            if (campaign.ParentCampaignId is null || campaign.Status is not (CampaignStatus.Draft or CampaignStatus.Paused))
                return false;
            var completed = await _campaignRepository.TryCompleteFinishedRetryAsync(campaign.Id, ct);
            if (completed) PerformanceMetrics.Count(Event.CampaignCompleted);
            return completed;
        }

        ct.ThrowIfCancellationRequested();
        if (await _deliveryRepository.HasPendingDeliveriesAsync(campaignId, ct))
            return false;

        ct.ThrowIfCancellationRequested();

        campaign.StatusFromInProgressToCompleted(DateTime.UtcNow);
        var applied = await MeasuredOperation.Run(Operation.CampaignPersist,
            () => _campaignRepository.TryUpdateStatusAsync(campaign, CampaignStatus.InProgress, ct),
            value => value ? Outcome.Applied : Outcome.NotApplied, time: _time);
        if (applied) PerformanceMetrics.Count(Event.CampaignCompleted);
        return applied;
    }

    /// <summary>Номер попытки для журнала: до регистрации попытка не выделена.</summary>
    private static int? AttemptOrNull(int attemptCount) => attemptCount == 0 ? null : attemptCount;

    /// <summary>
    /// Проверяет право на позднюю запись: подтверждённый успех, для Telegram — числовой чат и положительный message_id.
    /// </summary>
    private static bool IsVerifiedLateSuccess(Delivery delivery, SendResult result)
    {
        if (!result.IsSuccess)
            return false;
        if (delivery.Channel != ContactChannel.Telegram)
            return true;
        return result.Confirmation is { MessageId: > 0 } confirmation &&
            long.TryParse(delivery.AddressSnapshot, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var chatId) &&
            confirmation.ChatId == chatId;
    }

    /// <summary>
    /// Повторяет сохранение доступного подтверждения из памяти в пределах срока:
    /// перечитывание отличает уже применённый коммит от потери закрепления.
    /// </summary>
    private async Task<bool> RetryPersistFromMemoryAsync(
        Delivery delivery, string workerId, DateTime lockExpiresAt, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + _persistRetryTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            // Окно одного вызова БД не заменяет общий срок повтора и не означает остановку Worker.
            using var callWindow = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callWindow.CancelAfter(TimeSpan.FromSeconds(5));
            Delivery? current;
            try
            {
                current = await _deliveryRepository.GetFresh(delivery.Id, callWindow.Token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                callWindow.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (_time.GetUtcNow() >= deadline)
                    throw;
                continue;
            }
            if (current is null)
                return false;
            // Потерянный ответ мог скрывать успешный коммит: совпадение статуса и времени фиксирует его без повторной записи.
            if (current.DeliveryStatus == delivery.DeliveryStatus && current.CompletedAt is { } storedCompletedAt &&
                delivery.CompletedAt is { } expectedCompletedAt &&
                Math.Abs((storedCompletedAt - expectedCompletedAt).TotalMilliseconds) < 1)
                return true;
            if (current.DeliveryStatus != DeliveryStatus.InProgress ||
                current.WorkerId != workerId || current.LockExpiresAt != lockExpiresAt)
                return false;
            try
            {
                return await MeasuredOperation.Run(Operation.ResultPersist,
                    () => _deliveryRepository.TryCompleteAsync(delivery, workerId, lockExpiresAt, callWindow.Token),
                    value => value ? Outcome.Applied : Outcome.NotApplied, Event.ResultFinished, time: _time);
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                callWindow.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (_time.GetUtcNow() >= deadline)
                    throw;
            }
        }
    }

    /// <summary>Добавляет запись в журнал с замером длительности операции.</summary>
    private async Task AppendMeasuredAsync(StatusChangeEntry entry, CancellationToken ct, Purpose purpose)
    {
        try
        {
            await MeasuredOperation.Run(Operation.JournalAppend, () => _journal.AppendAsync(entry, ct),
                Event.JournalFinished, purpose, _time);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Журнал независим от рассылки: ошибка видна в метриках и не отменяет сохранённый результат.
        }
    }

    /// <summary>Дописывает пакет переходов с замером длительности операции.</summary>
    private async Task AppendBatchMeasuredAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct, Purpose purpose)
    {
        if (entries.Count == 0)
            return;
        try
        {
            await MeasuredOperation.Run(Operation.JournalAppend, () => _journal.AppendBatchAsync(entries, ct),
                Event.JournalFinished, purpose, _time);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Журнал независим от рассылки: ошибка видна в метриках и не останавливает обработку.
        }
    }
}
