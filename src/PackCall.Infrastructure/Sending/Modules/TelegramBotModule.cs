using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

public sealed class TelegramBotModule : IOperatorModule
{
    private const string EnabledKey = "Operators:telegram-bot:Enabled";

    public OperatorKey Key => new(ContactChannel.Telegram, "telegram-bot");

    public IReadOnlyList<string> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];

    public bool IsEnabled(IConfiguration configuration) => OperatorModules.EnabledFlag(configuration, EnabledKey, legacy: false);

    public async Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct)
    {
        var settings = TelegramOperatorSettings.Parse(configuration);
        // Токен через getMe проверяет только Worker; в Api live остаётся availability-маркером.
        var liveBot = role == OperatorHostRole.Worker ? await settings.ValidateLiveEndpointAsync(configuration, ct) : null;
        // Маршрут один раз добавляет оркестратор; обёртка AddTelegramOperator здесь не используется.
        services.AddTelegramOperatorCore(settings, liveBot);
        services.AddKeyedTelegramSender(Key, settings, liveBot);
    }
}
