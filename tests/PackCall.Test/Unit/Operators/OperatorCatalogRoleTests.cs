using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

// E09-REQ-14/15: общий каталог API/Worker, ранняя проверка ключей и граница зависимостей только Worker.
[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
[Collection("ChannelRegistry")]
public sealed class OperatorCatalogRoleTests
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

    private static IOperatorModule[] BuiltInModules() =>
        [new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule(), new TelegramBotModule()];

    public static TheoryData<string> InvalidNames => new()
    {
        "", " ", "   ", "has space", "tab\tname", "line\nname", "nbsp\u00A0name", "\0", "nul\0name", new string('x', 65)
    };

    private static void AssertNoSenderDescriptors(IServiceCollection services) =>
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));

    private static void AssertNoCatalogPublished(IServiceCollection services)
    {
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(OperatorRoute));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(OperatorMeasurementProfile));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IChannelOperatorAvailability));
    }

    private static void AssertNothingPublished(IServiceCollection services)
    {
        AssertNoCatalogPublished(services);
        AssertNoSenderDescriptors(services);
    }

    private static void AssertNoKeyedSenders(IServiceProvider provider, params object[] keys)
    {
        Assert.Empty(provider.GetServices<IMessageSender>());
        foreach (var key in keys)
        {
            Assert.Empty(provider.GetKeyedServices<IMessageSender>(key));
            Assert.Null(provider.GetKeyedService<IMessageSender>(key));
        }
    }

    [Fact]
    public async Task ApiAndWorkerPublishSameOrdinalCatalogFromDifferentModuleOrders()
    {
        var configuration = BothEmailsAndFakeTelegram();
        var apiDisabled = new CountingModule(new OperatorKey(ContactChannel.Email, "Preview"), enabled: false);
        var workerDisabled = new CountingModule(new OperatorKey(ContactChannel.Email, "Preview"), enabled: false);
        IOperatorModule[] apiInput =
            [new TelegramBotModule(), new EmailMockAgnosticHttpModule(), apiDisabled, new EmailMockAgnosticModule()];
        IOperatorModule[] workerInput =
            [new EmailMockAgnosticModule(), workerDisabled, new EmailMockAgnosticHttpModule(), new TelegramBotModule()];
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, apiInput);
        var workerServices = new ServiceCollection().AddStorage("Host=localhost;Database=catalog_role_test");
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, workerInput);
        await using var api = apiServices.BuildServiceProvider();
        await using var worker = workerServices.BuildServiceProvider();

        OperatorRoute[] expectedRoutes =
        [
            new("email", "EmailMockAgnostic", true),
            new("email", "EmailMockAgnosticHttp", true),
            new("email", "Preview", false),
            new("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) }
        ];
        var apiRoutes = api.GetRequiredService<IOperatorCatalog>().Routes;
        var workerRoutes = worker.GetRequiredService<IOperatorCatalog>().Routes;
        Assert.Equal(expectedRoutes, apiRoutes);
        Assert.Equal(expectedRoutes, workerRoutes);
        Assert.Equal(new[] { LocalKey, HttpKey, TelegramKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Equal(new[] { LocalKey, HttpKey, TelegramKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.DoesNotContain(apiRoutes, route => route.Name == "Absent");
        Assert.DoesNotContain(workerRoutes, route => route.Channel == "email" && route.Name == "Absent");
        Assert.Equal(1, apiDisabled.DescribeCalls);
        Assert.Equal(0, apiDisabled.RegisterCalls);
        Assert.Equal(1, workerDisabled.DescribeCalls);
        Assert.Equal(0, workerDisabled.RegisterCalls);
    }

    [Fact]
    public async Task AllDisabledBuiltInsKeepAllKnownPairsAndRegisterNothing()
    {
        var configuration = Config(("TEST_SENDER_MODE", null), ("Operators:telegram-bot:Enabled", "false"));
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltInModules());
        var workerServices = new ServiceCollection();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltInModules());
        await using var api = apiServices.BuildServiceProvider();
        await using var worker = workerServices.BuildServiceProvider();
        OperatorRoute[] expectedRoutes =
        [
            new("email", "EmailMockAgnostic", false),
            new("email", "EmailMockAgnosticHttp", false),
            new("telegram", "telegram-bot", false, true)
        ];

        Assert.Equal(expectedRoutes, api.GetRequiredService<IOperatorCatalog>().Routes);
        Assert.Equal(expectedRoutes, worker.GetRequiredService<IOperatorCatalog>().Routes);
        Assert.Empty(api.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Empty(worker.GetRequiredService<ConfiguredOperators>().Keys);
        AssertNoKeyedSenders(api, LocalKey, HttpKey, TelegramKey, ContactChannel.Email, ContactChannel.Telegram);
        AssertNoKeyedSenders(worker, LocalKey, HttpKey, TelegramKey, ContactChannel.Email, ContactChannel.Telegram);
        AssertNoSenderDescriptors(apiServices);
        AssertNoSenderDescriptors(workerServices);
        Assert.False(api.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.False(api.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
        Assert.False(worker.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.False(worker.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
    }

    private static async Task<PackCallConfigurationException> AssertRejectedBeforeModuleCalls(
        IReadOnlyList<IOperatorModule> modules, IConfiguration configuration)
    {
        var catalogServices = new ServiceCollection();
        var catalogError = Assert.Throws<PackCallConfigurationException>(() =>
            catalogServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, modules));
        AssertNothingPublished(catalogServices);
        var workerServices = new ServiceCollection();
        var workerError = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, modules));
        AssertNothingPublished(workerServices);
        Assert.Equal(catalogError.Message, workerError.Message);
        foreach (var module in modules.OfType<CountingModule>())
        {
            Assert.Equal(0, module.DescribeCalls);
            Assert.Equal(0, module.RegisterCalls);
            Assert.Equal(0, module.FactoryCalls);
            Assert.Equal(0, module.ClientCreations);
        }
        return catalogError;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task DuplicateKeysIncludingDisabledAreRejectedBeforeAnyModuleCall(bool firstEnabled, bool secondEnabled)
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var first = new CountingModule(new OperatorKey(ContactChannel.Email, "ProbeDup"),
            enabled: firstEnabled, registerSender: true);
        var second = new CountingModule(new OperatorKey(ContactChannel.Email, "ProbeDup"),
            enabled: secondEnabled, registerSender: true);

        var error = await AssertRejectedBeforeModuleCalls([first, second], configuration);
        Assert.Contains("email/ProbeDup", error.Message);
        var reordered = await AssertRejectedBeforeModuleCalls([second, first], configuration);
        Assert.Equal(error.Message, reordered.Message);
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public async Task InvalidOperatorNamesAreRejectedBeforeAnyModuleCallAndOrderIndependent(string name)
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var invalid = new CountingModule(new OperatorKey(ContactChannel.Email, name), registerSender: true);
        var neighbor = new CountingModule(new OperatorKey(ContactChannel.Email, "ValidNeighbor"), registerSender: true);
        var error = await AssertRejectedBeforeModuleCalls([invalid, neighbor], configuration);
        Assert.Contains("email/", error.Message);
        if (name.Length > 0) Assert.Contains(name, error.Message);

        var invalidReversed = new CountingModule(new OperatorKey(ContactChannel.Email, name), registerSender: true);
        var neighborReversed = new CountingModule(new OperatorKey(ContactChannel.Email, "ValidNeighbor"), registerSender: true);
        var same = await AssertRejectedBeforeModuleCalls([neighborReversed, invalidReversed], configuration);
        Assert.Equal(error.Message, same.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("bad channel")]
    [InlineData("bad\0channel")]
    public async Task InvalidChannelNamesAreRejectedBeforeAnyModuleCall(string channel)
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var invalid = new CountingModule(new OperatorKey(channel, "ProbeOperator"), registerSender: true);
        var neighbor = new CountingModule(new OperatorKey(ContactChannel.Email, "ValidNeighbor"), registerSender: true);
        var error = await AssertRejectedBeforeModuleCalls([invalid, neighbor], configuration);
        Assert.Contains(channel, error.Message);
        Assert.Contains($"{channel}/ProbeOperator", error.Message);
    }

    [Fact]
    public async Task UnknownChannelIsRejectedBeforeAnyModuleCall()
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var unknown = new CountingModule(new OperatorKey("sms", "ProbeOperator"), registerSender: true);
        var error = await AssertRejectedBeforeModuleCalls([unknown], configuration);
        Assert.Contains("sms", error.Message);
        Assert.Contains("sms/ProbeOperator", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperatorNameOf64ScalarValuesIsAcceptedWithSnapshotAndWorkerRegistration(bool astral)
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var name = astral ? string.Concat(Enumerable.Repeat("🎯", 64)) : new string('n', 64);
        var key = new OperatorKey(ContactChannel.Email, name);
        var apiModule = new CountingModule(key, profile: null, registerSender: false);
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [apiModule]);
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { key }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Equal(new[] { new OperatorRoute("email", name, true) },
                api.GetRequiredService<IOperatorCatalog>().Routes);
            Assert.Equal(1, apiModule.DescribeCalls);
            Assert.Equal(0, apiModule.RegisterCalls);
            AssertNoSenderDescriptors(apiServices);
        }

        var workerModule = new CountingModule(key, profile: null, registerSender: true);
        var workerServices = new ServiceCollection();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, [workerModule]);
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(new[] { new OperatorRoute("email", name, true) },
            worker.GetRequiredService<IOperatorCatalog>().Routes);
        Assert.Equal(1, workerModule.DescribeCalls);
        Assert.Equal(1, workerModule.RegisterCalls);
        Assert.IsType<CountingSender>(worker.GetRequiredKeyedService<IMessageSender>(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperatorNameOf65ScalarValuesIsRejectedBeforeAnyModuleCall(bool astral)
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var name = astral ? string.Concat(Enumerable.Repeat("🎯", 65)) : new string('n', 65);
        var invalid = new CountingModule(new OperatorKey(ContactChannel.Email, name), registerSender: true);
        var neighbor = new CountingModule(new OperatorKey(ContactChannel.Email, "ValidNeighbor"), registerSender: true);
        var error = await AssertRejectedBeforeModuleCalls([invalid, neighbor], configuration);
        Assert.Contains(name, error.Message);
        Assert.Contains("email/", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnabledModuleOutsideSupportedEnvironmentStopsBothHostsBeforeRegistration(bool worker)
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null));
        var module = new CountingModule(new OperatorKey(ContactChannel.Email, "ProbeTestOnly"),
            supported: [PackCallEnvironment.Test], registerSender: true);
        var services = new ServiceCollection();
        if (worker)
        {
            var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
                services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Prod, [module]));
            Assert.Contains("email/ProbeTestOnly", error.Message);
            Assert.Contains("prod", error.Message);
        }
        else
        {
            var error = Assert.Throws<PackCallConfigurationException>(() =>
                services.AddOperatorCatalog(configuration, PackCallEnvironment.Prod, [module]));
            Assert.Contains("email/ProbeTestOnly", error.Message);
            Assert.Contains("prod", error.Message);
        }
        Assert.Equal(1, module.DescribeCalls);
        Assert.Equal(0, module.RegisterCalls);
        Assert.Equal(0, module.FactoryCalls);
        Assert.Equal(0, module.ClientCreations);
        AssertNothingPublished(services);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProdRejectsEnabledTestEmailAndTransitionalModeOnBothHostsBeforeRegistration(bool worker)
    {
        foreach (var configuration in new[]
        {
            Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
                ("Operators:EmailMockAgnostic:Enabled", "true")),
            Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
                ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
                ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:8000")),
            Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
                ("Operators:EmailMockAgnosticHttp:Enabled", "true")),
            Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
                ("Operators:EmailMockAgnostic:Enabled", "true"),
                ("Operators:EmailMockAgnostic:SimulateErrors", "not-a-bool")),
            Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", "inprocess"))
        })
        {
            var services = new ServiceCollection();
            PackCallConfigurationException error;
            if (worker)
                error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
                    services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Prod));
            else
                error = Assert.Throws<PackCallConfigurationException>(() =>
                    services.AddOperatorCatalog(configuration, PackCallEnvironment.Prod));
            Assert.True(error.Message.Contains("email/EmailMockAgnostic", StringComparison.Ordinal)
                || error.Message.Contains("TEST_SENDER_MODE", StringComparison.Ordinal));
            Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
            Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
        }
    }

    [Fact]
    public async Task InvalidFlagAndInvalidTestSenderModeRejectBothHostsBeforePublication()
    {
        var invalidFlag = Config(("Operators:EmailMockAgnostic:Enabled", "yes"));
        var invalidMode = Config(("TEST_SENDER_MODE", "bogus"));
        foreach (var (configuration, expected) in new[]
        {
            (invalidFlag, "Operators:EmailMockAgnostic:Enabled: invalid or missing configuration."),
            (invalidMode, "TEST_SENDER_MODE: invalid or missing configuration.")
        })
        {
            var catalogServices = new ServiceCollection();
            var catalogError = Assert.Throws<PackCallConfigurationException>(() =>
                catalogServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test));
            Assert.Equal(expected, catalogError.Message);
            AssertNothingPublished(catalogServices);

            var workerServices = new ServiceCollection();
            var workerError = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
                workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test));
            Assert.Equal(expected, workerError.Message);
            AssertNothingPublished(workerServices);
        }
    }

    [Fact]
    public async Task ApiCatalogListsBothEmailsAndFakeTelegramWithoutCreatingSenders()
    {
        var configuration = BothEmailsAndFakeTelegram();
        var getMeCalls = 0;
        var telegram = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref getMeCalls);
            throw new InvalidOperationException("getMe must not be called by API");
        });
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test,
            [telegram, new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule()]);
        await using var api = apiServices.BuildServiceProvider();

        OperatorRoute[] expectedRoutes =
        [
            new("email", "EmailMockAgnostic", true),
            new("email", "EmailMockAgnosticHttp", true),
            new("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) }
        ];
        Assert.Equal(expectedRoutes, api.GetRequiredService<IOperatorCatalog>().Routes);
        Assert.Equal(new[] { LocalKey, HttpKey, TelegramKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
        AssertNoSenderDescriptors(apiServices);
        AssertNoKeyedSenders(api, LocalKey, HttpKey, TelegramKey, ContactChannel.Email, ContactChannel.Telegram, "absent");
        var availability = api.GetRequiredService<IChannelOperatorAvailability>();
        Assert.False(availability.HasOperator(ContactChannel.Email));
        Assert.False(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.HasOperator("absent"));
        Assert.Equal(0, Volatile.Read(ref getMeCalls));
        Assert.Equal("http", api.GetRequiredService<OperatorMeasurementProfile>().Mode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api-must-not-read-this-token")]
    public async Task ProdApiTelegramRouteDoesNotRequireOrReadToken(string? token)
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345"),
            ("TELEGRAM_BOT_TOKEN", token));
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Prod, BuiltInModules());
        await using var api = apiServices.BuildServiceProvider();

        Assert.Equal(new[] { TelegramKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
        OperatorRoute[] expectedRoutes =
        [
            new("email", "EmailMockAgnostic", false),
            new("email", "EmailMockAgnosticHttp", false),
            new("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) }
        ];
        Assert.Equal(expectedRoutes, api.GetRequiredService<IOperatorCatalog>().Routes);
        AssertNoSenderDescriptors(apiServices);
        AssertNoKeyedSenders(api, TelegramKey, ContactChannel.Telegram, "absent");
        Assert.False(api.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
    }

    [Fact]
    public async Task CountingModuleFactoriesAndClientsAreCreatedOnlyByWorker()
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var key = new OperatorKey(ContactChannel.Email, "CountingOperator");
        var profile = new OperatorMeasurementProfile("inprocess", TimeSpan.FromSeconds(3), true);
        var apiModule = new CountingModule(key, profile: profile, registerSender: true);
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [apiModule]);
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { key }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Equal(new[] { new OperatorRoute("email", "CountingOperator", true) },
                api.GetRequiredService<IOperatorCatalog>().Routes);
            Assert.Equal(profile, api.GetRequiredService<OperatorMeasurementProfile>());
            AssertNoSenderDescriptors(apiServices);
            AssertNoKeyedSenders(api, key, ContactChannel.Email, "absent");
            Assert.False(api.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
            Assert.Equal(1, apiModule.DescribeCalls);
            Assert.Equal(0, apiModule.RegisterCalls);
            Assert.Equal(0, apiModule.FactoryCalls);
            Assert.Equal(0, apiModule.ClientCreations);
        }

        var workerModule = new CountingModule(key, profile: profile, registerSender: true);
        var workerServices = new ServiceCollection();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, [workerModule]);
        Assert.Equal(1, workerModule.DescribeCalls);
        Assert.Equal(1, workerModule.RegisterCalls);
        Assert.Equal(0, workerModule.FactoryCalls);
        Assert.Equal(0, workerModule.ClientCreations);
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(profile, worker.GetRequiredService<OperatorMeasurementProfile>());
        var byPair = worker.GetRequiredKeyedService<IMessageSender>(key);
        var byChannel = worker.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email);
        Assert.IsType<CountingSender>(byPair);
        Assert.IsType<CountingSender>(byChannel);
        Assert.NotSame(byPair, byChannel);
        Assert.Same(byPair, worker.GetRequiredKeyedService<IMessageSender>(key));
        Assert.Equal(2, workerModule.FactoryCalls);
        Assert.Equal(2, workerModule.ClientCreations);
        Assert.True(worker.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.Empty(worker.GetServices<IMessageSender>());
    }

    [Fact]
    public async Task WorkerDependencyFailureStopsBeforeCatalogPublication()
    {
        var configuration = Config(("TEST_SENDER_MODE", null));
        var earlier = new CountingModule(new OperatorKey(ContactChannel.Email, "AValidBeforeFailure"),
            registerSender: true);
        var failing = new CountingModule(new OperatorKey(ContactChannel.Email, "ZDependencyFailure"),
            throwOnRegister: true);
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test,
            [new CountingModule(new OperatorKey(ContactChannel.Email, "ZDependencyFailure"), throwOnRegister: true)]);
        Assert.Contains(apiServices, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
        AssertNoSenderDescriptors(apiServices);

        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, [failing, earlier]));
        Assert.Equal("dependency failure", error.Message);
        Assert.Equal(1, earlier.DescribeCalls);
        Assert.Equal(1, earlier.RegisterCalls);
        Assert.Equal(1, failing.RegisterCalls);
        AssertNoCatalogPublished(services);
    }

    [Fact]
    public async Task WorkerLiveTelegramDefersGetMeToPreparationAfterRegistrationAndPublication()
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345"),
            ("TELEGRAM_BOT_TOKEN", "123:token-marker"));
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=telegram_role_test").AddLogging();
        var getMeCalls = 0;
        var senderCountBeforeGetMe = 0;
        var catalogPublishedBeforeGetMe = true;
        var module = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref getMeCalls);
            senderCountBeforeGetMe = services.Count(descriptor => descriptor.ServiceType == typeof(IMessageSender));
            catalogPublishedBeforeGetMe = services.Any(descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
            return Task.FromResult(777L);
        });

        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Prod, [module]);
        Assert.Equal(0, Volatile.Read(ref getMeCalls));
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.IsReady(TelegramKey));
        var notPrepared = Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        Assert.Contains("not prepared", notPrepared.Message);
        Assert.Equal(0, Volatile.Read(ref getMeCalls));

        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));
        await initializer.PrepareAsync(default);
        await initializer.PrepareAsync(default);
        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        Assert.Equal(2, senderCountBeforeGetMe);
        Assert.True(catalogPublishedBeforeGetMe);
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.True(availability.IsReady(TelegramKey));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.Equal(1, Volatile.Read(ref getMeCalls));
    }

    [Fact]
    public async Task WorkerLiveTelegramGetMeFailurePropagatesFromPreparationAndKeepsUnpreparedFactoryBlocked()
    {
        var configuration = Config(("PACKCALL_ENVIRONMENT", "prod"), ("TEST_SENDER_MODE", null),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_TEST_CHAT_ID", "12345"),
            ("TELEGRAM_BOT_TOKEN", "123:token-marker"));
        var services = new ServiceCollection().AddStorage("Host=localhost;Database=telegram_role_test").AddLogging();
        var module = new TelegramBotModule((_, _) =>
            Task.FromException<long>(new PackCallConfigurationException("TelegramGetMeFailed")));

        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Prod, [module]);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.IsReady(TelegramKey));
        var initializer = Assert.Single(provider.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => initializer.PrepareAsync(default));
        Assert.Equal("TelegramGetMeFailed", error.Message);
        Assert.False(availability.IsReady(TelegramKey));
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredKeyedService<IMessageSender>(TelegramKey));
    }

    private sealed class CountingSender : IMessageSender
    {
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
            Task.FromResult(SendResult.Success());
    }

    private sealed class CountingModule : IOperatorModule
    {
        private readonly bool _enabled;
        private readonly bool _throwOnRegister;
        private readonly bool _registerSender;

        public CountingModule(OperatorKey key, bool enabled = true, OperatorMeasurementProfile? profile = null,
            IReadOnlyList<PackCallEnvironment>? supported = null, bool throwOnRegister = false,
            bool registerSender = false)
        {
            Key = key;
            _enabled = enabled;
            Profile = profile;
            SupportedEnvironments = supported ?? [PackCallEnvironment.Test, PackCallEnvironment.Prod];
            _throwOnRegister = throwOnRegister;
            _registerSender = registerSender;
        }

        public int DescribeCalls;
        public int RegisterCalls;
        public int FactoryCalls;
        public int ClientCreations;

        public OperatorKey Key { get; }
        public OperatorMeasurementProfile? Profile { get; }
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; }

        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
        {
            Interlocked.Increment(ref DescribeCalls);
            return new OperatorRouteDescription(_enabled, _enabled ? Profile : null);
        }

        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            Interlocked.Increment(ref RegisterCalls);
            if (_throwOnRegister)
                throw new InvalidOperationException("dependency failure");
            if (_registerSender)
            {
                services.AddKeyedSingleton<IMessageSender>(Key, (_, _) => CreateSender());
                services.AddKeyedSingleton<IMessageSender>(Key.Channel, (_, _) => CreateSender());
            }
            return Task.CompletedTask;
        }

        private IMessageSender CreateSender()
        {
            Interlocked.Increment(ref FactoryCalls);
            // Создание клиента провайдера происходит только внутри фабрики отправителя.
            Interlocked.Increment(ref ClientCreations);
            return new CountingSender();
        }
    }
}
