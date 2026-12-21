using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

public sealed class EmailMockAgnosticHttpModule : IOperatorModule
{
    private const string Section = "Operators:EmailMockAgnosticHttp";

    public OperatorKey Key => new(ContactChannel.Email, "EmailMockAgnosticHttp");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public bool IsEnabled(IConfiguration configuration) => OperatorModules.EnabledFlag(configuration, Section + ":Enabled",
        OperatorModules.LegacySenderMode(configuration) == "http");

    public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, PackCallEnvironment environment,
        OperatorHostRole role, CancellationToken ct)
    {
        var settings = TestOperatorSettings.Parse(configuration, TestSenderMode.Http, configuration.GetSection(Section));
        services.AddKeyedSingleton<TestOperatorSettings>(Key, settings);
        RegisterSender(services, Key, settings);
        // Переходное сопоставление: канальный ключ — у модуля, выбранного TEST_SENDER_MODE.
        if (OperatorModules.LegacySenderMode(configuration) == "http")
            RegisterSender(services, ContactChannel.Email, settings);
        return Task.CompletedTask;
    }

    public OperatorMeasurementProfile MeasurementProfile(IConfiguration configuration) =>
        TestOperatorSettings.Parse(configuration, TestSenderMode.Http, configuration.GetSection(Section)).ToMeasurementProfile();

    internal static void RegisterSender(IServiceCollection services, object key, TestOperatorSettings settings) =>
        services.AddKeyedSingleton<IMessageSender>(key, (_, _) => new HttpTestEmailSender(settings));
}
