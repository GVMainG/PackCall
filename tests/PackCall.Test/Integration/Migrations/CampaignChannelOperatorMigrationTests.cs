using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// E08-REQ-19 (отложен): миграция добавляет nullable-ключ без backfill и не трогает существующие данные.
[Trait("Category", "Integration")]
[Trait("Module", "Migrations")]
public sealed class CampaignChannelOperatorMigrationTests : IAsyncLifetime
{
    private const string Previous = "20261220124053_EnvironmentMarker";
    private const string Candidate = "20261220145000_CampaignChannelOperator";
    private const string Beta4 = "20261230211639_RetryChainConfirmation";
    private readonly string _schema = "migration_route_test_" + Guid.NewGuid().ToString("N");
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
    public async Task PreservesExistingCampaignsSnapshotsAndJournalAndCanBeAppliedAgain()
    {
        await SqlAsync("""
            INSERT INTO contacts (id, display_name, created_at, updated_at)
            VALUES ('00000000-0000-0000-0000-000000000001', 'user@example.test', '2026-01-01Z', '2026-01-01Z');
            INSERT INTO contact_channels (id, contact_id, channel, address)
            VALUES ('00000000-0000-0000-0000-000000000002', '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test');
            INSERT INTO campaigns (id, name, message_text, status, created_at, updated_at, started_at, completed_at) VALUES
                ('00000000-0000-0000-0000-000000000010', 'active', 'message', 1, '2026-01-01Z', '2026-02-01Z', '2026-02-01Z', NULL),
                ('00000000-0000-0000-0000-000000000011', 'paused', 'message', 4, '2026-01-01Z', '2026-03-01Z', '2026-02-01Z', NULL),
                ('00000000-0000-0000-0000-000000000012', 'completed', 'message', 2, '2026-01-01Z', '2026-04-01Z', '2026-02-01Z', '2026-04-01Z');
            INSERT INTO campaign_contacts (campaign_id, contact_id) VALUES
                ('00000000-0000-0000-0000-000000000010', '00000000-0000-0000-0000-000000000001'),
                ('00000000-0000-0000-0000-000000000011', '00000000-0000-0000-0000-000000000001'),
                ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000001');
            INSERT INTO campaign_channels (campaign_id, channel) VALUES
                ('00000000-0000-0000-0000-000000000010', 'email'),
                ('00000000-0000-0000-0000-000000000011', 'email'),
                ('00000000-0000-0000-0000-000000000012', 'email');
            INSERT INTO deliveries (id, campaign_id, contact_id, channel, address_snapshot, delivery_status, created_at, updated_at, completed_at) VALUES
                ('00000000-0000-0000-0000-000000000020', '00000000-0000-0000-0000-000000000010',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 0, '2026-01-01Z', '2026-02-01Z', NULL),
                ('00000000-0000-0000-0000-000000000021', '00000000-0000-0000-0000-000000000011',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 0, '2026-01-01Z', '2026-03-01Z', NULL),
                ('00000000-0000-0000-0000-000000000022', '00000000-0000-0000-0000-000000000012',
                    '00000000-0000-0000-0000-000000000001', 'email', 'user@example.test', 2, '2026-01-01Z', '2026-04-01Z', '2026-04-01Z');
            INSERT INTO delivery_status_journal (campaign_id, delivery_id, previous_status, new_status, occurred_at, operator_result)
            VALUES ('00000000-0000-0000-0000-000000000012', '00000000-0000-0000-0000-000000000022', 1, 2, '2026-04-01Z', 'AcceptedByProvider');
            """);

        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Candidate);
        await migrator.MigrateAsync(Candidate);

        Assert.Equal(Candidate, (await db.Database.GetAppliedMigrationsAsync()).Last());
        // Проекция без колонок идемпотентности: они появляются позже проверяемой миграции.
        var campaigns = await db.Campaigns.AsNoTracking().OrderBy(campaign => campaign.Id)
            .Select(campaign => new { campaign.Id, campaign.Status, campaign.StartedAt, campaign.CompletedAt })
            .ToArrayAsync();
        Assert.Equal(3, campaigns.Length);
        Assert.Equal(new[] { 1, 4, 2 }, campaigns.Select(campaign => (int)campaign.Status));
        Assert.NotNull(campaigns[0].StartedAt);
        Assert.Null(campaigns[0].CompletedAt);
        Assert.NotNull(campaigns[2].CompletedAt);
        Assert.Equal(3, await db.CampaignContacts.CountAsync());
        var routes = await db.CampaignChannels.AsNoTracking().OrderBy(route => route.CampaignId).ToArrayAsync();
        Assert.Equal(3, routes.Length);
        Assert.All(routes, route => Assert.Null(route.Operator));
        // Проекция без deliveries.operator: колонка появляется позже проверяемой миграции.
        var deliveries = await db.Deliveries.AsNoTracking().OrderBy(delivery => delivery.Id)
            .Select(delivery => new { delivery.Id, delivery.AddressSnapshot, delivery.DeliveryStatus })
            .ToArrayAsync();
        Assert.Equal(3, deliveries.Length);
        Assert.All(deliveries, delivery => Assert.Equal("user@example.test", delivery.AddressSnapshot));
        Assert.Equal(new[] { 0, 0, 2 }, deliveries.Select(delivery => (int)delivery.DeliveryStatus));
        Assert.Equal(1L, await SqlAsync("SELECT count(*) FROM delivery_status_journal WHERE new_status = 2"));
        Assert.Equal("character varying|64|YES", await SqlAsync("""
            SELECT data_type || '|' || character_maximum_length || '|' || is_nullable
            FROM information_schema.columns
            WHERE table_name = 'campaign_channels' AND column_name = 'operator'
            """));
    }

    private AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(ConnectionString).Options);

    [Fact]
    public async Task TelegramUpgradePreservesExistingCampaignAndBotPause()
    {
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Beta4);
        await SqlAsync("""
            INSERT INTO campaigns (id, name, message_text, status, created_at, updated_at, started_at, expires_at)
            VALUES ('00000000-0000-0000-0000-000000000010', 'active', 'original', 1,
                '2026-01-01Z', '2026-01-01Z', '2026-01-01Z', '2026-01-02Z');
            INSERT INTO telegram_bot_quotas (bot_id, next_request_at)
            VALUES (123, clock_timestamp() + interval '36 hours');
            """);

        await migrator.MigrateAsync();
        await migrator.MigrateAsync();

        var campaign = await db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal("original", campaign.MessageText);
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), campaign.ExpiresAt);
        Assert.Equal(0m, campaign.TelegramBudgetStars);
        Assert.Equal(0m, campaign.TelegramReservedStars);
        Assert.Equal(true, await SqlAsync("""
            SELECT next_request_at = limited_until AND limited_until > clock_timestamp() + interval '35 hours'
               AND consecutive_failures = 0 AND probe_id IS NULL
            FROM telegram_bot_quotas WHERE bot_id = 123
            """));
    }

    private async Task<object?> SqlAsync(string sql, string? connectionString = null)
    {
        await using var connection = new NpgsqlConnection(connectionString ?? ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }
}
