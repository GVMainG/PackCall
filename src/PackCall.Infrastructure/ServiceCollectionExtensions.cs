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
            services.TryAddSingleton<ISendQuotaStore, PostgresSendQuotaStore>();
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
            var module = new Sending.Modules.TelegramBotModule();
            services.AddOperatorRoute(module.Key, enabled: true);
            var quotaPolicy = Sending.Modules.TelegramBotModule.QuotaPolicy(settings, liveBot);
            services.AddTelegramOperatorCore(settings, liveBot, quotaPolicy);
            return services.AddKeyedTelegramSender(module.Key, settings, liveBot, quotaPolicy);
        }

        // Маршрут добавляет оркестратор модулей или публичная обёртка — ровно один раз на путь регистрации.
        internal static IServiceCollection AddTelegramOperatorCore(this IServiceCollection services, Hosting.TelegramOperatorSettings settings,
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
            Hosting.TelegramOperatorSettings settings, (Uri Endpoint, long BotId)? liveBot,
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
}
