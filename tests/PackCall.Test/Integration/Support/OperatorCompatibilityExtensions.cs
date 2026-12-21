using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

// Совместимые точки входа старых тестов: живут только у потребителя обеих библиотек.
internal static class OperatorCompatibilityExtensions
{
    public static IServiceCollection AddDeliveryProcessing(this IServiceCollection services, TestOperatorSettings settings) =>
        PackCall.Infrastructure.ServiceCollectionExtensions.AddDeliveryProcessing(services).AddChannelOperators(settings);

    public static IServiceCollection AddChannelOperators(this IServiceCollection services, TestOperatorSettings settings)
    {
        services.AddSingleton<IChannelOperatorAvailability, PackCall.Infrastructure.Sending.KeyedChannelOperatorAvailability>();
        if (settings.Mode == TestSenderMode.Inprocess)
        {
            var key = new EmailMockAgnosticModule().Key;
            EmailMockAgnosticModule.RegisterSender(services, ContactChannel.Email, settings);
            // Закреплённые доставки резолвятся по паре; канальный ключ остаётся для legacy NULL.
            EmailMockAgnosticModule.RegisterSender(services, key, settings);
            services.AddOperatorRoute(key, enabled: true);
        }
        else
        {
            var key = new EmailMockAgnosticHttpModule().Key;
            EmailMockAgnosticHttpModule.RegisterSender(services, ContactChannel.Email, settings);
            EmailMockAgnosticHttpModule.RegisterSender(services, key, settings);
            services.AddOperatorRoute(key, enabled: true);
        }
        return services;
    }

    public static IServiceCollection AddTelegramOperator(this IServiceCollection services, TelegramOperatorSettings settings,
        (Uri Endpoint, long BotId)? liveBot = null)
    {
        var module = new TelegramBotModule();
        services.AddOperatorRoute(module.Key, enabled: true);
        var quotaPolicy = TelegramBotModule.QuotaPolicy(settings, liveBot);
        services.AddTelegramOperatorCore(settings, liveBot, quotaPolicy);
        return services.AddKeyedTelegramSender(module.Key, settings, liveBot, quotaPolicy);
    }

    public static Task<IServiceCollection> AddOperatorModules(this IServiceCollection services,
        IConfiguration configuration, OperatorHostRole role, CancellationToken ct = default) =>
        OperatorModules.AddOperatorModules(services, configuration, PackCallConfiguration.ParseEnvironment(configuration), role, ct);

    public static Task<IServiceCollection> AddOperatorModules(this IServiceCollection services,
        IConfiguration configuration, OperatorHostRole role, IReadOnlyList<IOperatorModule> modules, CancellationToken ct = default) =>
        OperatorModules.AddOperatorModules(services, configuration, PackCallConfiguration.ParseEnvironment(configuration), role, modules, ct);
}
