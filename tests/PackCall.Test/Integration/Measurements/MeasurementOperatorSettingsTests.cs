using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Infrastructure.Hosting;
using PackCall.Infrastructure.Sending;
using PackCall.Infrastructure.Sending.Modules;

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
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = null,
            ["Operators:EmailMockAgnostic:Enabled"] = "true",
            ["Operators:EmailMockAgnostic:SimulateErrors"] = "true",
            ["Operators:EmailMockAgnosticHttp:Enabled"] = "true",
            ["Operators:EmailMockAgnosticHttp:SimulateErrors"] = "false",
            ["Operators:EmailMockAgnosticHttp:Url"] = "http://localhost:8000",
            ["Operators:EmailMockAgnosticHttp:TimeoutSeconds"] = "7",
            ["PerformanceMeasurement:Enabled"] = "true",
            ["PerformanceMeasurement:SessionId"] = Guid.NewGuid().ToString(),
            ["PerformanceMeasurement:OutputDirectory"] = _root
        }).Build();
        IOperatorModule[] modules = reversedInput
            ? [new EmailMockAgnosticHttpModule(), new EmailMockAgnosticModule()]
            : [new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule()];
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker, modules);
        services.AddPerformanceMeasurement(configuration, "worker", "synthetic-worker");
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();
        await host.StartAsync(default);
        try
        {
            var directory = Directory.GetDirectories(Path.Combine(_root, "processes")).Single();
            using var process = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "process.json")));
            var effective = process.RootElement.GetProperty("effective_settings");
            Assert.Equal("http", effective.GetProperty("OperatorMode").GetString());
            Assert.Equal(7, effective.GetProperty("HttpTimeoutSeconds").GetDouble());
            Assert.False(effective.GetProperty("SimulateErrors").GetBoolean());
        }
        finally
        {
            await host.StopAsync(default);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
