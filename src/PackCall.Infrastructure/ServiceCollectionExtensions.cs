using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

        private static IServiceCollection AddRepositories(this IServiceCollection services) => services
            .AddScoped<ICampaignRepository, CampaignRepository>()
            .AddScoped<IContactRepository, ContactRepository>()
            .AddScoped<IDeliveryRepository, DeliveryRepository>();

        public static IServiceCollection AddCampaignManagement(this IServiceCollection services) => services
            .AddRepositories().AddScoped<ICampaignService, CampaignService>();

        public static IServiceCollection AddDeliveryProcessing(this IServiceCollection services, Hosting.TestOperatorSettings settings) => services
            .AddRepositories()
            .AddChannelOperators(settings)
            .AddScoped<DeliveryProcessingService>(provider => new DeliveryProcessingService(
                provider.GetRequiredService<IDeliveryRepository>(),
                provider.GetRequiredService<ICampaignRepository>(),
                channel => provider.GetKeyedService<IMessageSender>(channel),
                provider.GetRequiredService<IDeliveryStatusJournal>(),
                provider.GetService<TimeProvider>()))
            .AddScoped<IDeliveryProcessingService>(provider => provider.GetRequiredService<DeliveryProcessingService>())
            .AddSingleton<PackCall.Core.ILeaseClock, PostgresLeaseClock>()
            .AddSingleton<IDeliveryStatusJournal, DeliveryStatusJournal>();

        public static IServiceCollection AddChannelOperators(this IServiceCollection services, Hosting.TestOperatorSettings settings)
        {
            services.AddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
            if (settings.Mode == Hosting.TestSenderMode.Inprocess)
                services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email, (provider, key) =>
                    new MockEmailSender(settings.SimulateErrors, provider.GetKeyedService<Func<double>>(key)));
            else
                services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email, (_, _) => new HttpTestEmailSender(settings));
            return services;
        }

        public static IServiceCollection AddTelegramOperator(this IServiceCollection services, Hosting.TelegramOperatorSettings settings,
            (Uri Endpoint, long BotId)? liveBot = null)
        {
            if (settings.LiveChatId is { } chatId && liveBot is { } bot)
                services.AddKeyedSingleton<IMessageSender>(ContactChannel.Telegram, (provider, _) =>
                    new TelegramSender(bot.Endpoint, new PostgresTelegramQuota(provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                        bot.BotId), chatId, provider.GetRequiredService<ILogger<TelegramSender>>()));
            else if (settings.Endpoint is { } endpoint)
                services.AddKeyedSingleton<IMessageSender>(ContactChannel.Telegram, (provider, _) =>
                    new TelegramSender(endpoint, new PostgresTelegramQuota(provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                        botId: 0), logger: provider.GetService<ILogger<TelegramSender>>()));
            else if (settings.LiveChatId is not null)
                services.AddSingleton<IChannelOperatorAvailability>(provider =>
                    new KeyedChannelOperatorAvailability(provider.GetRequiredService<IServiceProviderIsKeyedService>(),
                        telegramLiveConfigured: true));
            return services;
        }
    }
}
