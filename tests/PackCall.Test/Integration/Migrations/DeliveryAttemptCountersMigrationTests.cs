using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #148 (3.1): миграция счётчиков попыток, номера перехода и времени повтора не выдумывает историю существующих строк.
[Trait("Category", "Integration")]
[Trait("Module", "Migrations")]
public sealed class DeliveryAttemptCountersMigrationTests : IAsyncLifetime
{
    private const string Previous = "20261229091048_CampaignIdempotency";
    private const string Candidate = "20261229130121_DeliveryAttemptCounters";
    private readonly string _schema = "migration_delivery_attempt_counters_" + Guid.NewGuid().ToString("N");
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
    public async Task PreservesExistingRowsWithoutInventedHistoryAndCanBeAppliedAgain()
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
                ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000001'),
                ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000003');
            INSERT INTO campaign_channels (campaign_id, channel, operator) VALUES
                ('00000000-0000-0000-0000-000000000010', 'email', NULL),
                ('00000000-0000-0000-0000-000000000012', 'email', 'EmailMockAgnostic');
            INSERT INTO deliveries (id, campaign_id, contact_id, channel, address_snapshot, delivery_status, created_at, updated_at, completed_at, worker_id, lock_expires_at) VALUES
                ('00000000-0000-0000-0000-000000000020', '00000000-0000-0000-0000-000000000010',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 0, '2026-01-01Z', '2026-02-01Z', NULL, NULL, NULL),
                ('00000000-0000-0000-0000-000000000021', '00000000-0000-0000-0000-000000000010',
                    '00000000-0000-0000-0000-000000000003', 'email', 'other@example.test', 1, '2026-01-01Z', '2026-03-01Z', NULL, 'worker', '2026-03-01Z'),
                ('00000000-0000-0000-0000-000000000022', '00000000-0000-0000-0000-000000000012',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 2, '2026-01-01Z', '2026-04-01Z', '2026-04-01Z', NULL, NULL),
                ('00000000-0000-0000-0000-000000000023', '00000000-0000-0000-0000-000000000012',
                    '00000000-0000-0000-0000-000000000003', 'email', 'other@example.test', -1, '2026-01-01Z', '2026-04-01Z', '2026-04-01Z', NULL, NULL);
            INSERT INTO delivery_status_journal (campaign_id, delivery_id, previous_status, new_status, occurred_at, operator_result) VALUES
                ('00000000-0000-0000-0000-000000000010', '00000000-0000-0000-0000-000000000021', 0, 1, '2026-03-01Z', NULL),
                ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000022', 1, 2, '2026-04-01Z', 'AcceptedByProvider');
            """);

        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Candidate);
        await migrator.MigrateAsync(Candidate);

        Assert.Equal(Candidate, (await db.Database.GetAppliedMigrationsAsync()).Last());
        // Чтение через SQL: текущая модель содержит колонки более поздних миграций, которых в этой схеме ещё нет.
        var deliveries = new List<(int Status, string? Address, string? Worker, DateTime? LockExpires, DateTime? Completed,
            int AttemptCount, int UnknownCount, int TransitionCount, DateTime? NextAttempt)>();
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT delivery_status, address_snapshot, worker_id, lock_expires_at, completed_at,
                       attempt_count, unknown_count, transition_count, next_attempt_at
                FROM deliveries ORDER BY id
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                deliveries.Add((
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                    reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                    reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetDateTime(8)));
        }
        Assert.Equal(4, deliveries.Count);
        Assert.Equal(new[] { 0, 1, 2, -1 }, deliveries.Select(delivery => delivery.Status));
        Assert.Equal(new[] { "user@example.test", "other@example.test", "user@example.test", "other@example.test" },
            deliveries.Select(delivery => delivery.Address));
        Assert.Equal("worker", deliveries[1].Worker);
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), deliveries[1].LockExpires);
        Assert.Equal(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), deliveries[2].Completed);
        // Старые строки не получают выдуманную историю: счётчики с нуля, повтор не назначен.
        Assert.All(deliveries, delivery =>
        {
            Assert.Equal(0, delivery.AttemptCount);
            Assert.Equal(0, delivery.UnknownCount);
            Assert.Equal(0, delivery.TransitionCount);
            Assert.Null(delivery.NextAttempt);
        });
        // Журнал сохранён целиком; номера переходов и попыток у прежних записей отсутствуют.
        Assert.Equal(2L, await SqlAsync("SELECT count(*) FROM delivery_status_journal"));
        Assert.Equal(0L, await SqlAsync("SELECT count(*) FROM delivery_status_journal WHERE transition_no IS NOT NULL OR attempt_no IS NOT NULL"));
        Assert.Equal("integer|NO|0", await SqlAsync("""
            SELECT data_type || '|' || is_nullable || '|' || column_default
            FROM information_schema.columns
            WHERE table_name = 'deliveries' AND column_name = 'attempt_count'
            """));
        Assert.Equal("integer|NO|0", await SqlAsync("""
            SELECT data_type || '|' || is_nullable || '|' || column_default
            FROM information_schema.columns
            WHERE table_name = 'deliveries' AND column_name = 'unknown_count'
            """));
        Assert.Equal("integer|NO|0", await SqlAsync("""
            SELECT data_type || '|' || is_nullable || '|' || column_default
            FROM information_schema.columns
            WHERE table_name = 'deliveries' AND column_name = 'transition_count'
            """));
        Assert.Equal("timestamp with time zone|YES", await SqlAsync("""
            SELECT data_type || '|' || is_nullable
            FROM information_schema.columns
            WHERE table_name = 'deliveries' AND column_name = 'next_attempt_at'
            """));
        Assert.Equal("integer|YES", await SqlAsync("""
            SELECT data_type || '|' || is_nullable
            FROM information_schema.columns
            WHERE table_name = 'delivery_status_journal' AND column_name = 'transition_no'
            """));
        Assert.Equal("integer|YES", await SqlAsync("""
            SELECT data_type || '|' || is_nullable
            FROM information_schema.columns
            WHERE table_name = 'delivery_status_journal' AND column_name = 'attempt_no'
            """));
        // Индексы захвата и журнала не изменились.
        Assert.Equal(1L, await SqlAsync("""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'deliveries' AND indexname = 'ix_deliveries_status_id'
            """));
        Assert.Equal(1L, await SqlAsync("""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'delivery_status_journal' AND indexname = 'ix_delivery_status_journal_delivery_occurred_at'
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
