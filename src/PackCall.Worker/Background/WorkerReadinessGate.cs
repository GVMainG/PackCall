using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators;

namespace PackCall.Worker.Background;

/// <summary>Готовит отправителей включённых пар и проверяет ровно один разрешаемый отправитель до старта обработки.</summary>
public sealed class WorkerReadinessGate(IServiceScopeFactory scopeFactory, ConfiguredOperators configuredOperators)
    : IHostedLifecycleService
{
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
                foreach (var initializer in scope.ServiceProvider.GetKeyedServices<IWorkerOperatorInitializer>(key))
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

            IMessageSender[] senders;
            try
            {
                senders = scope.ServiceProvider.GetKeyedServices<IMessageSender>(key).ToArray();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                // Фабрика или зависимость может раскрыть значения настроек: только ключ и тип исключения.
                throw new PackCallConfigurationException(
                    $"Operator {key}: Worker readiness failed ({error.GetType().Name}).");
            }
            if (senders.Length == 0 || senders.Length == 1 && senders[0] is null)
                throw new PackCallConfigurationException($"Operator {key}: no IMessageSender is registered.");
            if (senders.Length != 1)
                throw new PackCallConfigurationException(
                    $"Operator {key}: expected exactly one IMessageSender, found {senders.Length}.");
        }
    }

    /// <summary>Не выполняет действий при запуске: подготовка отправителей происходит в StartingAsync.</summary>
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий после запуска: подготовка уже выполнена в StartingAsync.</summary>
    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий при остановке: шлюз только готовит отправителей при запуске.</summary>
    public Task StoppingAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий при остановке служб: шлюз только готовит отправителей при запуске.</summary>
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий после остановки: шлюз только готовит отправителей при запуске.</summary>
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;
}
