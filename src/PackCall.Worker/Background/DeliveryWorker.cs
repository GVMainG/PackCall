using System.Collections.Frozen;
using PackCall.Core.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using ILogger = Serilog.ILogger;

namespace PackCall.Worker.Background;

/// <summary>Обрабатывает доставки, отдельно возвращает просроченные закрепления и сверяет завершённость кампаний.</summary>
public sealed class DeliveryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DeliveryWorkerOptions _options;
    private readonly ILogger _logger;
    private readonly string _workerId;
    private readonly TimeProvider _timeProvider;
    private readonly IChannelOperatorAvailability? _operators;
    private readonly IOperatorCatalog? _catalog;
    private readonly DbAvailabilityGate _gate;
    private readonly PackCallEnvironment _environment;
    private readonly CancellationTokenSource _drainCts = new();
    private readonly CancellationTokenSource _callsCts = new();
    private readonly List<Task> _loops = [];
    private LanePlan? _lanePlan;

    public DeliveryWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<DeliveryWorkerOptions> options,
        ILogger logger, WorkerIdentity? identity = null, TimeProvider? timeProvider = null,
        IChannelOperatorAvailability? operators = null, IOperatorCatalog? catalog = null,
        DbAvailabilityGate? gate = null, PackCallEnvironment environment = PackCallEnvironment.Test)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger.ForContext<DeliveryWorker>();

        if (!_options.IsValid())
            throw new OptionsValidationException(DeliveryWorkerOptions.SectionName,
                typeof(DeliveryWorkerOptions),
                ["Параметры DeliveryWorker некорректны: Parallelism 1..64, BatchSize не менее 1, LockDuration не менее 10 секунд, " +
                 "все интервалы положительны, LockDuration + RecoveryInterval не более 2 минут."]);

        _workerId = identity?.Id ?? WorkerIdentity.CreateId();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _operators = operators;
        _catalog = catalog;
        _gate = gate ?? new DbAvailabilityGate();
        _environment = environment;
    }

    /// <summary>Запускает циклы обработки доставок по группам маршрутов и отдельный цикл восстановления.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.Information("Фоновый обработчик доставок запущен. WorkerId={WorkerId}, Parallelism={Parallelism}, BatchSize={BatchSize}",
            _workerId, _options.Parallelism, _options.BatchSize);

        // Восстановление идёт отдельно, чтобы возврат просроченных доставок не ждал конца отправки пакета.
        GetLaneGroups();
        var processing = Enumerable.Range(0, _options.Parallelism).Select(lane => RunLoopAsync(lane, stoppingToken));
        _loops.AddRange(processing
            .Append(RunLoopAsync(processingLane: null, stoppingToken))
            .Append(RunProbeAsync(stoppingToken)));
        await Task.WhenAll(_loops);
    }

    /// <summary>
    /// Штатная остановка: новые попытки прекращаются, начатые вызовы получают общий срок,
    /// затем запись результатов — свой срок без продления закреплений.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _drainCts.Cancel();
        try
        {
            await Task.WhenAll(_loops).WaitAsync(_options.ShutdownCallTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            // Общий срок вызовов истёк: прерываем оставшиеся вызовы и даём срок на запись.
            _callsCts.Cancel();
            try
            {
                await Task.WhenAll(_loops).WaitAsync(_options.ShutdownWriteTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await base.StopAsync(cancellationToken);
        }
    }

    /// <summary>Освобождает источники отмены остановки.</summary>
    public override void Dispose()
    {
        _drainCts.Dispose();
        _callsCts.Dispose();
        base.Dispose();
    }

    /// <summary>Строит группы маршрутов по циклам обработки с учётом готовности и изоляции пар.</summary>
    private sealed record LanePlan(IReadOnlySet<OperatorKey> Ready, IReadOnlyList<IReadOnlySet<OperatorKey>?>[] Groups);

    private IReadOnlyList<IReadOnlySet<OperatorKey>?>[] GetLaneGroups()
    {
        var current = Volatile.Read(ref _lanePlan);
        if (current is not null && (_catalog is null || _catalog.Routes.All(route =>
            !route.Enabled || (_operators?.IsReady(new(route.Channel, route.Name)) == true) ==
            current.Ready.Contains(new(route.Channel, route.Name)))))
            return current.Groups;

        var ready = _catalog?.Routes.Where(route => route.Enabled)
            .Select(route => new OperatorKey(route.Channel, route.Name))
            .Where(key => _operators?.IsReady(key) == true).ToFrozenSet()
            ?? Array.Empty<OperatorKey>().ToFrozenSet();
        var plan = new LanePlan(ready, BuildLaneGroups(ready));
        Volatile.Write(ref _lanePlan, plan);
        return plan.Groups;
    }

    private IReadOnlyList<IReadOnlySet<OperatorKey>?>[] BuildLaneGroups(IReadOnlySet<OperatorKey> ready)
    {
        var parallelism = _options.Parallelism;
        // Без каталога и доступности сохраняется legacy-режим: null означает все включённые пары.
        // Доступность без каталога не позволяет проверить готовность и изоляцию пар — запуск отклоняется.
        if (_catalog is null)
        {
            if (_operators is not null)
                throw new InvalidOperationException(
                    "IOperatorCatalog is required when IChannelOperatorAvailability is provided.");
            return Enumerable.Range(0, parallelism)
                .Select(_ => (IReadOnlyList<IReadOnlySet<OperatorKey>?>)[null]).ToArray();
        }

        var enabled = _catalog.Routes.Where(route => route.Enabled)
            .Select(route => (Key: new OperatorKey(route.Channel, route.Name), route.RequiresIsolation))
            .Where(route => ready.Contains(route.Key))
            .GroupBy(route => route.Key)
            .Select(group => (group.Key, RequiresIsolation: group.Any(route => route.RequiresIsolation)))
            .ToArray();
        var shared = enabled.Where(route => !route.RequiresIsolation).Select(route => route.Key).ToFrozenSet();
        var isolated = enabled.Where(route => route.RequiresIsolation).Select(route => route.Key)
            .OrderBy(key => key.Channel, StringComparer.Ordinal)
            .ThenBy(key => key.Name, StringComparer.Ordinal).ToArray();
        var empty = Array.Empty<OperatorKey>().ToFrozenSet();
        if (parallelism == 1)
            return [[shared.Concat(isolated).ToFrozenSet()]];

        var lanes = Enumerable.Range(0, parallelism)
            .Select(_ => new List<IReadOnlySet<OperatorKey>?>()).ToArray();
        if (shared.Count > 0)
        {
            // Общий набор сохраняет хотя бы последний цикл; остальные циклы при нехватке делят изолированные группы по модулю.
            var isolatedLanes = parallelism - 1;
            for (var lane = 0; lane < isolatedLanes; lane++)
            {
                if (isolated.Length >= isolatedLanes)
                {
                    for (var index = lane; index < isolated.Length; index += isolatedLanes)
                        lanes[lane].Add(Singleton(isolated[index]));
                }
                else if (lane < isolated.Length)
                    lanes[lane].Add(Singleton(isolated[lane]));
                else
                    lanes[lane].Add(shared);
            }
            lanes[parallelism - 1].Add(shared);
        }
        else
        {
            for (var lane = 0; lane < parallelism; lane++)
            {
                for (var index = lane; index < isolated.Length; index += parallelism)
                    lanes[lane].Add(Singleton(isolated[index]));
                if (lanes[lane].Count == 0)
                    lanes[lane].Add(empty);
            }
        }
        return [.. lanes.Select(groups => (IReadOnlyList<IReadOnlySet<OperatorKey>?>)groups)];
    }

    /// <summary>Создаёт набор из одного ключа оператора.</summary>
    private static IReadOnlySet<OperatorKey> Singleton(OperatorKey key) => new HashSet<OperatorKey> { key };

    /// <summary>Выполняет цикл обработки группы маршрутов или цикл восстановления просроченных закреплений.</summary>
    private async Task RunLoopAsync(int? processingLane, CancellationToken ct)
    {
        if (processingLane is null)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_drainCts.IsCancellationRequested)
                        break;
                    if (!_gate.IsAvailable)
                    {
                        await Task.Delay(_options.IdleDelay, ct);
                        continue;
                    }
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
                    var released = await processor.ReleaseExpiredLocksAsync(ct);
                    if (released > 0)
                        _logger.Information("Возвращено просроченных доставок: {Count}", released);

                    await Task.Delay(_options.RecoveryInterval, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    if (IsConnectionLoss(exception))
                        _gate.MarkUnavailable();
                    _logger.Error(exception, "Ошибка прохода recovery: возврат просроченных доставок и сверка кампаний");
                    try
                    {
                        await Task.Delay(_options.ErrorDelay, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
            return;
        }

        var laneNumber = processingLane.Value;
        var cursor = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_drainCts.IsCancellationRequested)
                        break;
                    if (!_gate.IsAvailable)
                    {
                        await Task.Delay(_options.IdleDelay, ct);
                        continue;
                    }
                    var capturedAny = false;
                var groups = GetLaneGroups()[laneNumber];
                cursor %= groups.Count;
                for (var visited = 0; visited < groups.Count; visited++)
                {
                    var allowed = groups[cursor];
                    cursor = (cursor + 1) % groups.Count;
                    // Своя область DI на попытку захвата и обработки: пустая группа сразу уступает следующей.
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
                    var captured = await processor.CaptureBatchAsync(
                        _options.BatchSize, _workerId, _options.LockDuration, ct, allowed);
                    if (captured.Count == 0)
                        continue;

                    var leaseClock = scope.ServiceProvider.GetRequiredService<ILeaseClock>();
                    foreach (var delivery in captured)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_drainCts.IsCancellationRequested || !_gate.IsAvailable)
                            break;
                        await ProcessCapturedAsync(processor, leaseClock, delivery, ct);
                    }
                    capturedAny = true;
                    break;
                }
                if (!capturedAny)
                    await Task.Delay(_options.IdleDelay, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                if (IsConnectionLoss(exception))
                    _gate.MarkUnavailable();
                _logger.Error(exception, "Ошибка обработки доставок. WorkerId={WorkerId}, Lane={Lane}",
                    _workerId, laneNumber);
                try
                {
                    await Task.Delay(_options.ErrorDelay, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Проверяет восстановленную связь с БД, схему и окружение перед возобновлением захватов.</summary>
    private async Task RunProbeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.ErrorDelay, ct);
                if (_drainCts.IsCancellationRequested)
                    break;
                if (_gate.IsAvailable)
                    continue;
                await using var scope = _scopeFactory.CreateAsyncScope();
                var factory = scope.ServiceProvider.GetService<IDbContextFactory<AppDbContext>>();
                if (factory is null)
                    continue;
                var clock = scope.ServiceProvider.GetRequiredService<ILeaseClock>();
                await clock.GetUtcNowAsync(ct);
                await using var db = await factory.CreateDbContextAsync(ct);
                if (await SchemaGate.VerifyAsync(db, _environment, ct))
                {
                    _gate.MarkAvailable();
                    _logger.Information("Связь с БД восстановлена; схема и окружение проверены");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is PackCallConfigurationException or InvalidOperationException)
            {
                // Чужое окружение или неизвестная миграция несовместимы с этой сборкой: Worker останавливается.
                throw;
            }
            catch (Exception exception)
            {
                _logger.Warning("Проверка восстановленной связи с БД не удалась ({ExceptionType})", exception.GetType().Name);
            }
        }
    }

    /// <summary>Отличает потерю связи с БД от ошибки SQL на доступном сервере.</summary>
    internal static bool IsConnectionLoss(Exception exception) =>
        exception is NpgsqlException and not PostgresException or TimeoutException;

    /// <summary>Обрабатывает захваченную доставку с проверкой остатка закрепления и записью метрик.</summary>
    private async Task ProcessCapturedAsync(
        IDeliveryProcessingService processor, ILeaseClock clock, Delivery delivery, CancellationToken ct)
    {
        var start = _timeProvider.GetTimestamp();
        using var observation = PerformanceMetrics.Enabled ? new ProcessingObservation() : null;
        var outcome = Outcome.Error;
        var enteredService = false;
        PerformanceMetrics.Count(Event.ProcessingStarted);
        if (CaptureTiming.TakeWaitMilliseconds(delivery) is { } wait)
            PerformanceMetrics.Duration(Operation.BatchWait, Outcome.Success, wait);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (delivery.WorkerId != _workerId || delivery.LockExpiresAt is not { } expiresAt)
            {
                outcome = Outcome.InvalidCapture;
                _logger.Warning("Захваченная доставка {DeliveryId} не закреплена за воркером {WorkerId}", delivery.Id, _workerId);
                return;
            }

            // Сокращаем остаток на время запроса к БД и запас перед истечением закрепления.
            var safetyMargin = TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(5).Ticks,
                _options.LockDuration.Ticks / 10));
            var remaining = await MeasuredOperation.Run(Operation.LeaseCheck, async () =>
            {
                var started = _timeProvider.GetTimestamp();
                var dbNow = await clock.GetUtcNowAsync(ct);
                ct.ThrowIfCancellationRequested();
                return expiresAt - dbNow - _timeProvider.GetElapsedTime(started) - safetyMargin;
            }, value => value <= TimeSpan.Zero ? Outcome.LeaseSkipped : Outcome.Success, time: _timeProvider);
            if (remaining <= TimeSpan.Zero)
            {
                outcome = Outcome.LeaseSkipped;
                _logger.Warning("Закрепление доставки {DeliveryId} истекает до начала обработки", delivery.Id);
                return;
            }

            // Остановка или потеря связи во время проверки срока закрепления не допускают новую регистрацию и вызов.
            if (_drainCts.IsCancellationRequested || !_gate.IsAvailable)
            {
                outcome = Outcome.Cancelled;
                return;
            }

            // Запрашиваем отмену обработки при остановке воркера или исчерпании оставшегося времени.
            using var leaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _callsCts.Token);
            leaseCancellation.CancelAfter(remaining);
            try
            {
                enteredService = true;
                await processor.ProcessAsync(delivery, leaseCancellation.Token, ct,
                    () => !_drainCts.IsCancellationRequested && _gate.IsAvailable);
                outcome = observation?.Outcome ?? Outcome.Success;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && leaseCancellation.IsCancellationRequested)
            {
                outcome = Outcome.Cancelled;
                PerformanceMetrics.Count(Event.Cancellation, Outcome.Lease);
                _logger.Warning("Время закрепления доставки {DeliveryId} истекает; доставка будет возвращена для повтора", delivery.Id);
            }
            catch (SendException exception) when (!ct.IsCancellationRequested)
            {
                outcome = observation?.Outcome ?? Outcome.Error;
                _logger.Warning(exception, "Ошибка оператора доставки {DeliveryId}; закрепление сохранено", delivery.Id);
            }
        }
        catch (OperationCanceledException)
        {
            outcome = Outcome.Cancelled;
            PerformanceMetrics.Count(Event.Cancellation, ct.IsCancellationRequested ? Outcome.Host : Outcome.Other);
            throw;
        }
        finally
        {
            if (!enteredService) PerformanceMetrics.Count(Event.ProcessingFinished, outcome);
            PerformanceMetrics.Duration(Operation.ProcessingTotal, outcome, _timeProvider.GetElapsedTime(start).TotalMilliseconds);
        }
    }
}
