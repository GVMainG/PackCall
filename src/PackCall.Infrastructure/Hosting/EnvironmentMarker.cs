using Microsoft.EntityFrameworkCore;
using Npgsql;
using PackCall.Core.Hosting;

namespace PackCall.Infrastructure.Hosting;

/// <summary>Маркер окружения БД (таблица packcall_environment). Пишет только Migrator; хосты лишь сверяют.</summary>
public static class EnvironmentMarker
{
    private const string TryLockSql =
        "SELECT pg_try_advisory_lock(hashtext('packcall_environment'), hashtext(current_schema())) AS \"Value\"";
    private const string UnlockSql =
        "SELECT pg_advisory_unlock(hashtext('packcall_environment'), hashtext(current_schema())) AS \"Value\"";

    /// <summary>Читает маркер окружения БД или null; несколько маркеров дают PackCallConfigurationException.</summary>
    public static async Task<string?> ReadAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            var markers = await db.Database
                .SqlQueryRaw<string>("SELECT environment AS \"Value\" FROM packcall_environment")
                .ToArrayAsync(ct);
            return markers.Length switch
            {
                0 => null,
                1 => markers[0],
                _ => throw new PackCallConfigurationException(
                    $"Database has multiple environment markers ({string.Join(", ", markers)}), " +
                    "but exactly one is required. Remove the extra rows before starting hosts.")
            };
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
        var database = db.Database;
        await database.OpenConnectionAsync(ct);
        var lockTaken = false;
        try
        {
            // Сериализуем все проверки, миграцию и запись маркера между экземплярами Migrator в пределах схемы.
            while (!(lockTaken = await database.SqlQueryRaw<bool>(TryLockSql).SingleAsync(ct)))
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);

            var existing = (await database.GetAppliedMigrationsAsync(ct)).Any();
            var marker = existing ? await ReadAsync(db, ct) : null;
            if (marker is not null && marker != name)
                throw Mismatch(marker, name);
            if (marker is null && existing && !(PackCallConfiguration.TryParse(confirmEnvironment, out var confirmed) && confirmed == environment))
                throw new PackCallConfigurationException(
                    $"Database has no environment marker; run Migrator with --confirm-environment={name} to bind it.");

            await database.MigrateAsync(ct);

            await using var transaction = await database.BeginTransactionAsync(ct);
            await database.ExecuteSqlRawAsync("LOCK TABLE packcall_environment IN SHARE ROW EXCLUSIVE MODE", ct);
            var current = await ReadAsync(db, ct);
            if (current is not null && current != name)
                throw Mismatch(current, name);
            if (current is null)
                await database.ExecuteSqlRawAsync(
                    "INSERT INTO packcall_environment (environment, bound_at) VALUES ({0}, clock_timestamp())",
                    new object[] { name }, ct);
            await transaction.CommitAsync(ct);
        }
        finally
        {
            try
            {
                if (lockTaken)
                    await database.SqlQueryRaw<bool>(UnlockSql).SingleAsync(CancellationToken.None);
            }
            finally
            {
                await database.CloseConnectionAsync();
            }
        }
    }

    /// <summary>Создаёт исключение несовпадения маркера окружения с требуемым.</summary>
    private static PackCallConfigurationException Mismatch(string marker, string required) =>
        new($"Database is bound to PACKCALL_ENVIRONMENT={marker}, but this host requires {required}. " +
            "Automatic rebinding is not allowed.");
}
