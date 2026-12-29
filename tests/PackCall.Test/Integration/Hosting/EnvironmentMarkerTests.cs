using System.Data;
using FakeItEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using PackCall.Core.Hosting;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using Serilog;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Hosting")]
public sealed class EnvironmentMarkerTests : IAsyncLifetime
{
    private const string BeforeMarker = "20261217140645_TelegramBotQuota";
    private const string MarkerMigration = "20261220124053_EnvironmentMarker";
    private readonly string _schema = "environment_marker_test_" + Guid.NewGuid().ToString("N");
    private readonly string _server = Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES")
        ?? throw new InvalidOperationException("PACKCALL_TEST_POSTGRES must be set.");

    private string ConnectionString => new NpgsqlConnectionStringBuilder(_server) { SearchPath = _schema }.ConnectionString;

    public async Task InitializeAsync() => await SqlAsync($"CREATE SCHEMA \"{_schema}\"", _server);

    public async Task DisposeAsync() => await SqlAsync($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", _server);

    [PostgresFact]
    public async Task FreshDatabase_BindsAutomaticallyAndStaysSingleRow()
    {
        await using var db = Context();
        await EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, null, CancellationToken.None);
        Assert.Equal("test", await EnvironmentMarker.ReadAsync(db, CancellationToken.None));
        Assert.Contains(MarkerMigration, await db.Database.GetAppliedMigrationsAsync());
        await EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, null, CancellationToken.None);
        Assert.Equal(1L, await SqlAsync("SELECT count(*) FROM packcall_environment"));
    }

    [PostgresFact]
    public async Task ExistingWithoutMarker_RequiresExplicitConfirmationBeforeAnyChange()
    {
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync(BeforeMarker);
        var history = (await db.Database.GetAppliedMigrationsAsync()).Order().ToArray();

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, null, CancellationToken.None));
        Assert.Contains("--confirm-environment=test", error.Message);
        Assert.Equal(history, (await db.Database.GetAppliedMigrationsAsync()).Order().ToArray());
        Assert.Null(await EnvironmentMarker.ReadAsync(db, CancellationToken.None));

        // Подтверждение другого окружения не закрепляет маркер.
        await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, "prod", CancellationToken.None));
        Assert.Null(await EnvironmentMarker.ReadAsync(db, CancellationToken.None));

        await EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, " TEST ", CancellationToken.None);
        Assert.Equal("test", await EnvironmentMarker.ReadAsync(db, CancellationToken.None));
        Assert.Contains(MarkerMigration, await db.Database.GetAppliedMigrationsAsync());
    }

    [PostgresFact]
    public async Task ForeignMarker_RejectsAlwaysEvenWithConfirmation()
    {
        await using var db = Context();
        await EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, null, CancellationToken.None);
        var history = (await db.Database.GetAppliedMigrationsAsync()).Order().ToArray();

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => EnvironmentMarker.BindAsync(db, PackCallEnvironment.Prod, "prod", CancellationToken.None));
        Assert.Contains("test", error.Message);
        Assert.Contains("prod", error.Message);
        Assert.Equal("test", await EnvironmentMarker.ReadAsync(db, CancellationToken.None));
        Assert.Equal(history, (await db.Database.GetAppliedMigrationsAsync()).Order().ToArray());
    }

    [PostgresFact]
    public async Task SchemaGate_RejectsMissingMarkerImmediately()
    {
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync();
        var gate = Gate(PackCallEnvironment.Test);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => gate.StartingAsync(deadline.Token));
        Assert.Contains("--confirm-environment=test", error.Message);
    }

    [PostgresFact]
    public async Task SchemaGate_RejectsForeignMarkerImmediately()
    {
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync();
        await SqlAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('prod', clock_timestamp())");
        var gate = Gate(PackCallEnvironment.Test);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => gate.StartingAsync(deadline.Token));
        Assert.Contains("prod", error.Message);
        Assert.Contains("test", error.Message);
    }

    [PostgresFact]
    public async Task SchemaGate_RejectsForeignMarkerBeforeSchemaWait()
    {
        // Отстающая схема: чужой маркер обязан отказывать сразу, а не через 60 с ожидания схемы.
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync(BeforeMarker);
        await SqlAsync("CREATE TABLE packcall_environment (environment text PRIMARY KEY, bound_at timestamptz NOT NULL)");
        await SqlAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('prod', clock_timestamp())");
        var gate = Gate(PackCallEnvironment.Test);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => gate.StartingAsync(deadline.Token));
        Assert.Contains("prod", error.Message);
        Assert.Contains("test", error.Message);
        Assert.False(deadline.IsCancellationRequested);
    }

    [PostgresFact]
    public async Task SchemaGate_AcceptsMatchingMarker()
    {
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync();
        await SqlAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('test', clock_timestamp())");
        var gate = Gate(PackCallEnvironment.Test);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await gate.StartingAsync(deadline.Token).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [PostgresFact]
    public async Task AmbiguousMarker_RejectsReadBindAndSchemaGateWithoutChangingData()
    {
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync();
        await SqlAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('test', clock_timestamp())");
        await SqlAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('prod', clock_timestamp())");
        var history = (await db.Database.GetAppliedMigrationsAsync()).Order().ToArray();
        var rows = await MarkerRowsAsync();
        Assert.Equal(new[] { "prod", "test" }, rows);

        var readError = await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => EnvironmentMarker.ReadAsync(db, CancellationToken.None));
        Assert.Contains("multiple environment markers", readError.Message);
        Assert.Contains("test", readError.Message);
        Assert.Contains("prod", readError.Message);

        var bindError = await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, "test", CancellationToken.None));
        Assert.Contains("multiple environment markers", bindError.Message);

        var gate = Gate(PackCallEnvironment.Test);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var gateError = await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => gate.StartingAsync(deadline.Token));
        Assert.Contains("multiple environment markers", gateError.Message);
        Assert.False(deadline.IsCancellationRequested);

        Assert.Equal(rows, await MarkerRowsAsync());
        Assert.Equal(history, (await db.Database.GetAppliedMigrationsAsync()).Order().ToArray());
    }

    [PostgresFact]
    public async Task FailedFreshMigration_DoesNotLeaveEnvironmentMarker()
    {
        await SqlAsync("CREATE TABLE campaigns (id uuid PRIMARY KEY)");
        await using var db = Context();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, null, CancellationToken.None));

        Assert.IsNotType<PackCallConfigurationException>(error);
        Assert.Null(await EnvironmentMarker.ReadAsync(db, CancellationToken.None));
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await MarkerRowsIfTableExistsAsync());

        await SqlAsync("DROP TABLE campaigns");
        await EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, null, CancellationToken.None);
        Assert.Equal(new[] { "test" }, await MarkerRowsAsync());
    }

    [PostgresFact]
    public async Task WaitingBind_DoesNotInheritShortCommandTimeoutForBlockingLock()
    {
        await using var seed = Context();
        await seed.GetService<IMigrator>().MigrateAsync();
        await using var holder = await AcquireExternalLockAsync(ConnectionString);
        var released = false;
        try
        {
            await using var db = Context(commandTimeout: 1);
            var bind = EnvironmentMarker.BindAsync(db, PackCallEnvironment.Test, "test", CancellationToken.None);
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Assert.False(bind.IsCompleted, "Bind must keep waiting for the schema advisory lock instead of timing out.");

            await ReleaseExternalLockAsync(holder);
            released = true;
            await bind.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(new[] { "test" }, await MarkerRowsAsync());
            Assert.Contains(MarkerMigration, await db.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            if (!released && holder.State == ConnectionState.Open)
            {
                try { await ReleaseExternalLockAsync(holder); }
                catch { /* Соединение закроется и снимет сессионную блокировку. */ }
            }
        }
    }

    [PostgresFact]
    public async Task ConcurrentBindings_AreSerializedBySchemaAdvisoryLockAndLeaveSingleWinner()
    {
        await using var seed = Context();
        await seed.GetService<IMigrator>().MigrateAsync();
        var history = (await seed.Database.GetAppliedMigrationsAsync()).Order().ToArray();
        var suffix = Guid.NewGuid().ToString("N");
        var testApplication = "environment-marker-test-" + suffix;
        var prodApplication = "environment-marker-prod-" + suffix;
        await using var holder = await AcquireExternalLockAsync(ConnectionString);
        var released = false;
        Task? testTask = null;
        Task? prodTask = null;
        await using var testDb = Context(applicationName: testApplication);
        await using var prodDb = Context(applicationName: prodApplication);
        try
        {
            testTask = EnvironmentMarker.BindAsync(testDb, PackCallEnvironment.Test, "test", CancellationToken.None);
            prodTask = EnvironmentMarker.BindAsync(prodDb, PackCallEnvironment.Prod, "prod", CancellationToken.None);

            await WaitForSessionsAsync(holder, testApplication, prodApplication, TimeSpan.FromSeconds(15));
            Assert.False(testTask.IsCompleted, "test participant must wait for the external advisory lock.");
            Assert.False(prodTask.IsCompleted, "prod participant must wait for the external advisory lock.");
            await Task.Delay(TimeSpan.FromMilliseconds(150));
            Assert.False(testTask.IsCompleted, "test participant completed while the external advisory lock was held.");
            Assert.False(prodTask.IsCompleted, "prod participant completed while the external advisory lock was held.");

            await ReleaseExternalLockAsync(holder);
            released = true;
            var testOutcome = await SettleAsync(testTask, TimeSpan.FromSeconds(30));
            var prodOutcome = await SettleAsync(prodTask, TimeSpan.FromSeconds(30));

            Assert.Equal(1, (testOutcome is null ? 1 : 0) + (prodOutcome is null ? 1 : 0));
            var winner = testOutcome is null ? "test" : "prod";
            var loser = winner == "test" ? "prod" : "test";
            var failure = testOutcome ?? prodOutcome;
            Assert.NotNull(failure);
            var configError = Assert.IsType<PackCallConfigurationException>(failure);
            Assert.Contains($"Database is bound to PACKCALL_ENVIRONMENT={winner}", configError.Message);
            Assert.Contains($"but this host requires {loser}", configError.Message);

            Assert.Equal(new[] { winner }, await MarkerRowsAsync());
            Assert.Equal(history, (await seed.Database.GetAppliedMigrationsAsync()).Order().ToArray());
        }
        finally
        {
            if (!released && holder.State == ConnectionState.Open)
            {
                try { await ReleaseExternalLockAsync(holder); }
                catch { /* Соединение закроется и снимет сессионную блокировку. */ }
            }
            if (testTask is not null) await SettleAsync(testTask, TimeSpan.FromSeconds(5));
            if (prodTask is not null) await SettleAsync(prodTask, TimeSpan.FromSeconds(5));
        }
    }

    private SchemaGate Gate(PackCallEnvironment environment)
    {
        var factory = new MarkerContextFactory(ConnectionString);
        var lifetime = A.Fake<IHostApplicationLifetime>();
        A.CallTo(() => lifetime.ApplicationStopping).Returns(CancellationToken.None);
        var logger = new LoggerConfiguration().CreateLogger();
        return new SchemaGate(factory, lifetime, logger, environment);
    }

    private AppDbContext Context(string? applicationName = null, int? commandTimeout = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
        if (applicationName is not null) builder.ApplicationName = applicationName;
        return new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(builder.ConnectionString, postgres =>
            {
                if (commandTimeout is not null) postgres.CommandTimeout(commandTimeout.Value);
            }).Options);
    }

    private sealed class MarkerContextFactory(string connectionString) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString).Options);
    }

    private async Task<object?> SqlAsync(string sql, string? connectionString = null)
    {
        await using var connection = new NpgsqlConnection(connectionString ?? ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    private async Task<List<string>> MarkerRowsAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT environment FROM packcall_environment ORDER BY environment", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    private async Task<List<string>> MarkerRowsIfTableExistsAsync()
    {
        var table = await SqlAsync("SELECT to_regclass('packcall_environment')::text");
        return table is null ? [] : await MarkerRowsAsync();
    }

    private async Task<NpgsqlConnection> AcquireExternalLockAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        try
        {
            await using var command = new NpgsqlCommand(
                "SELECT pg_try_advisory_lock(hashtext('packcall_environment'), hashtext(current_schema()))",
                connection);
            Assert.True((bool)(await command.ExecuteScalarAsync())!,
                "The test must acquire the schema-scoped advisory lock before starting the race.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ReleaseExternalLockAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_unlock(hashtext('packcall_environment'), hashtext(current_schema()))",
            connection);
        Assert.True((bool)(await command.ExecuteScalarAsync())!,
            "The test must release the schema-scoped advisory lock it holds.");
    }

    private static async Task WaitForSessionsAsync(NpgsqlConnection holder, string first, string second, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!deadline.IsCancellationRequested)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(DISTINCT application_name) FROM pg_stat_activity " +
                "WHERE datname = current_database() AND application_name IN (@first, @second)",
                holder);
            command.Parameters.AddWithValue("first", first);
            command.Parameters.AddWithValue("second", second);
            var count = Convert.ToInt64(await command.ExecuteScalarAsync());
            if (count == 2) return;
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        Assert.Fail($"Both BindAsync sessions ({first}, {second}) did not appear in pg_stat_activity within {timeout}.");
    }

    private static async Task<Exception?> SettleAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout);
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }
}
