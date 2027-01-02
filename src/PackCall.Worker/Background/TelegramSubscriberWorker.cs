using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PackCall.Core.Subscriptions;
using PackCall.Operators;

namespace PackCall.Worker.Background;

/// <summary>Обрабатывает входящие события только после готовности живых маршрутов.</summary>
public sealed class TelegramSubscriberWorker : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private readonly IServiceProvider _provider;
    private readonly IReadOnlyList<ITelegramSubscriberRoute> _routes;
    private readonly ILogger<TelegramSubscriberWorker>? _logger;
    private readonly TimeProvider _timeProvider;

    public TelegramSubscriberWorker(IServiceProvider provider, IEnumerable<ITelegramSubscriberRoute> routes,
        ILogger<TelegramSubscriberWorker>? logger = null, TimeProvider? timeProvider = null)
    {
        _provider = provider;
        _routes = routes.ToArray();
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await ProcessUpdatesOnceAsync(stoppingToken))
                    await Task.Delay(RetryDelay, _timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                _logger?.LogWarning("Telegram subscriber polling failed ({ErrorType})", error.GetType().Name);
                await Task.Delay(RetryDelay, _timeProvider, stoppingToken);
            }
        }
    }

    internal async Task<bool> ProcessUpdatesOnceAsync(CancellationToken ct)
    {
        var processed = false;
        foreach (var route in _routes.Where(route => route.IsReady))
        {
            var prepared = route.Prepared!.Value;
            var transport = _provider.GetRequiredKeyedService<ITelegramRegistrationTransport>(route.Key);
            await using var scope = _provider.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<ITelegramRegistrationRepository>();
            var registration = scope.ServiceProvider.GetRequiredService<TelegramRegistrationService>();
            // Блокировка удерживается до сохранения курсора, поэтому проходы разных Worker не пересекаются.
            await using var pollingLease = await repository.TryAcquirePollingLockAsync(prepared.BotId, ct);
            if (pollingLease is null)
                continue;
            processed = true;
            var lastUpdateId = await repository.GetLastUpdateIdAsync(prepared.BotId, ct);
            var offset = lastUpdateId is null or long.MaxValue ? lastUpdateId : lastUpdateId + 1;
            var updates = await transport.GetUpdatesAsync(prepared.Endpoint, offset, ct);
            foreach (var update in updates)
            {
                var reply = await registration.HandleAsync(prepared.BotId, update, ct);
                if (reply is not null)
                    await SendReplyAsync(transport, prepared.Endpoint, reply, ct);
                await repository.SaveLastUpdateIdAsync(prepared.BotId, update.UpdateId, ct);
            }
        }
        return processed;
    }

    private async Task SendReplyAsync(ITelegramRegistrationTransport transport, Uri endpoint,
        TelegramRegistrationReply reply, CancellationToken ct)
    {
        try
        {
            await transport.SendMessageAsync(endpoint, reply.ChatId, reply.Text, ct);
        }
        catch (Exception error) when (error is TestOperatorTransportException or TestOperatorTimeoutException)
        {
            _logger?.LogWarning("Telegram reply failed temporarily ({ErrorType})", error.GetType().Name);
            try
            {
                await transport.SendMessageAsync(endpoint, reply.ChatId, reply.Text, ct);
            }
            catch (Exception retryError) when (retryError is not OperationCanceledException)
            {
                _logger?.LogWarning("Telegram reply retry failed ({ErrorType})", retryError.GetType().Name);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger?.LogWarning("Telegram reply failed permanently ({ErrorType})", error.GetType().Name);
        }
    }
}
