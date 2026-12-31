using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>
/// Описывает и регистрирует оператор telegram/telegram-bot: фиктивный эндпоинт в test и живой Bot API в prod.
/// </summary>
public sealed class TelegramBotModule : IOperatorModule
{
    private static readonly TimeSpan QuotaInterval = TimeSpan.FromMilliseconds(33.5);
    internal static readonly OperatorKey RouteKey = new(ContactChannel.Telegram, "telegram-bot");
    private readonly Func<Uri, CancellationToken, Task<long>> _getMe;
    private TelegramOperatorSettings? _settings;

    public TelegramBotModule() : this(TelegramSender.VerifyBotAsync)
    {
    }

    internal TelegramBotModule(Func<Uri, CancellationToken, Task<long>> getMe)
    {
        _getMe = getMe;
    }

    public OperatorKey Key => RouteKey;

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];

    /// <summary>Возвращает ключ квоты и интервал: общий ключ 0 для test, проверенный ID бота для prod.</summary>
    internal static (long QuotaId, TimeSpan Interval) QuotaPolicy(TelegramOperatorSettings settings,
        (Uri Endpoint, long BotId)? liveBot) =>
        (settings.Endpoint is not null ? 0 : liveBot?.BotId ?? 0,
            settings.MessagesPerSecond == 30 ? QuotaInterval :
                TimeSpan.FromMicroseconds(Math.Ceiling(1_000_000d / settings.MessagesPerSecond)));

    /// <inheritdoc/>
    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
    {
        _settings = null;
        if (!OperatorConfiguration.EnabledFlag(configuration, Key))
            return OperatorRouteDescription.Disabled with { RequiresIsolation = true };
        // Настройки маршрута без токена и getMe; секрет читает только Worker при подготовке.
        _settings = TelegramOperatorSettings.Parse(configuration, environment);
        return new OperatorRouteDescription(true, null, RequiresIsolation: true)
        {
            Broadcast = new(_settings.Paid ? "paid" : "free", _settings.MessagesPerSecond)
        };
    }

    /// <inheritdoc/>
    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var settings = _settings ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        services.AddKeyedSingleton<TelegramWorkerInitializer>(Key, (provider, _) =>
            new(settings, configuration, _getMe, provider.GetService<ISendQuotaStore>()));
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(Key, (provider, key) =>
            provider.GetRequiredKeyedService<TelegramWorkerInitializer>(key));
        services.AddKeyedSingleton<IOperatorReadiness>(Key, (provider, key) =>
            provider.GetRequiredKeyedService<TelegramWorkerInitializer>(key));
        if (settings.Endpoint is not null)
        {
            // Эмулятор использует общий тестовый ключ и локальный getMe.
            var fakePolicy = QuotaPolicy(settings, liveBot: null);
            services.AddTelegramOperatorCore(settings, liveBot: null, fakePolicy);
            services.AddKeyedTelegramSender(Key, settings, liveBot: null, fakePolicy);
            services.AddLegacyChannelOwner(Key);
            return Task.CompletedTask;
        }
        services.AddKeyedSingleton<IMessageSender>(ContactChannel.Telegram,
            (provider, _) => CreateLiveSender(provider, provider.GetRequiredKeyedService<TelegramWorkerInitializer>(Key)));
        services.AddKeyedSingleton<IMessageSender>(Key,
            (provider, key) => CreateLiveSender(provider, provider.GetRequiredKeyedService<TelegramWorkerInitializer>(key)));
        services.AddLegacyChannelOwner(Key);
        return Task.CompletedTask;
    }

    /// <summary>Создаёт живой отправитель Telegram; без подготовки или живого чата бросает InvalidOperationException.</summary>
    private static TelegramSender CreateLiveSender(IServiceProvider provider, TelegramWorkerInitializer initializer)
    {
        var live = initializer.Prepared
            ?? throw new InvalidOperationException("Telegram operator is not prepared.");
        var settings = initializer.Settings;
        var chatId = settings.LiveChatId
            ?? throw new InvalidOperationException("Telegram operator is not configured for live sending.");
        var quotaPolicy = QuotaPolicy(settings, live);
        return new TelegramSender(live.Endpoint, new TelegramQuota(provider.GetRequiredService<ISendQuotaStore>(),
            quotaPolicy.QuotaId, quotaPolicy.Interval, settings.CircuitIntervals), chatId,
            provider.GetRequiredService<ILogger<TelegramSender>>(), settings.Paid);
    }
}

