using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Email.UnisenderGo;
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

    private static Task<IServiceCollection> AddWorker(IServiceCollection services, IConfiguration configuration) =>
        services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration));

    private static IOperatorModule[] BuiltInModules() =>
        [new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule(), new TelegramBotModule()];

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
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, shuffled);
        await using var provider = services.BuildServiceProvider();
        await AssertStableResolution(provider);

        IOperatorModule[] reversed = [new TelegramBotModule(), new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule()];
        services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, reversed);
        await using var another = services.BuildServiceProvider();
        await AssertStableResolution(another);
    }

    [Fact]
    public async Task AssemblyDiscoveryFindsAllThreeModules()
    {
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await AddWorker(services, BothEmailsAndFakeTelegram());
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
    public void DiscoveryExcludesUnisenderGoFromDeliveryComposition()
    {
        Assert.DoesNotContain(OperatorModules.Discover(), module => module is UnisenderGoModule);

        // Каталог поставки строится из Discover(): даже включённая пара email/UnisenderGo не предлагается.
        var configuration = Config(
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000"),
            ("Operators:telegram-bot:Enabled", "true"),
            ("TELEGRAM_API_BASE_URL", "http://127.0.0.1:8081"),
            ("Operators:email:UnisenderGo:Enabled", "true"),
            ("Operators:email:UnisenderGo:Url", "http://localhost:8000"));
        var services = new ServiceCollection().AddOperatorCatalog(configuration, PackCallEnvironment.Test);
        using var provider = services.BuildServiceProvider();
        Assert.DoesNotContain(provider.GetRequiredService<IOperatorCatalog>().Routes,
            route => route.Name == "UnisenderGo");
    }

    [Fact]
    public async Task DiscoveryIgnoresModuleInConsumerTestAssembly()
    {
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddWorkerOperatorsAsync(BothEmailsAndFakeTelegram(), PackCallEnvironment.Test);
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
            services.AddWorkerOperatorsAsync(Config(), PackCallEnvironment.Test, [second, first]));
        Assert.Contains("email/EmailMockAgnostic", error.Message);
        Assert.False(first.Registered);
        Assert.False(second.Registered);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));

        var reordered = new ServiceCollection();
        var same = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            reordered.AddWorkerOperatorsAsync(Config(), PackCallEnvironment.Test, [first, second]));
        Assert.Equal(error.Message, same.Message);
    }

    [Fact]
    public async Task UnknownChannelStopsStartupNamingChannelAndKey()
    {
        var module = new ProbeModule("sms", "ProbeOperator");
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddWorkerOperatorsAsync(Config(), PackCallEnvironment.Test, [module]));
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
            await services.AddWorkerOperatorsAsync(Config(), PackCallEnvironment.Test, [module]);
            Assert.True(module.Registered);
            Assert.Contains(services, descriptor => descriptor.ImplementationInstance is OperatorRoute route
                && route.Channel == channel && route.Name == name && route.Enabled);
        }
        else
        {
            var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
                services.AddWorkerOperatorsAsync(Config(), PackCallEnvironment.Test, [module]));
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
        await AddWorker(services, configuration);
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
        await AddWorker(services, configuration);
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
        await AddWorker(services, configuration);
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
        await AddWorker(services, Config(("TEST_SENDER_MODE", mode)));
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
        await AddWorker(services, configuration);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { HttpKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Null(provider.GetKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(HttpKey));
        // Канальный ключ остаётся за выбранным legacy-режимом inprocess, но его модуль выключен.
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Email));
    }

    [Fact]
    public async Task ApiCatalogListsConfiguredPairsWithoutTelegramSenderOrAvailability()
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345"));
        var services = new ServiceCollection();
        services.AddOperatorCatalog(configuration, PackCallEnvironment.Prod, BuiltInModules());
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        OperatorRoute[] expectedRoutes =
        [
            new("email", "EmailMockAgnostic", false),
            new("email", "EmailMockAgnosticHttp", false),
            new("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) }
        ];
        Assert.Equal(expectedRoutes, provider.GetRequiredService<IOperatorCatalog>().Routes);
        Assert.Empty(provider.GetServices<IMessageSender>());
        Assert.Empty(provider.GetKeyedServices<IMessageSender>(ContactChannel.Telegram));
        Assert.Empty(provider.GetKeyedServices<IMessageSender>(TelegramKey));
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.False(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.HasOperator(ContactChannel.Email));
    }

    [Fact]
    public async Task TelegramFakeIsListedByCatalogWithoutSendersAndRegisteredByWorker()
    {
        var configuration = Config(("Operators:telegram-bot:Enabled", "true"),
            ("TELEGRAM_API_BASE_URL", "http://127.0.0.1:8081"));
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltInModules());
        await using (var api = apiServices.BuildServiceProvider())
        {
            OperatorRoute[] expectedRoutes =
            [
                new("email", "EmailMockAgnostic", true),
                new("email", "EmailMockAgnosticHttp", false),
                new("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) }
            ];
            Assert.Equal(expectedRoutes, api.GetRequiredService<IOperatorCatalog>().Routes);
            Assert.Empty(api.GetServices<IMessageSender>());
            Assert.Empty(api.GetKeyedServices<IMessageSender>(TelegramKey));
            Assert.Empty(api.GetKeyedServices<IMessageSender>(ContactChannel.Telegram));
        }

        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltInModules());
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
        var configuration = Config(("TELEGRAM_SEND_MODE", mode));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration)));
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
        var configuration = Config(("Operators:telegram-bot:Enabled", "true"));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => AddWorker(services, configuration));
        Assert.Equal("TelegramInvalidBaseUrl", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender)
            && (Equals(descriptor.ServiceKey, TelegramKey) || Equals(descriptor.ServiceKey, ContactChannel.Telegram)));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
    }

    [Fact]
    public async Task TelegramWithoutEnabledFlagKeepsModuleOff()
    {
        var services = new ServiceCollection();
        await AddWorker(services, Config());
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { LocalKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.False(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
    }

    [Theory]
    [InlineData("Operators:EmailMockAgnostic:Enabled")]
    [InlineData("Operators:EmailMockAgnosticHttp:Enabled")]
    public async Task ProdRejectsEnabledTestEmailModuleNamingKey(string enabledKey)
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            (enabledKey, "true"), ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000"));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => AddWorker(services, configuration));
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
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", mode));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => AddWorker(services, configuration));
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
        var configuration = Config(("TEST_SENDER_MODE", mode));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => AddWorker(services, configuration));
        Assert.Equal("TEST_SENDER_MODE: invalid or missing configuration.", error.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
    }

    [Fact]
    public async Task MissingSenderModeWithEnabledFlagRegistersModule()
    {
        var services = new ServiceCollection();
        await AddWorker(services, Config(("TEST_SENDER_MODE", null),
            ("Operators:EmailMockAgnostic:Enabled", "true")));
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { LocalKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(LocalKey));
    }

    [Fact]
    public async Task TelegramRouteIsAddedOncePerRegistrationPath()
    {
        // Модульный путь: запись маршрута добавляет только оркестратор.
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test");
        await AddWorker(services, BothEmailsAndFakeTelegram());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OperatorRoute)
            && descriptor.ImplementationInstance is OperatorRoute { Channel: ContactChannel.Telegram });
        await using var provider = services.BuildServiceProvider();
        var route = Assert.Single(provider.GetRequiredService<IOperatorCatalog>().Routes,
            r => r.Channel == ContactChannel.Telegram);
        Assert.Equal("telegram-bot", route.Name);
        Assert.True(route.Enabled);
        Assert.True(route.RequiresIsolation);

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
        Assert.True(wrapperRoute.RequiresIsolation);
        Assert.IsType<TelegramSender>(wrapperProvider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.IsType<TelegramSender>(wrapperProvider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
    }

    [Fact]
    public async Task LegacyChannelOwnerIsPublishedOnlyByModuleThatRegisteredChannelKey()
    {
        var localServices = new ServiceCollection();
        await AddWorker(localServices, Config());
        await using var local = localServices.BuildServiceProvider();
        Assert.Equal(LocalKey, local.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Email));

        var httpConfiguration = Config(
            ("TEST_SENDER_MODE", "http"),
            ("Operators:EmailMockAgnostic:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000"));
        var httpServices = new ServiceCollection();
        await AddWorker(httpServices, httpConfiguration);
        await using var http = httpServices.BuildServiceProvider();
        Assert.Equal(HttpKey, http.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Email));

        // Оба Email включены, но переходный режим не задан: канальный ключ никем не зарегистрирован.
        var noModeConfiguration = Config(
            ("TEST_SENDER_MODE", null),
            ("Operators:EmailMockAgnostic:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000"));
        var noModeServices = new ServiceCollection();
        await AddWorker(noModeServices, noModeConfiguration);
        await using var noMode = noModeServices.BuildServiceProvider();
        Assert.Null(noMode.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Email));

        var telegramConfiguration = Config(
            ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"),
            ("TELEGRAM_API_BASE_URL", "http://127.0.0.1:8081"));
        var telegramServices = new ServiceCollection();
        await AddWorker(telegramServices, telegramConfiguration);
        await using var telegram = telegramServices.BuildServiceProvider();
        Assert.Equal(TelegramKey, telegram.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Telegram));
        Assert.Null(telegram.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Email));

        // API строит только каталог и не регистрирует отправителей Worker.
        var apiServices = new ServiceCollection().AddOperatorCatalog(BothEmailsAndFakeTelegram(), PackCallEnvironment.Test);
        await using var api = apiServices.BuildServiceProvider();
        var apiCatalog = api.GetRequiredService<IOperatorCatalog>();
        Assert.Null(apiCatalog.LegacyOwner(ContactChannel.Email));
        Assert.Null(apiCatalog.LegacyOwner(ContactChannel.Telegram));
    }

    [Fact]
    public void AmbiguousLegacyChannelOwnerFailsConfiguration()
    {
        var services = new ServiceCollection();
        services.AddOperatorRoute(LocalKey, enabled: true, legacyChannelKey: true);
        services.AddOperatorRoute(HttpKey, enabled: true, legacyChannelKey: true);
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<PackCallConfigurationException>(
            () => provider.GetRequiredService<IOperatorCatalog>());

        Assert.Contains(ContactChannel.Email, error.Message);
        Assert.Contains(LocalKey.ToString(), error.Message);
        Assert.Contains(HttpKey.ToString(), error.Message);
    }

    [Fact]
    public async Task ProdWorkerRejectsMissingTokenDuringPreparationBeforeHttp()
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345"));
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=operator_module_test").AddLogging();
        await AddWorker(services, configuration);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IMessageSender)
            && (Equals(descriptor.ServiceKey, TelegramKey) || Equals(descriptor.ServiceKey, ContactChannel.Telegram)));
        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => initializer.PrepareAsync(default));
        Assert.Equal("TelegramInvalidBotToken", error.Message);
        Assert.Null(error.InnerException);
        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
    }

    [Fact]
    public async Task InvalidEnabledFlagNamesKey()
    {
        var configuration = Config(("Operators:EmailMockAgnostic:Enabled", "yes"));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => AddWorker(services, configuration));
        Assert.Equal("Operators:EmailMockAgnostic:Enabled: invalid or missing configuration.", error.Message);
    }

    [Theory]
    [InlineData("http://localhost/path", null, "Operators:EmailMockAgnosticHttp:Url: invalid or missing configuration.")]
    [InlineData("http://localhost:8000", "31", "Operators:EmailMockAgnosticHttp:TimeoutSeconds: invalid or missing configuration.")]
    public async Task HttpSliceReusesLegacyValidationRules(string url, string? timeout, string expected)
    {
        var configuration = Config(("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Url", url), ("Operators:EmailMockAgnosticHttp:TimeoutSeconds", timeout));
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => AddWorker(services, configuration));
        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public async Task NoEnabledModulesLeaveEmptyConfiguredOperators()
    {
        var services = new ServiceCollection();
        await AddWorker(services, Config(("TEST_SENDER_MODE", null)));
        await using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.False(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.All(provider.GetRequiredService<IOperatorCatalog>().Routes, route => Assert.False(route.Enabled));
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
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test);
        await using var provider = services.BuildServiceProvider();

        var expected = new OperatorMeasurementProfile(expectedMode, TimeSpan.FromSeconds(expectedTimeoutSeconds), expectedSimulate);
        Assert.Equal(expected, provider.GetRequiredService<OperatorMeasurementProfile>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OperatorMeasurementProfile));
    }

    [Fact]
    public async Task ModuleWithoutProfileFallsBackToDefaultProfile()
    {
        IOperatorModule module = new ProbeModule(ContactChannel.Email, "ProbeOperator");
        var description = module.DescribeRoute(Config(), PackCallEnvironment.Test);
        Assert.True(description.Enabled);
        Assert.Null(description.MeasurementProfile);

        var services = new ServiceCollection();
        await services.AddWorkerOperatorsAsync(Config(("TEST_SENDER_MODE", null)), PackCallEnvironment.Test, [module]);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(OperatorMeasurementProfile.Default, provider.GetRequiredService<OperatorMeasurementProfile>());
    }

    private sealed class ProbeModule(string channel, string name) : IOperatorModule
    {
        public bool Registered { get; private set; }
        public OperatorKey Key => new(channel, name);
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];
        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment) =>
            new(true, null);
        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            Registered = true;
            return Task.CompletedTask;
        }
    }

    public sealed class ConsumerOnlyModule : IOperatorModule
    {
        public OperatorKey Key => new(ContactChannel.Email, "ConsumerOnly");
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];
        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment) =>
            new(true, null);
        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class NamedChannel(string name) : IChannel
    {
        public string Name => name;
        public string? ValidateMessage(string text) => null;
        public string NormalizeAddress(string? address) => address ?? "";
    }
}
