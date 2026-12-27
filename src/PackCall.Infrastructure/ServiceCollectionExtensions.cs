using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure.Journaling;
using PackCall.Infrastructure.Repositories;
using PackCall.Infrastructure.Sending;

namespace PackCall.Infrastructure
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddStorage(this IServiceCollection services, string connectionString)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
            services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(connectionString,
                postgres => postgres.CommandTimeout(30)));
            return services;
        }

        private static IServiceCollection AddRepositories(this IServiceCollection services)
        {
            // Конструктор DeliveryRepository требует availability: регистрация на уровне репозиториев
            // покрывает все пути, включая AddCampaignManagement без операторного пути.
            services.TryAddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
            return services
                .AddScoped<ICampaignRepository, CampaignRepository>()
                .AddScoped<IContactRepository, ContactRepository>()
                .AddScoped<IDeliveryRepository, DeliveryRepository>();
        }

        public static IServiceCollection AddCampaignManagement(this IServiceCollection services) => services
            .AddRepositories().AddScoped<ICampaignService, CampaignService>();

        public static IServiceCollection AddDeliveryProcessing(this IServiceCollection services, Hosting.TestOperatorSettings settings) =>
            services.AddDeliveryProcessing().AddChannelOperators(settings);

        public static IServiceCollection AddDeliveryProcessing(this IServiceCollection services) => services
            .AddRepositories()
            .AddScoped<DeliveryProcessingService>(provider => new DeliveryProcessingService(
                provider.GetRequiredService<IDeliveryRepository>(),
                provider.GetRequiredService<ICampaignRepository>(),
                (channel, operatorName) => operatorName is null
                    ? provider.GetKeyedService<IMessageSender>(channel)
                    : provider.GetKeyedService<IMessageSender>(new Sending.OperatorKey(channel, operatorName)),
                provider.GetRequiredService<IDeliveryStatusJournal>(),
                provider.GetService<TimeProvider>()))
            .AddScoped<IDeliveryProcessingService>(provider => provider.GetRequiredService<DeliveryProcessingService>())
            .AddSingleton<PackCall.Core.ILeaseClock, PostgresLeaseClock>()
            .AddSingleton<IDeliveryStatusJournal, DeliveryStatusJournal>();

        public static IServiceCollection AddChannelOperators(this IServiceCollection services, Hosting.TestOperatorSettings settings)
        {
            services.AddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
            if (settings.Mode == Hosting.TestSenderMode.Inprocess)
            {
                var key = new Sending.Modules.EmailMockAgnosticModule().Key;
                Sending.Modules.EmailMockAgnosticModule.RegisterSender(services, ContactChannel.Email, settings);
                // Закреплённые доставки резолвятся по паре; канальный ключ остаётся для legacy NULL.
                Sending.Modules.EmailMockAgnosticModule.RegisterSender(services, key, settings);
                services.AddOperatorRoute(key, enabled: true);
            }
            else
            {
                var key = new Sending.Modules.EmailMockAgnosticHttpModule().Key;
                Sending.Modules.EmailMockAgnosticHttpModule.RegisterSender(services, ContactChannel.Email, settings);
                Sending.Modules.EmailMockAgnosticHttpModule.RegisterSender(services, key, settings);
                services.AddOperatorRoute(key, enabled: true);
            }
            return services;
        }

        public static IServiceCollection AddTelegramOperator(this IServiceCollection services, Hosting.TelegramOperatorSettings settings,
            (Uri Endpoint, long BotId)? liveBot = null)
        {
            services.AddOperatorRoute(new Sending.Modules.TelegramBotModule().Key, enabled: true);
            services.AddTelegramOperatorCore(settings, liveBot);
            return services.AddKeyedTelegramSender(new Sending.Modules.TelegramBotModule().Key, settings, liveBot);
        }

        // Маршрут добавляет оркестратор модулей или публичная обёртка — ровно один раз на путь регистрации.
        internal static IServiceCollection AddTelegramOperatorCore(this IServiceCollection services, Hosting.TelegramOperatorSettings settings,
            (Uri Endpoint, long BotId)? liveBot)
        {
            services.AddKeyedTelegramSender(ContactChannel.Telegram, settings, liveBot);
            if (settings.LiveChatId is not null && liveBot is null && settings.Endpoint is null)
                services.AddSingleton<IChannelOperatorAvailability>(provider =>
                    new KeyedChannelOperatorAvailability(provider.GetRequiredService<IServiceProviderIsKeyedService>(),
                        telegramLiveConfigured: true));
            return services;
        }

        internal static IServiceCollection AddKeyedTelegramSender(this IServiceCollection services, object key,
            Hosting.TelegramOperatorSettings settings, (Uri Endpoint, long BotId)? liveBot)
        {
            if (settings.LiveChatId is { } chatId && liveBot is { } bot)
                services.AddKeyedSingleton<IMessageSender>(key, (provider, _) =>
                    new TelegramSender(bot.Endpoint, new PostgresTelegramQuota(provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                        bot.BotId), chatId, provider.GetRequiredService<ILogger<TelegramSender>>()));
            else if (settings.Endpoint is { } endpoint)
                services.AddKeyedSingleton<IMessageSender>(key, (provider, _) =>
                    new TelegramSender(endpoint, new PostgresTelegramQuota(provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                        botId: 0), logger: provider.GetService<ILogger<TelegramSender>>()));
            return services;
        }
    }
}
