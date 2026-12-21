using System.Diagnostics;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Hosting")]
public sealed class HostEnvironmentStartupTests
{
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
}
