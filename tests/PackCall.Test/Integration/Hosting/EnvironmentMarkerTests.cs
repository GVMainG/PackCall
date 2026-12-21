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

    private SchemaGate Gate(PackCallEnvironment environment)
    {
        var factory = new MarkerContextFactory(ConnectionString);
        var lifetime = A.Fake<IHostApplicationLifetime>();
        A.CallTo(() => lifetime.ApplicationStopping).Returns(CancellationToken.None);
        var logger = new LoggerConfiguration().CreateLogger();
        return new SchemaGate(factory, lifetime, logger, environment);
    }

    private AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(ConnectionString).Options);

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
}
