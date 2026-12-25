using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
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
