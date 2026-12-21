using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
[Collection("ChannelRegistry")]
public class OperatorModuleTests
{
    private static readonly OperatorKey LocalKey = new(ContactChannel.Email, "EmailMockAgnostic");
    private static readonly OperatorKey HttpKey = new(ContactChannel.Email, "EmailMockAgnosticHttp");
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = "inprocess",
            ["TEST_OPERATOR_URL"] = "http://localhost:8000"
        };
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static IConfiguration BothEmailsAndFakeTelegram() => Config(
        ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
        ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000"),
        ("Operators:telegram-bot:Enabled", "true"),
        ("TELEGRAM_API_BASE_URL", "http://127.0.0.1:8081"));

    private static async Task AssertStableResolution(IServiceProvider provider)
    {
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(HttpKey));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.Equal(new[] { LocalKey, HttpKey, TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
    }

    [Fact]
    public async Task DiscoveryOrderDoesNotChangeResolution()
    {
        var configuration = BothEmailsAndFakeTelegram();
        IOperatorModule[] shuffled = [new EmailMockAgnosticHttpModule(), new TelegramBotModule(), new EmailMockAgnosticModule()];
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker, shuffled);
        await using var provider = services.BuildServiceProvider();
        await AssertStableResolution(provider);

        IOperatorModule[] reversed = [new TelegramBotModule(), new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule()];
        services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker, reversed);
        await using var another = services.BuildServiceProvider();
        await AssertStableResolution(another);
    }

    [Fact]
    public async Task AssemblyDiscoveryFindsAllThreeModules()
    {
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddOperatorModules(BothEmailsAndFakeTelegram(), OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        await AssertStableResolution(provider);
    }

    [Fact]
    public void BuiltInDiscoveryReadsOnlyOperatorsAssemblyAndIncludesAllBuiltIns()
    {
        var modules = OperatorModules.Discover();

        Assert.NotEmpty(modules);
        Assert.All(modules, module => Assert.Equal("PackCall.Operators", module.GetType().Assembly.GetName().Name));
        Assert.Contains(modules, module => module is EmailMockAgnosticModule);
        Assert.Contains(modules, module => module is EmailMockAgnosticHttpModule);
        Assert.Contains(modules, module => module is TelegramBotModule);
    }

    [Fact]
    public async Task DiscoveryIgnoresModuleInConsumerTestAssembly()
    {
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddOperatorModules(BothEmailsAndFakeTelegram(), PackCallEnvironment.Test, OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();

        await AssertStableResolution(provider);
        Assert.DoesNotContain(provider.GetRequiredService<ConfiguredOperators>().Keys, key => key.Name == "ConsumerOnly");
        Assert.DoesNotContain(provider.GetRequiredService<IOperatorCatalog>().Routes, route => route.Name == "ConsumerOnly");
    }

    [Fact]
    public async Task DuplicatePairStopsStartupBeforeRegistrationNamingKey()
    {
        var first = new ProbeModule(ContactChannel.Email, "EmailMockAgnostic");
        var second = new ProbeModule(ContactChannel.Email, "EmailMockAgnostic");
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(), OperatorHostRole.Worker, [second, first]));
        Assert.Contains("email/EmailMockAgnostic", error.Message);
        Assert.False(first.Registered);
        Assert.False(second.Registered);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));

        var reordered = new ServiceCollection();
        var same = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            reordered.AddOperatorModules(Config(), OperatorHostRole.Worker, [first, second]));
        Assert.Equal(error.Message, same.Message);
    }

    [Fact]
    public async Task UnknownChannelStopsStartupNamingChannelAndKey()
    {
        var module = new ProbeModule("sms", "ProbeOperator");
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(), OperatorHostRole.Worker, [module]));
        Assert.Contains("sms", error.Message);
        Assert.Contains("sms/ProbeOperator", error.Message);
        Assert.False(module.Registered);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
    }

    [Theory]
    [InlineData(false, 32, 64, true)]
    [InlineData(false, 33, 64, false)]
    [InlineData(false, 32, 65, false)]
    [InlineData(true, 32, 64, true)]
    [InlineData(true, 33, 64, false)]
    [InlineData(true, 32, 65, false)]
    public async Task NameLimitsCountRunesAndRejectBeforeRegistration(bool astral, int channelLength, int nameLength, bool allowed)
    {
        // Астральные символы: 32 emoji — это 64 UTF-16 units, но 32 код-пойнта (runes).
        var channel = astral ? string.Concat(Enumerable.Repeat("🚀", channelLength)) : new string('a', channelLength);
        var name = astral ? string.Concat(Enumerable.Repeat("🎯", nameLength)) : new string('b', nameLength);
        var module = new ProbeModule(channel, name);
        var services = new ServiceCollection();
        if (allowed)
        {
            using var registration = ChannelRegistry.Register(new NamedChannel(channel));
            await services.AddOperatorModules(Config(), OperatorHostRole.Worker, [module]);
            Assert.True(module.Registered);
            Assert.Contains(services, descriptor => descriptor.ImplementationInstance is OperatorRoute route
                && route.Channel == channel && route.Name == name && route.Enabled);
        }
        else
        {
            var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
                services.AddOperatorModules(Config(), OperatorHostRole.Worker, [module]));
            Assert.Contains(channelLength > 32 ? channel : name, error.Message);
            Assert.False(module.Registered);
            Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
            Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
        }
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task ModuleSettingsAreIsolated(string legacySimulate)
    {
        var configuration = Config(
            ("TEST_SIMULATE_ERRORS", legacySimulate),
            ("TEST_OPERATOR_URL", "http://localhost:9001"),
            ("TEST_OPERATOR_TIMEOUT_SECONDS", "1"),
            ("Operators:EmailMockAgnostic:SimulateErrors", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:SimulateErrors", "false"),
            ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:9000"),
            ("Operators:EmailMockAgnosticHttp:TimeoutSeconds", "0.0011"));
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();

        var local = provider.GetRequiredKeyedService<TestOperatorSettings>(LocalKey);
        Assert.Equal(TestSenderMode.Inprocess, local.Mode);
        Assert.True(local.SimulateErrors);
        Assert.Equal(TimeSpan.FromSeconds(5), local.Timeout);
        Assert.Null(local.OperatorUrl);

        var http = provider.GetRequiredKeyedService<TestOperatorSettings>(HttpKey);
        Assert.Equal(TestSenderMode.Http, http.Mode);
        Assert.False(http.SimulateErrors);
        Assert.Equal(TimeSpan.FromMilliseconds(2), http.Timeout);
        Assert.Equal(new Uri("http://localhost:9000"), http.OperatorUrl);
    }

    [Fact]
    public async Task LegacySimulateFallbackAppliesToBothSlices()
    {
        var configuration = Config(("TEST_SIMULATE_ERRORS", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"));
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        Assert.True(provider.GetRequiredKeyedService<TestOperatorSettings>(LocalKey).SimulateErrors);
        Assert.True(provider.GetRequiredKeyedService<TestOperatorSettings>(HttpKey).SimulateErrors);
    }

    [Theory]
    [InlineData("inprocess", typeof(MockEmailSender))]
    [InlineData("http", typeof(HttpTestEmailSender))]
    public async Task LegacyModeKeepsChannelKeyWhenBothEmailsEnabled(string mode, Type expected)
    {
        var configuration = Config(("TEST_SENDER_MODE", mode),
            ("Operators:EmailMockAgnostic:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"));
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        Assert.IsType(expected, provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(HttpKey));
    }

    [Theory]
    [InlineData("inprocess", typeof(MockEmailSender))]
    [InlineData("http", typeof(HttpTestEmailSender))]
    public async Task TransitionalFallbackEnablesOnlyMatchingModule(string mode, Type expected)
    {
        var services = new ServiceCollection();
        await services.AddOperatorModules(Config(("TEST_SENDER_MODE", mode)), OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        var expectedKey = mode == "inprocess" ? LocalKey : HttpKey;
        var otherKey = mode == "inprocess" ? HttpKey : LocalKey;
        Assert.Equal(new[] { expectedKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.IsType(expected, provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.IsType(expected, provider.GetRequiredKeyedService<IMessageSender>(expectedKey));
        Assert.Null(provider.GetKeyedService<IMessageSender>(otherKey));
    }

    [Fact]
    public async Task NewEnabledFlagsOverrideLegacyChoice()
    {
        var configuration = Config(
            ("Operators:EmailMockAgnostic:Enabled", "false"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"));
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { HttpKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Null(provider.GetKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(HttpKey));
        // Канальный ключ остаётся за выбранным legacy-режимом inprocess, но его модуль выключен.
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Email));
    }

    [Fact]
    public async Task ApiListsConfiguredPairsWithoutLiveTelegramSender()
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345"));
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, OperatorHostRole.Api);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.Null(provider.GetKeyedService<IMessageSender>(TelegramKey));
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.HasOperator(ContactChannel.Email));
    }

    [Theory]
    [InlineData(OperatorHostRole.Api)]
    [InlineData(OperatorHostRole.Worker)]
    public async Task TelegramFakeRegistersSenderInBothRoles(OperatorHostRole role)
    {
        var configuration = Config(("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_API_BASE_URL", "http://127.0.0.1:8081"));
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddOperatorModules(configuration, role);
        await using var provider = services.BuildServiceProvider();
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("fake")]
    [InlineData("live")]
    [InlineData("bogus")]
    [InlineData("")]
    public async Task RemovedSendModeSwitchStopsStartupWithTransitionHint(string mode)
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("TELEGRAM_SEND_MODE", mode)), OperatorHostRole.Worker));
        Assert.Contains("TELEGRAM_SEND_MODE", error.Message);
        Assert.Contains("PACKCALL_ENVIRONMENT=test|prod", error.Message);
        Assert.Contains("Operators:telegram-bot:Enabled", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender)
            && (Equals(descriptor.ServiceKey, TelegramKey) || Equals(descriptor.ServiceKey, ContactChannel.Telegram)));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
    }

    [Fact]
    public async Task EnabledTelegramWithoutUrlStopsStartup()
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("Operators:telegram-bot:Enabled", "true")), OperatorHostRole.Worker));
        Assert.Equal("TelegramInvalidBaseUrl", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender)
            && (Equals(descriptor.ServiceKey, TelegramKey) || Equals(descriptor.ServiceKey, ContactChannel.Telegram)));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
    }

    [Fact]
    public async Task TelegramWithoutEnabledFlagKeepsModuleOff()
    {
        var services = new ServiceCollection();
        await services.AddOperatorModules(Config(), OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { LocalKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.False(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
    }

    [Theory]
    [InlineData("Operators:EmailMockAgnostic:Enabled")]
    [InlineData("Operators:EmailMockAgnosticHttp:Enabled")]
    public async Task ProdRejectsEnabledTestEmailModuleNamingKey(string enabledKey)
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
                (enabledKey, "true"), ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000")),
                OperatorHostRole.Worker));
        Assert.Contains(enabledKey == "Operators:EmailMockAgnostic:Enabled" ? "email/EmailMockAgnostic" : "email/EmailMockAgnosticHttp", error.Message);
        Assert.Contains("prod", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
    }

    [Theory]
    [InlineData("inprocess")]
    [InlineData("http")]
    [InlineData("unknown")]
    public async Task ProdRejectsTransitionalSenderModeNamingTestOperators(string mode)
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", mode)),
                OperatorHostRole.Worker));
        Assert.Contains("TEST_SENDER_MODE", error.Message);
        Assert.Contains("email/EmailMockAgnostic", error.Message);
        Assert.Contains("email/EmailMockAgnosticHttp", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
    }

    [Theory]
    [InlineData("htpp")]
    [InlineData("bogus")]
    [InlineData("")]
    public async Task InvalidTransitionalSenderModeStopsStartupBeforeRegistration(string mode)
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("TEST_SENDER_MODE", mode)), OperatorHostRole.Worker));
        Assert.Equal("TEST_SENDER_MODE: invalid or missing configuration.", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
    }

    [Fact]
    public async Task MissingSenderModeWithEnabledFlagRegistersModule()
    {
        var services = new ServiceCollection();
        await services.AddOperatorModules(Config(("TEST_SENDER_MODE", null),
            ("Operators:EmailMockAgnostic:Enabled", "true")), OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { LocalKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(LocalKey));
    }

    [Fact]
    public async Task TelegramRouteIsAddedOncePerRegistrationPath()
    {
        // Модульный путь: запись маршрута добавляет только оркестратор.
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddOperatorModules(BothEmailsAndFakeTelegram(), OperatorHostRole.Worker);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OperatorRoute)
            && descriptor.ImplementationInstance is OperatorRoute { Channel: ContactChannel.Telegram });
        await using var provider = services.BuildServiceProvider();
        var route = Assert.Single(provider.GetRequiredService<IOperatorCatalog>().Routes,
            r => r.Channel == ContactChannel.Telegram);
        Assert.Equal("telegram-bot", route.Name);
        Assert.True(route.Enabled);

        // Обёрточный путь: запись маршрута добавляет только обёртка; оба ключа резолвятся.
        var wrapper = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test")
            .AddChannelOperators(new TestOperatorSettings(TestSenderMode.Inprocess, false))
            .AddTelegramOperator(TelegramOperatorTests.Parse("test", "http://127.0.0.1:8081"));
        Assert.Single(wrapper, descriptor => descriptor.ServiceType == typeof(OperatorRoute)
            && descriptor.ImplementationInstance is OperatorRoute { Channel: ContactChannel.Telegram });
        await using var wrapperProvider = wrapper.BuildServiceProvider();
        var wrapperRoute = Assert.Single(wrapperProvider.GetRequiredService<IOperatorCatalog>().Routes,
            r => r.Channel == ContactChannel.Telegram);
        Assert.Equal("telegram-bot", wrapperRoute.Name);
        Assert.True(wrapperRoute.Enabled);
        Assert.IsType<TelegramSender>(wrapperProvider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.IsType<TelegramSender>(wrapperProvider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
    }

    [Fact]
    public async Task ProdWorkerRejectsMissingTokenBeforeHttp()
    {
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
                ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345")), OperatorHostRole.Worker));
        Assert.Equal("TelegramInvalidBotToken", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender)
            && (Equals(descriptor.ServiceKey, TelegramKey) || Equals(descriptor.ServiceKey, ContactChannel.Telegram)));
    }

    [Fact]
    public async Task InvalidEnabledFlagNamesKey()
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(Config(("Operators:EmailMockAgnostic:Enabled", "yes")), OperatorHostRole.Worker));
        Assert.Equal("Operators:EmailMockAgnostic:Enabled: invalid or missing configuration.", error.Message);
    }

    [Theory]
    [InlineData("http://localhost/path", null, "TEST_OPERATOR_URL: invalid or missing configuration.")]
    [InlineData("http://localhost:8000", "31", "TEST_OPERATOR_TIMEOUT_SECONDS: invalid or missing configuration.")]
    public async Task HttpSliceReusesLegacyValidationRules(string url, string? timeout, string expected)
    {
        var configuration = Config(("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Url", url), ("Operators:EmailMockAgnosticHttp:TimeoutSeconds", timeout));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddOperatorModules(configuration, OperatorHostRole.Worker));
        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public async Task NoEnabledModulesLeaveEmptyConfiguredOperators()
    {
        var services = new ServiceCollection();
        await services.AddOperatorModules(Config(("TEST_SENDER_MODE", null)), OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.False(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
    }

    [Theory]
    [InlineData(false, false, null, null, null, "inprocess", 5, false)]
    [InlineData(true, false, "true", null, null, "inprocess", 5, true)]
    [InlineData(false, true, null, "true", "7", "http", 7, true)]
    [InlineData(true, true, "true", "false", "7", "http", 7, false)]
    public async Task MeasurementProfileSelectsHttpThenFirstThenDefault(bool localEnabled, bool httpEnabled,
        string? localSimulate, string? httpSimulate, string? httpTimeout,
        string expectedMode, double expectedTimeoutSeconds, bool expectedSimulate)
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", null),
            ("Operators:EmailMockAgnostic:Enabled", localEnabled ? "true" : null),
            ("Operators:EmailMockAgnostic:SimulateErrors", localSimulate),
            ("Operators:EmailMockAgnosticHttp:Enabled", httpEnabled ? "true" : null),
            ("Operators:EmailMockAgnosticHttp:SimulateErrors", httpSimulate),
            ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000"),
            ("Operators:EmailMockAgnosticHttp:TimeoutSeconds", httpTimeout));
        var services = new ServiceCollection();
        await services.AddOperatorModules(configuration, PackCallEnvironment.Test, OperatorHostRole.Worker);
        await using var provider = services.BuildServiceProvider();

        var expected = new OperatorMeasurementProfile(expectedMode, TimeSpan.FromSeconds(expectedTimeoutSeconds), expectedSimulate);
        Assert.Equal(expected, provider.GetRequiredService<OperatorMeasurementProfile>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OperatorMeasurementProfile));
    }

    [Fact]
    public async Task ModuleWithoutProfileFallsBackToDefaultProfile()
    {
        IOperatorModule module = new ProbeModule(ContactChannel.Email, "ProbeOperator");
        Assert.Null(module.MeasurementProfile(Config()));

        var services = new ServiceCollection();
        await services.AddOperatorModules(Config(("TEST_SENDER_MODE", null)), PackCallEnvironment.Test,
            OperatorHostRole.Worker, [module]);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(OperatorMeasurementProfile.Default, provider.GetRequiredService<OperatorMeasurementProfile>());
    }

    private sealed class ProbeModule(string channel, string name) : IOperatorModule
    {
        public bool Registered { get; private set; }
        public OperatorKey Key => new(channel, name);
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];
        public bool IsEnabled(IConfiguration configuration) => true;
        public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, PackCallEnvironment environment,
            OperatorHostRole role, CancellationToken ct)
        {
            Registered = true;
            return Task.CompletedTask;
        }
    }

    public sealed class ConsumerOnlyModule : IOperatorModule
    {
        public OperatorKey Key => new(ContactChannel.Email, "ConsumerOnly");
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];
        public bool IsEnabled(IConfiguration configuration) => true;
        public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, PackCallEnvironment environment,
            OperatorHostRole role, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NamedChannel(string name) : IChannel
    {
        public string Name => name;
        public int? MaxMessageLength => null;
        public string NormalizeAddress(string? address) => address ?? "";
    }
}
