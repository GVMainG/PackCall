using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Hosting")]
public sealed class HostEnvironmentStartupTests
{
    private const string BeforeMarker = "20261217140645_TelegramBotQuota";
    private const string MarkerMigration = "20261220124053_EnvironmentMarker";
    private const string LastMigration = "20261220160000_DeliveryOperator";
    private const string ConnectionSecret = "startup-connection-secret-canary";
    private const string TokenSecret = "123456:startup-token-secret-canary";
    private const string MissingEnvironmentMessage =
        "PACKCALL_ENVIRONMENT: invalid or missing configuration. Allowed values: test, prod.";
    private const string RemovedSwitchMessage =
        "TELEGRAM_SEND_MODE: invalid or missing configuration. This switch is removed; " +
        "set PACKCALL_ENVIRONMENT=test|prod and Operators:telegram-bot:Enabled=true|false.";

    [Theory]
    [InlineData("Api")]
    [InlineData("Worker")]
    [InlineData("Migrator")]
    public async Task MissingEnvironmentStopsHostBeforeDatabase(string host)
    {
        var result = await RunHostAsync(host, environment: null, sendMode: null);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(MissingEnvironmentMessage, result.Output);
        AssertSafeConfigurationFailure(result.Output);
    }

    [Theory]
    [InlineData("Api")]
    [InlineData("Worker")]
    [InlineData("Migrator")]
    public async Task MisspelledEnvironmentStopsHostBeforeDatabase(string host)
    {
        var result = await RunHostAsync(host, environment: "tset", sendMode: null);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(MissingEnvironmentMessage, result.Output);
        AssertSafeConfigurationFailure(result.Output);
    }

    [Theory]
    [InlineData("Api")]
    [InlineData("Worker")]
    [InlineData("Migrator")]
    public async Task RemovedTelegramSendModeStopsHostBeforeDatabase(string host)
    {
        var result = await RunHostAsync(host, environment: "test", sendMode: "disabled");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(RemovedSwitchMessage, result.Output);
        AssertSafeConfigurationFailure(result.Output);
    }

