using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

public sealed class TelegramBotModule : IOperatorModule
{
    private const string EnabledKey = "Operators:telegram-bot:Enabled";
    private static readonly TimeSpan QuotaInterval = TimeSpan.FromMilliseconds(33.5);
    private readonly Func<Uri, CancellationToken, Task<long>> _getMe;

    public TelegramBotModule() : this(TelegramSender.VerifyBotAsync)
    {
    }

    internal TelegramBotModule(Func<Uri, CancellationToken, Task<long>> getMe)
    {
        _getMe = getMe;
    }

    public OperatorKey Key => new(ContactChannel.Telegram, "telegram-bot");

    public IReadOnlyList<string> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];

    public bool IsEnabled(IConfiguration configuration) => OperatorModules.EnabledFlag(configuration, EnabledKey, legacy: false);

    // Политика Telegram: test использует общий ключ 0, prod Worker — проверенный getMe ID бота.
    internal static (long QuotaId, TimeSpan Interval) QuotaPolicy(TelegramOperatorSettings settings,
        (Uri Endpoint, long BotId)? liveBot) =>
        (settings.Endpoint is not null ? 0 : liveBot?.BotId ?? 0, QuotaInterval);

    public async Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct)
    {
        var settings = TelegramOperatorSettings.Parse(configuration);
        // Токен через getMe проверяет только Worker; в Api live остаётся availability-маркером.
        var liveBot = role == OperatorHostRole.Worker
            ? await settings.ValidateLiveEndpointAsync(configuration, _getMe, ct)
            : null;
        var quotaPolicy = QuotaPolicy(settings, liveBot);
        // Маршрут один раз добавляет оркестратор; обёртка AddTelegramOperator здесь не используется.
        services.AddTelegramOperatorCore(settings, liveBot, quotaPolicy);
        services.AddKeyedTelegramSender(Key, settings, liveBot, quotaPolicy);
    }
}
