using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

public sealed class EmailMockAgnosticModule : IOperatorModule
{
    private const string EnabledKey = "Operators:EmailMockAgnostic:Enabled";
    private const string SimulateKey = "Operators:EmailMockAgnostic:SimulateErrors";

    public OperatorKey Key => new(ContactChannel.Email, "EmailMockAgnostic");

    public IReadOnlyList<string> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public bool IsEnabled(IConfiguration configuration) => OperatorModules.EnabledFlag(configuration, EnabledKey,
        OperatorModules.LegacySenderMode(configuration) == "inprocess");

    public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct)
    {
        var settings = ParseSlice(configuration);
        services.AddKeyedSingleton<TestOperatorSettings>(Key, settings);
        RegisterSender(services, Key, settings);
        // Переходное сопоставление: канальный ключ — у модуля, выбранного TEST_SENDER_MODE.
        if (OperatorModules.LegacySenderMode(configuration) == "inprocess")
            RegisterSender(services, ContactChannel.Email, settings);
        return Task.CompletedTask;
    }

    internal static void RegisterSender(IServiceCollection services, object key, TestOperatorSettings settings) =>
        services.AddKeyedSingleton<IMessageSender>(key, (provider, registrationKey) =>
            new MockEmailSender(settings.SimulateErrors, provider.GetKeyedService<Func<double>>(registrationKey)));

    // Срез валидируется готовыми правилами TestOperatorSettings.Parse на in-memory overlay.
    private static TestOperatorSettings ParseSlice(IConfiguration configuration) =>
        TestOperatorSettings.Parse(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = "inprocess",
            ["TEST_SIMULATE_ERRORS"] = configuration[SimulateKey] ?? configuration["TEST_SIMULATE_ERRORS"]
        }).Build());
}
