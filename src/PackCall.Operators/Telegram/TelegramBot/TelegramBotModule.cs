using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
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
        (settings.Endpoint is not null ? 0 : liveBot?.BotId ?? 0, QuotaInterval);

    /// <inheritdoc/>
    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
    {
        _settings = null;
        if (!OperatorConfiguration.EnabledFlag(configuration, Key))
            return OperatorRouteDescription.Disabled with { RequiresIsolation = true };
        // Настройки маршрута без токена и getMe; секрет читает только Worker при подготовке.
        _settings = TelegramOperatorSettings.Parse(configuration, environment);
        return new OperatorRouteDescription(true, null, RequiresIsolation: true);
    }

    /// <inheritdoc/>
    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var settings = _settings ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        if (settings.Endpoint is not null)
        {
            // test: фиктивный путь, внешней подготовки и сетевых вызовов нет.
            var fakePolicy = QuotaPolicy(settings, liveBot: null);
            services.AddTelegramOperatorCore(settings, liveBot: null, fakePolicy);
            services.AddKeyedTelegramSender(Key, settings, liveBot: null, fakePolicy);
            services.AddKeyedSingleton<IOperatorReadiness>(Key, ReadyOperatorReadiness.Instance);
            services.AddLegacyChannelOwner(Key);
            return Task.CompletedTask;
        }
        // prod: getMe выполняется только в подготовке после SchemaGate, до первого захвата.
        var initializer = new TelegramWorkerInitializer(settings, configuration, _getMe);
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(Key, initializer);
        services.AddKeyedSingleton<IOperatorReadiness>(Key, initializer);
        services.AddKeyedSingleton<IMessageSender>(ContactChannel.Telegram,
            (provider, _) => CreateLiveSender(provider, initializer));
        services.AddKeyedSingleton<IMessageSender>(Key,
            (provider, _) => CreateLiveSender(provider, initializer));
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
            quotaPolicy.QuotaId, quotaPolicy.Interval), chatId, provider.GetRequiredService<ILogger<TelegramSender>>());
    }
}

/// <summary>
/// Подготавливает живой Telegram-эндпоинт перед первым захватом: проверяет токен и однократно выполняет getMe.
/// </summary>
internal sealed class TelegramWorkerInitializer(TelegramOperatorSettings settings, IConfiguration configuration,
    Func<Uri, CancellationToken, Task<long>> getMe) : IWorkerOperatorInitializer, IOperatorReadiness
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (Uri Endpoint, long BotId)? _prepared;

    public TelegramOperatorSettings Settings { get; } = settings;
    public (Uri Endpoint, long BotId)? Prepared => _prepared;
    public bool IsReady => _prepared is not null;

    /// <inheritdoc/>
    public async Task PrepareAsync(CancellationToken ct)
    {
        if (_prepared is not null) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_prepared is not null) return;
            _prepared = await Settings.ValidateLiveEndpointAsync(configuration, getMe, ct)
                ?? throw new InvalidOperationException("Telegram operator is not configured for live sending.");
        }
        finally
        {
            _gate.Release();
        }
    }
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
                    quotaPolicy.QuotaId, quotaPolicy.Interval), chatId, provider.GetRequiredService<ILogger<TelegramSender>>()));
        else if (settings.Endpoint is { } endpoint)
            services.AddKeyedSingleton<IMessageSender>(key, (provider, _) =>
                new TelegramSender(endpoint, new TelegramQuota(provider.GetRequiredService<ISendQuotaStore>(),
                    quotaPolicy.QuotaId, quotaPolicy.Interval), logger: provider.GetService<ILogger<TelegramSender>>()));
        return services;
    }
}
