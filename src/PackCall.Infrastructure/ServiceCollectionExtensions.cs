using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure.Hosting;
using PackCall.Infrastructure.Journaling;
using PackCall.Infrastructure.Repositories;
using PackCall.Infrastructure.Sending;

namespace PackCall.Infrastructure
{
    /// <summary>
    /// Регистрирует сервисы инфраструктуры в DI: хранилище, репозитории, управление кампаниями и обработку доставок.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>Регистрирует фабрику AppDbContext и хранилище квоты отправки для PostgreSQL.</summary>
        public static IServiceCollection AddStorage(this IServiceCollection services, string connectionString)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
            services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(connectionString,
                postgres => postgres.CommandTimeout(30)));
            services.TryAddSingleton<ISendQuotaStore, PostgresSendQuotaStore>();
            return services;
        }

        /// <summary>Регистрирует хранилище и служебное SMTP-письмо для подтверждения Telegram.</summary>
        public static IServiceCollection AddTelegramRegistration(this IServiceCollection services, IConfiguration configuration)
        {
            services.TryAddScoped<ITelegramRegistrationRepository, TelegramRegistrationRepository>();
            services.TryAddSingleton<ITelegramRegistrationEmailSender>(_ => new SmtpRegistrationEmailSender(configuration));
            services.TryAddScoped<TelegramRegistrationService>();
            return services;
        }

        /// <summary>Регистрирует репозитории кампаний, контактов и доставок вместе с наличием операторов.</summary>
        private static IServiceCollection AddRepositories(this IServiceCollection services)
        {
            // Конструктор DeliveryRepository требует availability: регистрация на уровне репозиториев
            // покрывает все пути, включая AddCampaignManagement без операторного пути.
            services.TryAddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
            // Политика повторов по умолчанию; Worker привязывает секцию DeliveryRetry и проверяет её на старте.
            services.AddOptions<DeliveryRetryOptions>();
            return services
                .AddScoped<ICampaignRepository, CampaignRepository>()
                .AddScoped<IContactRepository, ContactRepository>()
                .AddScoped<IDeliveryRepository, DeliveryRepository>();
        }

        /// <summary>Регистрирует репозитории и сервис управления кампаниями.</summary>
        public static IServiceCollection AddCampaignManagement(this IServiceCollection services) => services
            .AddRepositories()
            .AddScoped<ICampaignService>(provider => new CampaignService(
                provider.GetRequiredService<ICampaignRepository>(),
                provider.GetRequiredService<IDeliveryRepository>(),
                provider.GetRequiredService<IContactRepository>(),
                provider.GetRequiredService<IOperatorCatalog>(),
                provider.GetService<IOptions<CampaignSendingOptions>>()?.Value,
                provider.GetService<TimeProvider>()))
            .AddScoped<ContactImportService>();

        /// <summary>Регистрирует сервис обработки доставок, журнал, часы закрепления и выбор отправителя.</summary>
        public static IServiceCollection AddDeliveryProcessing(this IServiceCollection services) => services
            .AddRepositories()
            .AddScoped<DeliveryProcessingService>(provider => new DeliveryProcessingService(
                provider.GetRequiredService<IDeliveryRepository>(),
                provider.GetRequiredService<ICampaignRepository>(),
                (channel, operatorName) => operatorName is null
                    ? provider.GetKeyedService<IMessageSender>(channel)
                    : provider.GetKeyedService<IMessageSender>(new OperatorKey(channel, operatorName)),
                provider.GetRequiredService<IDeliveryStatusJournal>(),
                provider.GetService<TimeProvider>()))
            .AddScoped<IDeliveryProcessingService>(provider => provider.GetRequiredService<DeliveryProcessingService>())
            .AddSingleton<PackCall.Core.ILeaseClock, PostgresLeaseClock>()
            .AddSingleton<IDeliveryStatusJournal, DeliveryStatusJournal>();
    }
}
