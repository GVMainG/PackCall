using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

public sealed class TelegramBotModule : IOperatorModule
{
    private static readonly TimeSpan QuotaInterval = TimeSpan.FromMilliseconds(33.5);
    private readonly Func<Uri, CancellationToken, Task<long>> _getMe;
    private TelegramOperatorSettings? _settings;

    public TelegramBotModule() : this(TelegramSender.VerifyBotAsync)
    {
    }

    internal TelegramBotModule(Func<Uri, CancellationToken, Task<long>> getMe)
    {
        _getMe = getMe;
    }

    public OperatorKey Key => new(ContactChannel.Telegram, "telegram-bot");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];

    // Политика Telegram: test использует общий ключ 0, prod Worker — проверенный getMe ID бота.
    internal static (long QuotaId, TimeSpan Interval) QuotaPolicy(TelegramOperatorSettings settings,
        (Uri Endpoint, long BotId)? liveBot) =>
        (settings.Endpoint is not null ? 0 : liveBot?.BotId ?? 0, QuotaInterval);

    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
    {
        _settings = null;
        if (!OperatorConfiguration.EnabledFlag(configuration, Key))
            return OperatorRouteDescription.Disabled;
        // Настройки маршрута без токена и getMe; секрет читает только Worker при подготовке.
        _settings = TelegramOperatorSettings.Parse(configuration, environment);
        return new OperatorRouteDescription(true, null);
    }

    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var settings = _settings ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        if (settings.Endpoint is not null)
        {
            // test: фиктивный путь, внешней подготовки и сетевых вызовов нет.
            var fakePolicy = QuotaPolicy(settings, liveBot: null);
            services.AddTelegramOperatorCore(settings, liveBot: null, fakePolicy);
            services.AddKeyedTelegramSender(Key, settings, liveBot: null, fakePolicy);
            services.AddLegacyChannelOwner(Key);
            return Task.CompletedTask;
        }
        // prod: getMe выполняется только в подготовке после SchemaGate, до первого захвата.
        var initializer = new TelegramWorkerInitializer(settings, configuration, _getMe);
        services.AddKeyedSingleton<IWorkerOperatorInitializer>(Key, initializer);
        services.AddSingleton<IChannelOperatorAvailability>(provider =>
            new KeyedChannelOperatorAvailability(provider.GetRequiredService<IServiceProviderIsKeyedService>(),
                telegramReady: () => initializer.Prepared is not null));
        services.AddKeyedSingleton<IMessageSender>(ContactChannel.Telegram,
            (provider, _) => CreateLiveSender(provider, initializer));
        services.AddKeyedSingleton<IMessageSender>(Key,
            (provider, _) => CreateLiveSender(provider, initializer));
        services.AddLegacyChannelOwner(Key);
        return Task.CompletedTask;
    }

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

internal sealed class TelegramWorkerInitializer(TelegramOperatorSettings settings, IConfiguration configuration,
    Func<Uri, CancellationToken, Task<long>> getMe) : IWorkerOperatorInitializer
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (Uri Endpoint, long BotId)? _prepared;

    public TelegramOperatorSettings Settings { get; } = settings;
    public (Uri Endpoint, long BotId)? Prepared => _prepared;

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

internal static class TelegramOperatorRegistrationExtensions
{
    internal static IServiceCollection AddTelegramOperatorCore(this IServiceCollection services, TelegramOperatorSettings settings,
        (Uri Endpoint, long BotId)? liveBot, (long QuotaId, TimeSpan Interval) quotaPolicy)
    {
        services.AddKeyedTelegramSender(ContactChannel.Telegram, settings, liveBot, quotaPolicy);
        if (settings.LiveChatId is not null && liveBot is null && settings.Endpoint is null)
            services.AddSingleton<IChannelOperatorAvailability>(provider =>
                new KeyedChannelOperatorAvailability(provider.GetRequiredService<IServiceProviderIsKeyedService>(),
                    telegramLiveConfigured: true));
        return services;
    }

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
