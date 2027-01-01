using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Migrations")]
public sealed class TelegramSubscriptionMigrationTests : IAsyncLifetime
{
    private const string Previous = "20270101103416_TelegramRegistration";
    private const string Current = "20270101112259_TelegramSubscription";
    private readonly string _schema = "subscription_migration_" + Guid.NewGuid().ToString("N");
    private readonly string _server = Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES")!;
    private string ConnectionString => new NpgsqlConnectionStringBuilder(_server) { SearchPath = _schema }.ConnectionString;

    public async Task InitializeAsync()
    {
        await SqlAsync($"CREATE SCHEMA \"{_schema}\"", _server);
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync(Previous);
    }

    public async Task DisposeAsync() => await SqlAsync($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", _server);

    [PostgresFact]
    public async Task ExistingConfirmationRemainsSubscribed()
    {
        var contactId = Guid.NewGuid();
        await SqlAsync($"""
            INSERT INTO telegram_registration_sessions
                (id, bot_id, chat_id, code_attempts, contact_id, confirmed_at, created_at, updated_at)
            VALUES (gen_random_uuid(), 777, 12345, 0, '{contactId}', clock_timestamp(), clock_timestamp(), clock_timestamp())
            """);

        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync(Current);
        await db.GetService<IMigrator>().MigrateAsync(Current);

        var session = await db.TelegramRegistrationSessions.SingleAsync();
        Assert.Equal(contactId, session.ContactId);
        Assert.NotNull(session.ConfirmedAt);
        Assert.Null(session.UnsubscribedAt);
        Assert.Equal([Previous, Current], (await db.Database.GetAppliedMigrationsAsync()).TakeLast(2).ToArray());
    }

    private AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(ConnectionString).Options);

    private async Task SqlAsync(string sql, string? connectionString = null)
    {
        await using var connection = new NpgsqlConnection(connectionString ?? ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}