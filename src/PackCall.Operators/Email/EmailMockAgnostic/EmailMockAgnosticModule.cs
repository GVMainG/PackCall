using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email.EmailMockAgnostic;

/// <summary>
/// Описывает и регистрирует внутрипроцессный тестовый оператор email/EmailMockAgnostic для тестового окружения.
/// </summary>
public sealed class EmailMockAgnosticModule : IOperatorModule
{
    private Snapshot? _snapshot;

    /// <summary>Фиксирует срез настроек и признак legacy-канального ключа между описанием маршрута и регистрацией.</summary>
    private readonly record struct Snapshot(TestOperatorSettings Settings, bool LegacyChannelKey);

    public OperatorKey Key => new(ContactChannel.Email, "EmailMockAgnostic");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    /// <inheritdoc/>
    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
    {
        _snapshot = null;
        var legacyMode = TestOperatorSettings.LegacySenderMode(configuration, environment);
        if (!OperatorConfiguration.EnabledFlag(configuration, Key, legacyMode == "inprocess"))
            return OperatorRouteDescription.Disabled;
        // Неподдерживаемое окружение отклонит оркестратор до разбора среза и регистрации.
        if (!SupportedEnvironments.Contains(environment))
            return new OperatorRouteDescription(true, null);
        var settings = TestOperatorSettings.Parse(configuration, Key, TestSenderMode.Inprocess);
        _snapshot = new Snapshot(settings, legacyMode == "inprocess");
        return new OperatorRouteDescription(true, settings.ToMeasurementProfile());
    }

    /// <inheritdoc/>
    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var snapshot = _snapshot ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        services.AddKeyedSingleton<TestOperatorSettings>(Key, snapshot.Settings);
        RegisterSender(services, Key, snapshot.Settings);
        // Переходное сопоставление: канальный ключ — у модуля, выбранного TEST_SENDER_MODE.
        if (snapshot.LegacyChannelKey)
        {
            RegisterSender(services, ContactChannel.Email, snapshot.Settings);
            services.AddLegacyChannelOwner(Key);
        }
        return Task.CompletedTask;
    }

    /// <summary>Регистрирует keyed-синглтон внутрипроцессного отправителя email.</summary>
    internal static void RegisterSender(IServiceCollection services, object key, TestOperatorSettings settings) =>
        services.AddKeyedSingleton<IMessageSender>(key, (provider, registrationKey) =>
            new MockEmailSender(settings.SimulateErrors, provider.GetKeyedService<Func<double>>(registrationKey)));
}
