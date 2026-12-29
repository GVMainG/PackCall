using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Hosting;
using Serilog;

namespace PackCall.Infrastructure.Hosting;

/// <summary>
/// Предоставляет общие операции запуска хостов: загрузку конфигурации, строку подключения, логирование и шлюз схемы.
/// </summary>
public static class PackCallHosting
{
    /// <summary>Загружает конфигурацию из JSON, переменных окружения и аргументов командной строки.</summary>
    public static void LoadConfiguration(ConfigurationManager configuration, string environment, string[] args)
    {
        configuration.Sources.Clear();
        configuration.SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.packcall.json", optional: false, reloadOnChange: false)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables("DOTNET_").AddEnvironmentVariables("ASPNETCORE_")
            .AddEnvironmentVariables().AddCommandLine(args);
    }

    /// <summary>Возвращает строку подключения Postgres; пустое значение даёт InvalidOperationException.</summary>
    public static string ConnectionString(IConfiguration configuration)
    {
        var value = configuration.GetConnectionString("Postgres");
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("ConnectionStrings:Postgres must be configured.");
        return value;
    }

    /// <summary>Настраивает Serilog из конфигурации с метками приложения и воркера.</summary>
    public static IServiceCollection AddPackCallLogging(this IServiceCollection services, IConfiguration configuration,
        string application, string? workerId = null)
    {
        services.AddSerilog((_, logger) => logger.ReadFrom.Configuration(configuration)
            .Enrich.WithProperty("Application", application).Enrich.WithProperty("WorkerId", workerId));
        return services;
    }

    /// <summary>Регистрирует шлюз схемы и последовательный запуск служб хоста.</summary>
    public static IServiceCollection AddSchemaGate(this IServiceCollection services, PackCallEnvironment environment,
        TimeSpan? waitTimeout = null)
    {
        services.AddSingleton(typeof(PackCallEnvironment), environment);
        services.Configure<HostOptions>(options => options.ServicesStartConcurrently = false);
        services.AddHostedService(provider => new SchemaGate(
            provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            provider.GetRequiredService<IHostApplicationLifetime>(),
            provider.GetRequiredService<ILogger>(),
            environment, waitTimeout));
        return services;
    }
}
