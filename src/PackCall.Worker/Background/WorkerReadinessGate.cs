using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators;

namespace PackCall.Worker.Background;

/// <summary>Готовит отправителей включённых пар и проверяет ровно один разрешаемый отправитель до старта обработки.</summary>
public sealed class WorkerReadinessGate(IServiceScopeFactory scopeFactory, ConfiguredOperators configuredOperators,
    ILogger<WorkerReadinessGate>? logger = null, TimeProvider? timeProvider = null)
    : BackgroundService, IHostedLifecycleService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private readonly List<OperatorKey> _backgroundRoutes = [];

    /// <summary>Готовит отправителей включённых пар и проверяет ровно один отправитель на пару.</summary>
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var keys = configuredOperators.Keys
            .OrderBy(key => key.Channel, StringComparer.Ordinal)
            .ThenBy(key => key.Name, StringComparer.Ordinal)
            .ToArray();
        foreach (var key in keys)
        {
            // Своя область на пару: scoped-зависимости не переходят между парами и не удерживаются после проверки.
            await using var scope = scopeFactory.CreateAsyncScope();
            try
            {
                var initializers = scope.ServiceProvider.GetKeyedServices<IWorkerOperatorInitializer>(key).ToArray();
                var background = initializers.OfType<IBackgroundWorkerOperatorInitializer>().ToArray();
                if (background.Length > 0)
                {
                    foreach (var initializer in background)
                        initializer.ValidateConfiguration();
                    _backgroundRoutes.Add(key);
                    continue;
                }
                foreach (var initializer in initializers)
                    await initializer.PrepareAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (PackCallConfigurationException)
            {
                throw;
            }
            catch (Exception error)
            {
                // Только тип исключения и ключ: текст ошибки может содержать значения настроек.
                throw new PackCallConfigurationException(
                    $"Operator {key}: Worker readiness preparation failed ({error.GetType().Name}).");
            }

            ValidateSender(scope.ServiceProvider, key, cancellationToken);
        }
    }

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(_backgroundRoutes.Select(key => PrepareInBackgroundAsync(key, ct)));

    private async Task PrepareInBackgroundAsync(OperatorKey key, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var initializers = scope.ServiceProvider.GetKeyedServices<IWorkerOperatorInitializer>(key).ToArray();
        foreach (var initializer in initializers.OfType<IBackgroundWorkerOperatorInitializer>())
        {
            var status = await initializer.TryPrepareAsync(ct);
            while (status == OperatorPreparationStatus.Retry)
            {
                logger?.LogWarning("Маршрут {Operator} временно недоступен. Повтор проверки через {Seconds} с",
                    key, RetryInterval.TotalSeconds);
                await Task.Delay(RetryInterval, timeProvider ?? TimeProvider.System, ct);
                status = await initializer.TryPrepareAsync(ct);
            }
            if (status == OperatorPreparationStatus.Rejected)
            {
                logger?.LogError("Маршрут {Operator} отключён. Telegram отклонил токен", key);
                return;
            }
        }
        foreach (var initializer in initializers.Where(item => item is not IBackgroundWorkerOperatorInitializer))
            await initializer.PrepareAsync(ct);
        ValidateSender(scope.ServiceProvider, key, ct);
    }

    private static void ValidateSender(IServiceProvider provider, OperatorKey key, CancellationToken ct)
    {
        IMessageSender[] senders;
        try
        {
            senders = provider.GetKeyedServices<IMessageSender>(key).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new PackCallConfigurationException(
                $"Operator {key}: Worker readiness failed ({error.GetType().Name}).");
        }
        if (senders.Length == 0 || senders.Length == 1 && senders[0] is null)
            throw new PackCallConfigurationException($"Operator {key}: no IMessageSender is registered.");
        if (senders.Length != 1)
            throw new PackCallConfigurationException(
                $"Operator {key}: expected exactly one IMessageSender, found {senders.Length}.");
    }

    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;
}
