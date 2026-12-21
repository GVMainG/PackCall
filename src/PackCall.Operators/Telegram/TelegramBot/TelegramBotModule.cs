using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

public sealed class TelegramBotModule : IOperatorModule
{
    private const string EnabledKey = "Operators:telegram-bot:Enabled";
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
        if (!OperatorModules.EnabledFlag(configuration, EnabledKey, legacy: false))
            return OperatorRouteDescription.Disabled;
        // Настройки маршрута без токена и getMe; секрет читает только Worker при регистрации.
        _settings = TelegramOperatorSettings.Parse(configuration, environment);
        return new OperatorRouteDescription(true, null);
    }

    public async Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var settings = _settings ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        var liveBot = await settings.ValidateLiveEndpointAsync(configuration, _getMe, ct);
        var quotaPolicy = QuotaPolicy(settings, liveBot);
        // Маршрут один раз добавляет оркестратор.
        services.AddTelegramOperatorCore(settings, liveBot, quotaPolicy);
        services.AddKeyedTelegramSender(Key, settings, liveBot, quotaPolicy);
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
