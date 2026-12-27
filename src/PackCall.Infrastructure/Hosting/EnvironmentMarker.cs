using Microsoft.EntityFrameworkCore;
using Npgsql;
using PackCall.Core.Hosting;

namespace PackCall.Infrastructure.Hosting;

/// <summary>Маркер окружения БД (таблица packcall_environment). Пишет только Migrator; хосты лишь сверяют.</summary>
public static class EnvironmentMarker
{
    public static async Task<string?> ReadAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            return await db.Database.SqlQueryRaw<string>("SELECT environment AS \"Value\" FROM packcall_environment")
                .SingleOrDefaultAsync(ct);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Схема до маркера: таблицы ещё нет, маркер не закреплён.
            return null;
        }
    }

    /// <summary>Привязывает БД к окружению перед применением миграций. Свежая БД закрепляется автоматически;
    /// существующая без маркера — только с явным подтверждением; несовпадение маркера — отказ всегда.</summary>
    public static async Task BindAsync(AppDbContext db, PackCallEnvironment environment, string? confirmEnvironment, CancellationToken ct)
    {
        var name = PackCallConfiguration.Name(environment);
        var existing = (await db.Database.GetAppliedMigrationsAsync(ct)).Any();
        var marker = existing ? await ReadAsync(db, ct) : null;
        if (marker is not null && marker != name)
            throw new PackCallConfigurationException(
                $"Database is bound to PACKCALL_ENVIRONMENT={marker}, but this host requires {name}. Automatic rebinding is not allowed.");
        if (marker is null && existing && !(PackCallConfiguration.TryParse(confirmEnvironment, out var confirmed) && confirmed == environment))
            throw new PackCallConfigurationException(
                $"Database has no environment marker; run Migrator with --confirm-environment={name} to bind it.");
        await db.Database.MigrateAsync(ct);
        if (marker is null)
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO packcall_environment (environment, bound_at) VALUES ({0}, clock_timestamp())",
                new object[] { name }, ct);
    }
}
