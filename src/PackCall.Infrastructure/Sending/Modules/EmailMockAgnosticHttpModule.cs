using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

public sealed class EmailMockAgnosticHttpModule : IOperatorModule
{
    private const string EnabledKey = "Operators:EmailMockAgnosticHttp:Enabled";
    private const string SimulateKey = "Operators:EmailMockAgnosticHttp:SimulateErrors";
    private const string UrlKey = "Operators:EmailMockAgnosticHttp:Url";
    private const string TimeoutKey = "Operators:EmailMockAgnosticHttp:TimeoutSeconds";

    public OperatorKey Key => new(ContactChannel.Email, "EmailMockAgnosticHttp");

    public IReadOnlyList<string> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public bool IsEnabled(IConfiguration configuration) => OperatorModules.EnabledFlag(configuration, EnabledKey,
        OperatorModules.LegacySenderMode(configuration) == "http");

    public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct)
    {
        var settings = ParseSlice(configuration);
        services.AddKeyedSingleton<TestOperatorSettings>(Key, settings);
        RegisterSender(services, Key, settings);
        // Переходное сопоставление: канальный ключ — у модуля, выбранного TEST_SENDER_MODE.
        if (OperatorModules.LegacySenderMode(configuration) == "http")
            RegisterSender(services, ContactChannel.Email, settings);
        return Task.CompletedTask;
    }

    internal static void RegisterSender(IServiceCollection services, object key, TestOperatorSettings settings) =>
        services.AddKeyedSingleton<IMessageSender>(key, (_, _) => new HttpTestEmailSender(settings));

    // Срез валидируется готовыми правилами TestOperatorSettings.Parse на in-memory overlay.
    private static TestOperatorSettings ParseSlice(IConfiguration configuration) =>
        TestOperatorSettings.Parse(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = "http",
            ["TEST_SIMULATE_ERRORS"] = configuration[SimulateKey] ?? configuration["TEST_SIMULATE_ERRORS"],
            ["TEST_OPERATOR_URL"] = configuration[UrlKey] ?? configuration["TEST_OPERATOR_URL"],
            ["TEST_OPERATOR_TIMEOUT_SECONDS"] = configuration[TimeoutKey] ?? configuration["TEST_OPERATOR_TIMEOUT_SECONDS"]
        }).Build());
}