/// <summary>
/// Подключает живой маршрут после успешного getMe.
/// </summary>
internal sealed class TelegramWorkerInitializer(TelegramOperatorSettings settings, IConfiguration configuration,
    Func<Uri, CancellationToken, Task<long>> getMe, ISendQuotaStore? store) : IBackgroundWorkerOperatorInitializer, IOperatorReadiness
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PreparedRoute? _prepared;

    public TelegramOperatorSettings Settings { get; } = settings;
    public (Uri Endpoint, long BotId)? Prepared => Volatile.Read(ref _prepared) is { } route
        ? (route.Endpoint, route.BotId)
        : null;
    public bool IsReady => Volatile.Read(ref _prepared) is not null;

    public void ValidateConfiguration()
    {
        if (Settings.Endpoint is null)
            TelegramOperatorSettings.GetLiveEndpoint(configuration);
    }

    public async Task<OperatorPreparationStatus> TryPrepareAsync(CancellationToken ct)
    {
        try
        {
            await PrepareCoreAsync(bindRoute: true, ct);
            return OperatorPreparationStatus.Ready;
        }
        catch (PackCallConfigurationException error) when (error.Message == TelegramSender.TokenRejected)
        {
            return OperatorPreparationStatus.Rejected;
        }
        catch (PackCallConfigurationException error) when (error.Message.StartsWith("TelegramGetMeFailed", StringComparison.Ordinal))
        {
            return OperatorPreparationStatus.Retry;
        }
        catch (SendQuotaStoreException)
        {
            return OperatorPreparationStatus.Retry;
        }
    }

    /// <inheritdoc/>
    public Task PrepareAsync(CancellationToken ct) => PrepareCoreAsync(bindRoute: false, ct);

    private async Task PrepareCoreAsync(bool bindRoute, CancellationToken ct)
    {
        if (IsReady) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_prepared is not null) return;
            var endpoint = Settings.Endpoint ?? TelegramOperatorSettings.GetLiveEndpoint(configuration);
            var verifiedBotId = await getMe(new Uri(endpoint, "getMe"), ct);
            var botId = Settings.Endpoint is null ? verifiedBotId : 0;
            if (bindRoute && store is not null)
                await store.BindRouteAsync(TelegramBotModule.RouteKey, botId, ct);
            Volatile.Write(ref _prepared, new PreparedRoute(endpoint, botId));
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record PreparedRoute(Uri Endpoint, long BotId);
}

/// <summary>Регистрирует отправители Telegram в DI под канальным ключом и ключом пары оператора.</summary>
internal static class TelegramOperatorRegistrationExtensions
{
    /// <summary>Регистрирует отправитель Telegram под канальным ключом.</summary>
    internal static IServiceCollection AddTelegramOperatorCore(this IServiceCollection services, TelegramOperatorSettings settings,
        (Uri Endpoint, long BotId)? liveBot, (long QuotaId, TimeSpan Interval) quotaPolicy)
    {
        services.AddKeyedTelegramSender(ContactChannel.Telegram, settings, liveBot, quotaPolicy);
        return services;
    }

    /// <summary>Регистрирует keyed-отправитель Telegram для живого или фиктивного эндпоинта.</summary>
    internal static IServiceCollection AddKeyedTelegramSender(this IServiceCollection services, object key,
        TelegramOperatorSettings settings, (Uri Endpoint, long BotId)? liveBot,
        (long QuotaId, TimeSpan Interval) quotaPolicy)
    {
        if (settings.LiveChatId is { } chatId && liveBot is { } bot)
            services.AddKeyedSingleton<IMessageSender>(key, (provider, _) =>
                new TelegramSender(bot.Endpoint, new TelegramQuota(provider.GetRequiredService<ISendQuotaStore>(),
                    quotaPolicy.QuotaId, quotaPolicy.Interval, settings.CircuitIntervals), chatId,
                    provider.GetRequiredService<ILogger<TelegramSender>>(), settings.Paid));
        else if (settings.Endpoint is { } endpoint)
            services.AddKeyedSingleton<IMessageSender>(key, (provider, _) =>
                new TelegramSender(endpoint, new TelegramQuota(provider.GetRequiredService<ISendQuotaStore>(),
                    quotaPolicy.QuotaId, quotaPolicy.Interval, settings.CircuitIntervals),
                    logger: provider.GetService<ILogger<TelegramSender>>(),
                    paid: settings.Paid));
        return services;
    }
}
