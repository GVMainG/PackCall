using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// E08-REQ-20/23: миграция deliveries.operator безопасна на существующих доставках (NULL), повтор безопасен, снимки целы.
[Trait("Category", "Integration")]
[Trait("Module", "Migrations")]
public sealed class DeliveryOperatorMigrationTests : IAsyncLifetime
{
    private const string Previous = "20261220145000_CampaignChannelOperator";
    private const string Candidate = "20261220160000_DeliveryOperator";
    private readonly string _schema = "migration_delivery_operator_" + Guid.NewGuid().ToString("N");
    private readonly string _server = Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES")
        ?? throw new InvalidOperationException("PACKCALL_TEST_POSTGRES must be set.");

    private string ConnectionString => new NpgsqlConnectionStringBuilder(_server)
        { SearchPath = _schema }.ConnectionString;

    public async Task InitializeAsync()
    {
        await SqlAsync($"""CREATE SCHEMA "{_schema}" """, _server);
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync(Previous);
    }

    public async Task DisposeAsync() => await SqlAsync($"""DROP SCHEMA IF EXISTS "{_schema}" CASCADE""", _server);

    [Fact]
    public async Task PreservesExistingDeliveriesSnapshotsAndJournalAndCanBeAppliedAgain()
    {
        await SqlAsync("""
            INSERT INTO contacts (id, display_name, created_at, updated_at)
            VALUES ('00000000-0000-0000-0000-000000000001', 'user@example.test', '2026-01-01Z', '2026-01-01Z'),
                   ('00000000-0000-0000-0000-000000000003', 'other@example.test', '2026-01-01Z', '2026-01-01Z');
            INSERT INTO contact_channels (id, contact_id, channel, address)
            VALUES ('00000000-0000-0000-0000-000000000002', '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test'),
                   ('00000000-0000-0000-0000-000000000004', '00000000-0000-0000-0000-000000000003', 'email', 'other@example.test');
            INSERT INTO campaigns (id, name, message_text, status, created_at, updated_at, started_at, completed_at) VALUES
                ('00000000-0000-0000-0000-000000000010', 'active', 'message', 1, '2026-01-01Z', '2026-02-01Z', '2026-02-01Z', NULL),
                ('00000000-0000-0000-0000-000000000012', 'completed', 'message', 2, '2026-01-01Z', '2026-04-01Z', '2026-02-01Z', '2026-04-01Z');
            INSERT INTO campaign_contacts (campaign_id, contact_id) VALUES
                ('00000000-0000-0000-0000-000000000010', '00000000-0000-0000-0000-000000000001'),
                ('00000000-0000-0000-0000-000000000010', '00000000-0000-0000-0000-000000000003'),
                ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000001');
            INSERT INTO campaign_channels (campaign_id, channel, operator) VALUES
                ('00000000-0000-0000-0000-000000000010', 'email', NULL),
                ('00000000-0000-0000-0000-000000000012', 'email', 'EmailMockAgnostic');
            INSERT INTO deliveries (id, campaign_id, contact_id, channel, address_snapshot, delivery_status, created_at, updated_at, completed_at, worker_id, lock_expires_at) VALUES
                ('00000000-0000-0000-0000-000000000020', '00000000-0000-0000-0000-000000000010',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 0, '2026-01-01Z', '2026-02-01Z', NULL, NULL, NULL),
                ('00000000-0000-0000-0000-000000000021', '00000000-0000-0000-0000-000000000010',
                    '00000000-0000-0000-0000-000000000003', 'email', 'other@example.test', 1, '2026-01-01Z', '2026-03-01Z', NULL, 'worker', '2026-03-01Z'),
                ('00000000-0000-0000-0000-000000000022', '00000000-0000-0000-0000-000000000012',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 2, '2026-01-01Z', '2026-04-01Z', '2026-04-01Z', NULL, NULL);
            INSERT INTO delivery_status_journal (campaign_id, delivery_id, previous_status, new_status, occurred_at, operator_result)
            VALUES ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000022', 1, 2, '2026-04-01Z', 'AcceptedByProvider');
            """);

        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Candidate);
        await migrator.MigrateAsync(Candidate);

        Assert.Equal(Candidate, (await db.Database.GetAppliedMigrationsAsync()).Last());
        // Чтение через SQL: текущая модель содержит колонки более поздних миграций, которых в этой схеме ещё нет.
        var deliveries = new List<(string? Operator, string? Address, int Status, string? Worker, DateTime? LockExpires, DateTime? Completed)>();
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT operator, address_snapshot, delivery_status, worker_id, lock_expires_at, completed_at FROM deliveries ORDER BY id",
                connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                deliveries.Add((
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                    reader.IsDBNull(5) ? null : reader.GetDateTime(5)));
        }
        Assert.Equal(3, deliveries.Count);
        // Без backfill старых строк: legacy NULL-маршрут сохраняется.
        Assert.All(deliveries, delivery => Assert.Null(delivery.Operator));
        Assert.Equal(new[] { "user@example.test", "other@example.test", "user@example.test" },
            deliveries.Select(delivery => delivery.Address));
        Assert.Equal(new[] { 0, 1, 2 }, deliveries.Select(delivery => delivery.Status));
        Assert.Equal("worker", deliveries[1].Worker);
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), deliveries[1].LockExpires);
        Assert.Equal(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), deliveries[2].Completed);
        Assert.Equal(1L, await SqlAsync("SELECT count(*) FROM delivery_status_journal WHERE new_status = 2"));
        Assert.Equal("character varying|64|YES", await SqlAsync("""
            SELECT data_type || '|' || character_maximum_length || '|' || is_nullable
            FROM information_schema.columns
            WHERE table_name = 'deliveries' AND column_name = 'operator'
            """));
        // Индексы и unique-ограничение доставок не изменились.
        Assert.Equal(1L, await SqlAsync("""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'deliveries' AND indexname = 'ix_deliveries_campaign_contact_channel'
            """));
    }

    private AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(ConnectionString).Options);

    private async Task<object?> SqlAsync(string sql, string? connectionString = null)
    {
        await using var connection = new NpgsqlConnection(connectionString ?? ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }
}
