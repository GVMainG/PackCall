using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email.EmailMockAgnostic;

public sealed class EmailMockAgnosticModule : IOperatorModule
{
    private const string Section = "Operators:EmailMockAgnostic";
    private Snapshot? _snapshot;

    private readonly record struct Snapshot(TestOperatorSettings Settings, bool LegacyChannelKey);

    public OperatorKey Key => new(ContactChannel.Email, "EmailMockAgnostic");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
    {
        _snapshot = null;
        var legacyMode = OperatorModules.LegacySenderMode(configuration);
        if (!OperatorModules.EnabledFlag(configuration, Section + ":Enabled", legacyMode == "inprocess"))
            return OperatorRouteDescription.Disabled;
        // Неподдерживаемое окружение отклонит оркестратор до разбора среза и регистрации.
        if (!SupportedEnvironments.Contains(environment))
            return new OperatorRouteDescription(true, null);
        var settings = TestOperatorSettings.Parse(configuration, TestSenderMode.Inprocess, configuration.GetSection(Section));
        _snapshot = new Snapshot(settings, legacyMode == "inprocess");
        return new OperatorRouteDescription(true, settings.ToMeasurementProfile());
    }

    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var snapshot = _snapshot ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        services.AddKeyedSingleton<TestOperatorSettings>(Key, snapshot.Settings);
        RegisterSender(services, Key, snapshot.Settings);
        // Переходное сопоставление: канальный ключ — у модуля, выбранного TEST_SENDER_MODE.
        if (snapshot.LegacyChannelKey)
            RegisterSender(services, ContactChannel.Email, snapshot.Settings);
        return Task.CompletedTask;
    }

    internal static void RegisterSender(IServiceCollection services, object key, TestOperatorSettings settings) =>
        services.AddKeyedSingleton<IMessageSender>(key, (provider, registrationKey) =>
            new MockEmailSender(settings.SimulateErrors, provider.GetKeyedService<Func<double>>(registrationKey)));
}
