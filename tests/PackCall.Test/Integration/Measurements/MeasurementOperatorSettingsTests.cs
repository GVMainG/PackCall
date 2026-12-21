using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;

namespace PackCall.Core.Test;

// F15: HTTP-профиль приоритетнее локального в effective_settings при двух включённых Email-модулях.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Measurements")]
public sealed class MeasurementOperatorSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "packcall-measurement-test-" + Guid.NewGuid());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    // AddOperatorModules нормализует входной порядок сортировкой Ordinal (EmailMockAgnostic всегда раньше
    // EmailMockAgnosticHttp); оба входа проверяют независимость результата от входного порядка и приоритет HTTP-профиля.
    public async Task HttpProfileWinsEffectiveSettingsRegardlessOfInputModuleOrder(bool reversedInput)
    {
        var configuration = Config(local: true, http: true, localSimulate: "true", httpSimulate: "false", httpTimeout: "7");
        IOperatorModule[] modules = reversedInput
            ? [new EmailMockAgnosticHttpModule(), new EmailMockAgnosticModule()]
            : [new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule()];
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, PackCallEnvironment.Test, OperatorHostRole.Worker, modules);
        services.AddPerformanceMeasurement(configuration, "worker", "synthetic-worker");
        var effective = await ReadEffectiveSettingsAsync(services);
        Assert.Equal("http", effective.GetProperty("OperatorMode").GetString());
        Assert.Equal(7, effective.GetProperty("HttpTimeoutSeconds").GetDouble());
        Assert.False(effective.GetProperty("SimulateErrors").GetBoolean());
        Assert.Equal(
            new[] { "Parallelism", "BatchSize", "LockDurationSeconds", "RecoveryIntervalSeconds", "IdleDelaySeconds",
                "ErrorDelaySeconds", "HttpTimeoutSeconds", "SimulateErrors", "OperatorMode" },
            effective.EnumerateObject().Select(property => property.Name));
    }

    [Theory]
    [InlineData(true, false, "true", null, null, "inprocess", 5, true)]
    [InlineData(false, true, null, "true", "7", "http", 7, true)]
    [InlineData(false, false, null, null, null, "inprocess", 5, false)]
    public async Task ModuleProfileSelectsAndReportsEffectiveSettings(bool localEnabled, bool httpEnabled,
        string? localSimulate, string? httpSimulate, string? httpTimeout,
        string expectedMode, double expectedTimeoutSeconds, bool expectedSimulate)
    {
        var configuration = Config(localEnabled, httpEnabled, localSimulate, httpSimulate, httpTimeout);
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, PackCallEnvironment.Test, OperatorHostRole.Worker);
        services.AddPerformanceMeasurement(configuration, "worker", "synthetic-worker");
        var effective = await ReadEffectiveSettingsAsync(services);
        Assert.Equal(expectedMode, effective.GetProperty("OperatorMode").GetString());
        Assert.Equal(expectedTimeoutSeconds, effective.GetProperty("HttpTimeoutSeconds").GetDouble());
        Assert.Equal(expectedSimulate, effective.GetProperty("SimulateErrors").GetBoolean());
    }

    [Fact]
    public async Task ReportUsesModuleProfileWithoutKeyedTestOperatorSettings()
    {
        var configuration = Config(local: true, http: true, localSimulate: "true", httpSimulate: "false", httpTimeout: "7");
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, PackCallEnvironment.Test, OperatorHostRole.Worker);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(TestOperatorSettings));
        for (var index = services.Count - 1; index >= 0; index--)
            if (services[index].ServiceType == typeof(TestOperatorSettings))
                services.RemoveAt(index);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(TestOperatorSettings));
        services.AddPerformanceMeasurement(configuration, "worker", "synthetic-worker");
        await using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetKeyedService<TestOperatorSettings>(
            new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp")));
        var host = provider.GetRequiredService<IHostedService>();
        await host.StartAsync(default);
        try
        {
            var effective = ReadEffective(_root);
            Assert.Equal("http", effective.GetProperty("OperatorMode").GetString());
            Assert.Equal(7, effective.GetProperty("HttpTimeoutSeconds").GetDouble());
            Assert.False(effective.GetProperty("SimulateErrors").GetBoolean());
        }
        finally
        {
            await host.StopAsync(default);
        }
    }

    private IConfiguration Config(bool local, bool http, string? localSimulate = null, string? httpSimulate = null,
        string? httpTimeout = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = null,
            ["Operators:EmailMockAgnostic:Enabled"] = local ? "true" : null,
            ["Operators:EmailMockAgnostic:SimulateErrors"] = localSimulate,
            ["Operators:EmailMockAgnosticHttp:Enabled"] = http ? "true" : null,
            ["Operators:EmailMockAgnosticHttp:SimulateErrors"] = httpSimulate,
            ["Operators:EmailMockAgnosticHttp:Url"] = "http://localhost:8000",
            ["Operators:EmailMockAgnosticHttp:TimeoutSeconds"] = httpTimeout,
            ["PerformanceMeasurement:Enabled"] = "true",
            ["PerformanceMeasurement:SessionId"] = Guid.NewGuid().ToString(),
            ["PerformanceMeasurement:OutputDirectory"] = _root
        }).Build();

    private async Task<JsonElement> ReadEffectiveSettingsAsync(IServiceCollection services)
    {
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();
        await host.StartAsync(default);
        try
        {
            return ReadEffective(_root);
        }
        finally
        {
            await host.StopAsync(default);
        }
    }

    private static JsonElement ReadEffective(string root)
    {
        var directory = Directory.GetDirectories(Path.Combine(root, "processes")).Single();
        using var process = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "process.json")));
        return process.RootElement.GetProperty("effective_settings").Clone();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