    [Fact]
    public void MigratorOutputAndDepsDoNotContainOperators()
    {
        var assembly = HostAssemblyPath("Migrator");
        Assert.True(File.Exists(assembly), $"Migrator assembly was not found: {assembly}");
        var directory = Path.GetDirectoryName(assembly)!;
        Assert.False(File.Exists(Path.Combine(directory, "PackCall.Operators.dll")));
        Assert.False(File.Exists(Path.Combine(directory, "PackCall.Operators.pdb")));

        var depsPath = Path.Combine(directory, "PackCall.Migrator.deps.json");
        Assert.True(File.Exists(depsPath), $"Migrator deps were not found: {depsPath}");
        var deps = File.ReadAllText(depsPath);
        Assert.DoesNotContain("PackCall.Operators", deps);
        using var document = JsonDocument.Parse(deps);
        Assert.DoesNotContain(document.RootElement.GetProperty("libraries").EnumerateObject(),
            library => library.Name.StartsWith("PackCall.Operators", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task ExistingDatabaseWithoutMarker_RejectsSavedConfigurationAndBindsWithRawArgument()
    {
        var schema = "startup_existing_" + Guid.NewGuid().ToString("N");
        var environmentName = "startup_" + Guid.NewGuid().ToString("N");
        var assemblyDirectory = Path.GetDirectoryName(HostAssemblyPath("Migrator"))!;
        var jsonPath = Path.Combine(assemblyDirectory, $"appsettings.{environmentName}.json");
        await ExecuteNonQueryAsync(ServerConnectionString, $"CREATE SCHEMA \"{schema}\"");
        try
        {
            await SeedExistingDatabaseAsync(schema);
            var connectionString = SchemaConnectionString(schema);
            var history = await HistoryAsync(connectionString);
            Assert.NotEmpty(history);
            Assert.DoesNotContain(MarkerMigration, history);
            Assert.Empty(await MarkerRowsAsync(connectionString));

            var environmentSaved = await RunHostToExitAsync("Migrator", "test", connectionString,
                extraEnvironment: new Dictionary<string, string?> { ["confirm-environment"] = "test" });
            Assert.Equal(1, environmentSaved.ExitCode);
            Assert.Contains("Database has no environment marker; run Migrator with --confirm-environment=test to bind it.",
                environmentSaved.Output);
            Assert.Equal(history, await HistoryAsync(connectionString));
            Assert.Empty(await MarkerRowsAsync(connectionString));

            await File.WriteAllTextAsync(jsonPath, "{\"confirm-environment\":\"test\"}");
            try
            {
                var jsonSaved = await RunHostToExitAsync("Migrator", "test", connectionString,
                    extraEnvironment: new Dictionary<string, string?> { ["DOTNET_ENVIRONMENT"] = environmentName });
                Assert.Equal(1, jsonSaved.ExitCode);
                Assert.Contains("Database has no environment marker; run Migrator with --confirm-environment=test to bind it.",
                    jsonSaved.Output);
                Assert.Equal(history, await HistoryAsync(connectionString));
                Assert.Empty(await MarkerRowsAsync(connectionString));
            }
            finally
            {
                File.Delete(jsonPath);
            }
            Assert.False(File.Exists(jsonPath));

            var wrongArgument = await RunHostToExitAsync("Migrator", "test", connectionString,
                arguments: ["--confirm-environment=prod"]);
            Assert.Equal(1, wrongArgument.ExitCode);
            Assert.Contains("--confirm-environment=test", wrongArgument.Output);
            Assert.Equal(history, await HistoryAsync(connectionString));
            Assert.Empty(await MarkerRowsAsync(connectionString));

            var bound = await RunHostToExitAsync("Migrator", "test", connectionString,
                arguments: ["--confirm-environment=test"]);
            Assert.Equal(0, bound.ExitCode);
            Assert.Equal(new[] { "test" }, await MarkerRowsAsync(connectionString));
            var historyAfterBind = await HistoryAsync(connectionString);
            Assert.All(history, migration => Assert.Contains(migration, historyAfterBind));
            Assert.True(historyAfterBind.Length > history.Length);
            Assert.Contains(MarkerMigration, historyAfterBind);
            Assert.Contains(LastMigration, historyAfterBind);

            var repeated = await RunHostToExitAsync("Migrator", "test", connectionString);
            Assert.Equal(0, repeated.ExitCode);
            Assert.Equal(new[] { "test" }, await MarkerRowsAsync(connectionString));
            Assert.Equal(historyAfterBind, await HistoryAsync(connectionString));
        }
        finally
        {
            File.Delete(jsonPath);
            await ExecuteNonQueryAsync(ServerConnectionString, $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
    }

    [PostgresFact]
    public async Task ConcurrentMigratorsOnFreshDatabase_BindOnceAndBothHostTypesEnforceWinner()
    {
        var schema = "startup_race_" + Guid.NewGuid().ToString("N");
        var suffix = Guid.NewGuid().ToString("N");
        var testApplication = "startup-race-test-" + suffix;
        var prodApplication = "startup-race-prod-" + suffix;
        await ExecuteNonQueryAsync(ServerConnectionString, $"CREATE SCHEMA \"{schema}\"");
        var connectionString = SchemaConnectionString(schema);
        NpgsqlConnection? holder = null;
        var lockHeld = false;
        ChildHost? testMigrator = null;
        ChildHost? prodMigrator = null;
        try
        {
            holder = new NpgsqlConnection(connectionString);
            await holder.OpenAsync();
            lockHeld = await AcquireSchemaLockAsync(holder);
            Assert.True(lockHeld, "The test must acquire the schema-scoped advisory lock before the race.");

            testMigrator = StartHostProcess("Migrator", "test", WithApplication(connectionString, testApplication));
            prodMigrator = StartHostProcess("Migrator", "prod", WithApplication(connectionString, prodApplication));

            await WaitForSessionsAsync(holder, testApplication, prodApplication, TimeSpan.FromSeconds(20),
                testMigrator, prodMigrator);
            Assert.False(testMigrator.HasExited, "test Migrator exited while the external advisory lock was held.");
            Assert.False(prodMigrator.HasExited, "prod Migrator exited while the external advisory lock was held.");

            await ReleaseSchemaLockAsync(holder);
            lockHeld = false;
            await Task.WhenAll(
                testMigrator.WaitForExitAsync(TimeSpan.FromSeconds(60)),
                prodMigrator.WaitForExitAsync(TimeSpan.FromSeconds(60)));

            var testExit = testMigrator.ExitCode;
            var prodExit = prodMigrator.ExitCode;
            Assert.Equal(1, new[] { testExit, prodExit }.Count(code => code == 0));
            Assert.Equal(1, new[] { testExit, prodExit }.Count(code => code == 1));
            var winner = testExit == 0 ? "test" : "prod";
            var loser = winner == "test" ? "prod" : "test";
            var loserProcess = loser == "test" ? testMigrator : prodMigrator;
            Assert.Contains($"Database is bound to PACKCALL_ENVIRONMENT={winner}", loserProcess.Output);
            Assert.Contains($"but this host requires {loser}", loserProcess.Output);

            Assert.Equal(new[] { winner }, await MarkerRowsAsync(connectionString));
            var applied = await HistoryAsync(connectionString);
            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                             .UseNpgsql(connectionString).Options))
            {
                var known = db.Database.GetMigrations().Order().ToArray();
                Assert.NotEmpty(known);
                Assert.Equal(known, applied);
            }

            await AssertHostAdmittedAsync("Api", winner, connectionString);
            await AssertHostAdmittedAsync("Worker", winner, connectionString);
            await AssertHostRejectedAsync("Api", winner, loser, connectionString);
            await AssertHostRejectedAsync("Worker", winner, loser, connectionString);

            Assert.Equal(new[] { winner }, await MarkerRowsAsync(connectionString));
            Assert.Equal(applied, await HistoryAsync(connectionString));
        }
        finally
        {
            if (holder is not null)
            {
                if (lockHeld)
                {
                    try { await ReleaseSchemaLockAsync(holder); }
                    catch { /* Соединение закроется и снимет сессионную блокировку. */ }
                }
                await holder.DisposeAsync();
            }
            if (testMigrator is not null) await testMigrator.DisposeAsync();
            if (prodMigrator is not null) await prodMigrator.DisposeAsync();
            await ExecuteNonQueryAsync(ServerConnectionString, $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
    }

    private static void AssertSafeConfigurationFailure(string output)
    {
        Assert.DoesNotContain(ConnectionSecret, output);
        Assert.DoesNotContain(TokenSecret, output);
        Assert.DoesNotContain("Schema gate", output);
        Assert.DoesNotContain("startup/run failed", output);
        Assert.DoesNotContain("Migrator failed or cancelled", output);
    }

    private static async Task<(int ExitCode, string Output)> RunHostAsync(string host, string? environment, string? sendMode)
    {
        var assembly = HostAssemblyPath(host);
        Assert.True(File.Exists(assembly), $"Host assembly was not found: {assembly}");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(assembly);
        start.Environment.Remove("PACKCALL_ENVIRONMENT");
        start.Environment.Remove("TELEGRAM_SEND_MODE");
        start.Environment.Remove("TEST_SENDER_MODE");
        start.Environment["ConnectionStrings__Postgres"] =
            $"Host=127.0.0.1;Port=1;Database=postgres;Username=postgres;Password={ConnectionSecret}";
        start.Environment["TELEGRAM_BOT_TOKEN"] = TokenSecret;
        if (environment is not null) start.Environment["PACKCALL_ENVIRONMENT"] = environment;
        if (sendMode is not null) start.Environment["TELEGRAM_SEND_MODE"] = sendMode;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start host process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var timedOut = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var output = stdout + Environment.NewLine + stderr;
        Assert.False(timedOut, $"Host {host} did not exit within 20 seconds. Output: {output}");
        return (process.ExitCode, output);
    }

    private static string HostAssemblyPath(string host)
    {
        var baseDirectory = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var targetFramework = baseDirectory.Name;
        var configuration = baseDirectory.Parent?.Name ?? "Debug";
        var root = baseDirectory;
        while (root is not null && !(Directory.Exists(Path.Combine(root.FullName, "src", "PackCall.Worker"))
            && Directory.Exists(Path.Combine(root.FullName, "tests", "PackCall.Test"))))
            root = root.Parent;
        if (root is null)
            throw new InvalidOperationException("Repository root with src and tests was not found.");
        return Path.Combine(root.FullName, "src", $"PackCall.{host}", "bin", configuration, targetFramework,
            $"PackCall.{host}.dll");
    }

    private static string ServerConnectionString =>
        Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES")
        ?? throw new InvalidOperationException("PACKCALL_TEST_POSTGRES must be set.");

    private static string SchemaConnectionString(string schema) =>
        new NpgsqlConnectionStringBuilder(ServerConnectionString) { SearchPath = schema }.ConnectionString;

    private static string WithApplication(string connectionString, string applicationName) =>
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = applicationName }.ConnectionString;

    private static async Task SeedExistingDatabaseAsync(string schema)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(SchemaConnectionString(schema)).Options);
        await db.GetService<IMigrator>().MigrateAsync(BeforeMarker);
    }

    private static async Task<object?> ExecuteScalarAsync(string connectionString, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    private static async Task ExecuteNonQueryAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string[]> QueryStringsAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values.ToArray();
    }

    private static async Task<string[]> HistoryAsync(string connectionString)
    {
        var table = await ExecuteScalarAsync(connectionString,
            "SELECT to_regclass('\"__EFMigrationsHistory\"')::text");
        return table is null
            ? []
            : await QueryStringsAsync(connectionString,
                "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"");
    }

    private static async Task<string[]> MarkerRowsAsync(string connectionString)
    {
        var table = await ExecuteScalarAsync(connectionString, "SELECT to_regclass('packcall_environment')::text");
        return table is null
            ? []
            : await QueryStringsAsync(connectionString,
                "SELECT environment FROM packcall_environment ORDER BY environment");
    }

    private static async Task<bool> AcquireSchemaLockAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtext('packcall_environment'), hashtext(current_schema()))",
            connection);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ReleaseSchemaLockAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_unlock(hashtext('packcall_environment'), hashtext(current_schema()))",
            connection);
        Assert.True((bool)(await command.ExecuteScalarAsync())!, "The test must release the advisory lock it holds.");
    }

    private static async Task WaitForSessionsAsync(NpgsqlConnection holder, string first, string second,
        TimeSpan timeout, params ChildHost[] processes)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!deadline.IsCancellationRequested)
        {
            foreach (var process in processes)
            {
                if (process.HasExited)
                    throw new Xunit.Sdk.XunitException(
                        $"{process.Host} exited before both Migrators joined the race. Output: {process.Output}");
            }
            await using var command = new NpgsqlCommand(
                "SELECT count(DISTINCT application_name) FROM pg_stat_activity " +
                "WHERE datname = current_database() AND application_name IN (@first, @second)",
                holder);
            command.Parameters.AddWithValue("first", first);
            command.Parameters.AddWithValue("second", second);
            if (Convert.ToInt64(await command.ExecuteScalarAsync()) == 2) return;
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
        var outputs = string.Join(Environment.NewLine,
            processes.Select(process => $"{process.Host} (exited={process.HasExited}): {process.Output}"));
        throw new Xunit.Sdk.XunitException(
            $"Both Migrator sessions ({first}, {second}) did not appear in pg_stat_activity within {timeout}. {outputs}");
    }

    private static async Task AssertHostAdmittedAsync(string host, string environment, string connectionString)
    {
        await using var child = StartHostProcess(host, environment, connectionString);
        await child.WaitForOutputAsync("Schema ready", TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.False(child.HasExited,
            $"Host {host} with PACKCALL_ENVIRONMENT={environment} exited after SchemaGate. Output: {child.Output}");
        await child.StopAsync();
    }

    private static async Task AssertHostRejectedAsync(string host, string winner, string loser,
        string connectionString)
    {
        var result = await RunHostToExitAsync(host, loser, connectionString);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"Database environment marker is '{winner}', but PACKCALL_ENVIRONMENT is '{loser}'.",
            result.Output);
        Assert.DoesNotContain("Schema ready", result.Output);
    }

    private static async Task<(int ExitCode, string Output)> RunHostToExitAsync(string host, string? environment,
        string? connectionString, IEnumerable<string>? arguments = null,
        IReadOnlyDictionary<string, string?>? extraEnvironment = null)
    {
        await using var child = StartHostProcess(host, environment, connectionString, arguments, extraEnvironment);
        await child.WaitForExitAsync(TimeSpan.FromSeconds(30));
        return (child.ExitCode, child.Output);
    }

    private static ChildHost StartHostProcess(string host, string? environment, string? connectionString,
        IEnumerable<string>? arguments = null, IReadOnlyDictionary<string, string?>? extraEnvironment = null)
    {
        var assembly = HostAssemblyPath(host);
        Assert.True(File.Exists(assembly), $"Host assembly was not found: {assembly}");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var key in start.Environment.Keys.ToArray())
        {
            if (key.Equals("PACKCALL_ENVIRONMENT", StringComparison.OrdinalIgnoreCase)
                || key.Equals("TELEGRAM_SEND_MODE", StringComparison.OrdinalIgnoreCase)
                || key.Equals("TEST_SENDER_MODE", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ASPNETCORE_ENVIRONMENT", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ASPNETCORE_URLS", StringComparison.OrdinalIgnoreCase)
                || key.Equals("confirm-environment", StringComparison.OrdinalIgnoreCase)
                || key.Equals("TELEGRAM_BOT_TOKEN", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ConnectionStrings__Postgres", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("Operators__", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("Operators:", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(key);
        }
        start.ArgumentList.Add(assembly);
        if (arguments is not null)
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null) start.Environment["PACKCALL_ENVIRONMENT"] = environment;
        if (connectionString is not null) start.Environment["ConnectionStrings__Postgres"] = connectionString;
        if (host == "Api") start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        if (extraEnvironment is not null)
            foreach (var (key, value) in extraEnvironment)
                if (value is null) start.Environment.Remove(key);
                else start.Environment[key] = value;

        var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start host {host}.");
        return new ChildHost(host, process);
    }

    private sealed class ChildHost : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new();
        private readonly object _gate = new();
        private readonly Task _stdoutPump;
        private readonly Task _stderrPump;

        public ChildHost(string host, Process process)
        {
            Host = host;
            _process = process;
            _stdoutPump = PumpAsync(process.StandardOutput);
            _stderrPump = PumpAsync(process.StandardError);
        }

        public string Host { get; }
        public bool HasExited => _process.HasExited;
        public int ExitCode => _process.ExitCode;

        public string Output
        {
            get
            {
                lock (_gate) return _output.ToString();
            }
        }

        public async Task WaitForExitAsync(TimeSpan timeout)
        {
            using var deadline = new CancellationTokenSource(timeout);
            try
            {
                await _process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                await StopAsync();
                throw new Xunit.Sdk.XunitException(
                    $"Host {Host} did not exit within {timeout}. Output: {Output}");
            }
            await Task.WhenAll(_stdoutPump, _stderrPump);
        }

        public async Task WaitForOutputAsync(string expected, TimeSpan timeout)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!Output.Contains(expected, StringComparison.Ordinal))
            {
                if (_process.HasExited)
                {
                    await Task.WhenAll(_stdoutPump, _stderrPump);
                    throw new Xunit.Sdk.XunitException(
                        $"Host {Host} exited before output '{expected}'. Output: {Output}");
                }
                if (stopwatch.Elapsed >= timeout)
                {
                    var output = Output;
                    await StopAsync();
                    throw new Xunit.Sdk.XunitException(
                        $"Host {Host} did not output '{expected}' within {timeout}. Output: {output}");
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }

        public async Task StopAsync()
        {
            if (!_process.HasExited)
            {
                try { _process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* Процесс уже завершился. */ }
                try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { }
            }
            try { await Task.WhenAll(_stdoutPump, _stderrPump).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _process.Dispose();
        }

        private async Task PumpAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
                lock (_gate) _output.AppendLine(line);
        }
    }
}
