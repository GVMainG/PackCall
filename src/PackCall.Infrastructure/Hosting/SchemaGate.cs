using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Hosting;
using Serilog;

namespace PackCall.Infrastructure.Hosting;

/// <summary>Проверяет схему без записи в БД после инициализации ConsoleLifetime и до запуска служб хоста.</summary>
public sealed class SchemaGate(IDbContextFactory<AppDbContext> factory, IHostApplicationLifetime lifetime,
    ILogger logger, PackCallEnvironment environment) : IHostedLifecycleService
{
    /// <summary>Ждёт готовности схемы и совпадения маркера окружения перед запуском служб.</summary>
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var expected = PackCallConfiguration.Name(environment);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var db = await factory.CreateDbContextAsync(ct);
                    // Маркер читается до ожидания схемы: чужое окружение отказывает сразу при любом состоянии схемы.
                    var marker = await EnvironmentMarker.ReadAsync(db, ct);
                    if (marker is not null && marker != expected)
                        throw new PackCallConfigurationException(
                            $"Database environment marker is '{marker}', but PACKCALL_ENVIRONMENT is '{expected}'.");
                    var known = db.Database.GetMigrations().Order().ToArray();
                    if (known.Length == 0)
                        throw new InvalidOperationException("Нет известных миграций схемы.");
                    var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).Order().ToArray();
                    // Отстающую схему можно дождаться, а неизвестная миграция означает несовместимость с этой сборкой.
                    if (applied.Except(known).Any())
                        throw new InvalidOperationException("Схема содержит неизвестные миграции.");
                    if (applied.SequenceEqual(known))
                    {
                        // Маркер пишет Migrator до старта хостов: отсутствие после готовности схемы — немедленный отказ.
                        if (marker is null)
                            throw new PackCallConfigurationException(
                                $"Database has no environment marker; run Migrator with --confirm-environment={expected}.");
                        logger.Information("Schema ready. Version={SchemaVersion}", known[^1]);
                        return;
                    }
                    logger.Information("Ожидание схемы. Applied={Applied}, Expected={Expected}", applied, known);
                }
                catch (Exception ex) when (ex is Npgsql.NpgsqlException or TimeoutException)
                {
                    // Не пишем детали ошибки БД в журнал, поскольку параметры подключения могут содержать секреты.
                    logger.Warning("Ожидание доступности БД для проверки схемы");
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch
        {
            logger.Error("Schema gate failed or cancelled; application will not start");
            throw;
        }
    }

    /// <summary>Не выполняет действий при запуске: проверка схемы происходит в StartingAsync.</summary>
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий после запуска: проверка схемы уже выполнена в StartingAsync.</summary>
    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий при остановке: шлюз только проверяет схему при запуске.</summary>
    public Task StoppingAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий при остановке служб: шлюз только проверяет схему при запуске.</summary>
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Не выполняет действий после остановки: шлюз только проверяет схему при запуске.</summary>
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;
}
