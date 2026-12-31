using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

// E09-REQ-16/17/18: канонические срезы операторов, псевдонимы встроенных пар и границы TEST_*.
[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public sealed class OperatorSettingsIsolationTests
{
    private static readonly OperatorKey LocalKey = new(ContactChannel.Email, "EmailMockAgnostic");
    private static readonly OperatorKey HttpKey = new(ContactChannel.Email, "EmailMockAgnosticHttp");
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static IOperatorModule[] BuiltIns() =>
        [new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule(), new TelegramBotModule()];

    private static ServiceCollection WorkerServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISendQuotaStore>(new RecordingQuotaStore());
        return services;
    }

    private static void AssertNothingPublished(IServiceCollection services)
    {
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(OperatorRoute));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(OperatorMeasurementProfile));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IChannelOperatorAvailability));
    }

    private static async Task<PackCallConfigurationException> AssertRejectedBothHosts(
        IReadOnlyList<IOperatorModule> modules, IConfiguration configuration,
        PackCallEnvironment environment = PackCallEnvironment.Test)
    {
        var catalogServices = new ServiceCollection();
        var catalogError = Assert.Throws<PackCallConfigurationException>(() =>
            catalogServices.AddOperatorCatalog(configuration, environment, modules));
        AssertNothingPublished(catalogServices);

        var workerServices = WorkerServices();
        var workerError = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            workerServices.AddWorkerOperatorsAsync(configuration, environment, modules));
        AssertNothingPublished(workerServices);
        Assert.Equal(catalogError.Message, workerError.Message);

        foreach (var module in modules.OfType<CountingModule>())
        {
            Assert.Equal(0, module.DescribeCalls);
            Assert.Equal(0, module.RegisterCalls);
        }
        return catalogError;
    }

    [Fact]
    public async Task SameNameOnDifferentChannelsReadsOnlyOwnCanonicalSlice()
    {
        var configuration = Config(
            ("Operators:email:Same:Enabled", "true"),
            ("Operators:email:Same:Marker", "email-marker"),
            ("Operators:telegram:Same:Enabled", "true"),
            ("Operators:telegram:Same:Marker", "telegram-marker"));
        var emailKey = new OperatorKey(ContactChannel.Email, "Same");
        var telegramKey = new OperatorKey(ContactChannel.Telegram, "Same");

        var apiEmail = new SliceModule(emailKey);
        var apiTelegram = new SliceModule(telegramKey);
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [apiTelegram, apiEmail]);
        Assert.Equal("email-marker", apiEmail.Marker);
        Assert.Equal("telegram-marker", apiTelegram.Marker);
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { emailKey, telegramKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Equal(new[] { new OperatorRoute("email", "Same", true), new OperatorRoute("telegram", "Same", true) },
                api.GetRequiredService<IOperatorCatalog>().Routes);
            Assert.Empty(api.GetServices<IMessageSender>());
            Assert.Empty(api.GetKeyedServices<IMessageSender>(emailKey));
            Assert.Empty(api.GetKeyedServices<IMessageSender>(telegramKey));
        }

        var workerEmail = new SliceModule(emailKey);
        var workerTelegram = new SliceModule(telegramKey);
        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test,
            [workerTelegram, workerEmail]);
        Assert.Equal("email-marker", workerEmail.Marker);
        Assert.Equal("telegram-marker", workerTelegram.Marker);
        Assert.Equal(1, workerEmail.RegisterCalls);
        Assert.Equal(1, workerTelegram.RegisterCalls);
        await using (var worker = workerServices.BuildServiceProvider())
        {
            var emailSender = Assert.IsType<MarkerSender>(worker.GetRequiredKeyedService<IMessageSender>(emailKey));
            var telegramSender = Assert.IsType<MarkerSender>(worker.GetRequiredKeyedService<IMessageSender>(telegramKey));
            Assert.Equal("email-marker", emailSender.Marker);
            Assert.Equal("telegram-marker", telegramSender.Marker);
            Assert.NotSame(emailSender, telegramSender);
            Assert.Equal(new[] { emailKey, telegramKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        }
    }

    [Fact]
    public async Task CanonicalPathCaseCollisionRejectsBothHostsBeforeDescribeOrRegister()
    {
        var configuration = Config(
            ("Operators:email:Same:Marker", "secret-marker"),
            ("Operators:email:same:Marker", "other-secret-marker"));
        var upper = new CountingModule(new OperatorKey(ContactChannel.Email, "Same"));
        var lower = new CountingModule(new OperatorKey(ContactChannel.Email, "same"));

        var error = await AssertRejectedBothHosts([lower, upper], configuration);
        Assert.Contains("Operators:email:Same", error.Message);
        Assert.Contains("Operators:email:same", error.Message);
        Assert.DoesNotContain("secret-marker", error.Message);

        var first = new CountingModule(new OperatorKey(ContactChannel.Email, "Same"));
        var second = new CountingModule(new OperatorKey(ContactChannel.Email, "same"));
        var reordered = await AssertRejectedBothHosts([first, second], configuration);
        Assert.Equal(error.Message, reordered.Message);
    }

    [Theory]
    [InlineData("email", "EmailMockAgnostic", "Enabled", "true", "false")]
    [InlineData("email", "EmailMockAgnostic", "SimulateErrors", "true", "false")]
    [InlineData("email", "EmailMockAgnostic", "Url", "http://left.example.test", "http://right.example.test")]
    [InlineData("email", "EmailMockAgnostic", "TimeoutSeconds", "5", "7")]
    [InlineData("email", "EmailMockAgnosticHttp", "Enabled", "true", "false")]
    [InlineData("email", "EmailMockAgnosticHttp", "SimulateErrors", "true", "false")]
    [InlineData("email", "EmailMockAgnosticHttp", "Url", "http://left.example.test", "http://right.example.test")]
    [InlineData("email", "EmailMockAgnosticHttp", "TimeoutSeconds", "5", "7")]
    [InlineData("telegram", "telegram-bot", "Enabled", "true", "false")]
    public async Task LongAndShortSectionConflictRejectsBothHostsBeforeModuleCalls(
        string channel, string name, string parameter, string canonicalValue, string aliasValue)
    {
        var key = new OperatorKey(channel, name);
        var canonical = $"Operators:{channel}:{name}";
        var alias = LegacyAlias(key);
        var configuration = Config(
            ($"{canonical}:{parameter}", canonicalValue),
            ($"{alias}:{parameter}", aliasValue));
        var module = new CountingModule(key);

        var error = await AssertRejectedBothHosts([module], configuration);
        Assert.Contains($"{canonical}:{parameter}", error.Message);
        Assert.Contains($"{alias}:{parameter}", error.Message);
        Assert.DoesNotContain(canonicalValue, error.Message);
        Assert.DoesNotContain(aliasValue, error.Message);
    }

    [Fact]
    public async Task SectionConflictNeverLeaksValueMarker()
    {
        const string marker = "unique-secret-marker";
        var configuration = Config(
            ("Operators:email:EmailMockAgnosticHttp:Url", $"http://{marker}-left.example.test"),
            ("Operators:EmailMockAgnosticHttp:Url", $"http://{marker}-right.example.test"));
        var module = new CountingModule(HttpKey);

        var error = await AssertRejectedBothHosts([module], configuration);
        Assert.Contains("Operators:email:EmailMockAgnosticHttp:Url", error.Message);
        Assert.Contains("Operators:EmailMockAgnosticHttp:Url", error.Message);
        Assert.DoesNotContain(marker, error.Message);
    }

    [Fact]
    public async Task EqualLongAndShortSectionsAreAllowedOnBothHosts()
    {
        var configuration = Config(
            ("Operators:email:EmailMockAgnostic:Enabled", "true"),
            ("Operators:EmailMockAgnostic:Enabled", " TRUE "),
            ("Operators:email:EmailMockAgnostic:SimulateErrors", "true"),
            ("Operators:EmailMockAgnostic:SimulateErrors", "True"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "True"),
            ("Operators:email:EmailMockAgnosticHttp:SimulateErrors", "false"),
            ("Operators:EmailMockAgnosticHttp:SimulateErrors", " FALSE "),
            ("Operators:email:EmailMockAgnosticHttp:Url", "http://localhost:9000"),
            ("Operators:EmailMockAgnosticHttp:Url", "http://LOCALHOST:9000/"),
            ("Operators:email:EmailMockAgnosticHttp:TimeoutSeconds", "2.5"),
            ("Operators:EmailMockAgnosticHttp:TimeoutSeconds", "2.50"));

        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { LocalKey, HttpKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Empty(api.GetServices<IMessageSender>());
        }

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var worker = workerServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { LocalKey, HttpKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.True(worker.GetRequiredKeyedService<TestOperatorSettings>(LocalKey).SimulateErrors);
            var http = worker.GetRequiredKeyedService<TestOperatorSettings>(HttpKey);
            Assert.Equal(new Uri("http://localhost:9000"), http.OperatorUrl);
            Assert.Equal(TimeSpan.FromMilliseconds(2500), http.Timeout);
            Assert.IsType<MockEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(LocalKey));
            Assert.IsType<HttpTestEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(HttpKey));
        }
    }

    [Fact]
    public async Task LegacyAliasEnablesOnlyItsBuiltInPairAndNotSameNameOnOtherChannel()
    {
        var configuration = Config(
            ("Operators:EmailMockAgnostic:Enabled", "true"),
            ("Operators:EmailMockAgnostic:SimulateErrors", "true"));
        var otherKey = new OperatorKey(ContactChannel.Telegram, "EmailMockAgnostic");

        var apiOther = new SliceModule(otherKey);
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [.. BuiltIns(), apiOther]);
        Assert.Null(apiOther.Marker);
        await using (var api = apiServices.BuildServiceProvider())
        {
            var routes = api.GetRequiredService<IOperatorCatalog>().Routes;
            Assert.Contains(new OperatorRoute("email", "EmailMockAgnostic", true), routes);
            Assert.Contains(new OperatorRoute("telegram", "EmailMockAgnostic", false), routes);
            Assert.Equal(new[] { LocalKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
        }

        var workerOther = new SliceModule(otherKey);
        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test,
            [.. BuiltIns(), workerOther]);
        Assert.Null(workerOther.Marker);
        Assert.Equal(0, workerOther.RegisterCalls);
        await using (var worker = workerServices.BuildServiceProvider())
        {
            Assert.IsType<MockEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(LocalKey));
            Assert.True(worker.GetRequiredKeyedService<TestOperatorSettings>(LocalKey).SimulateErrors);
            Assert.Null(worker.GetKeyedService<IMessageSender>(otherKey));
            Assert.Null(worker.GetKeyedService<IMessageSender>(ContactChannel.Email));
            Assert.Equal(new[] { LocalKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        }
    }

    [Theory]
    [InlineData("inprocess", "false", typeof(MockEmailSender))]
    [InlineData("inprocess", "true", typeof(MockEmailSender))]
    [InlineData("http", "false", typeof(HttpTestEmailSender))]
    [InlineData("http", "true", typeof(HttpTestEmailSender))]
    public async Task CanonicalEmailSlicesAreIndependentAndOverrideLegacyValues(
        string legacyMode, string legacySimulate, Type expectedChannelSender)
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", legacyMode),
            ("TEST_SIMULATE_ERRORS", legacySimulate),
            ("TEST_OPERATOR_URL", "http://legacy-marker:9999"),
            ("TEST_OPERATOR_TIMEOUT_SECONDS", "9"),
            ("Operators:email:EmailMockAgnostic:Enabled", "true"),
            ("Operators:email:EmailMockAgnostic:SimulateErrors", "true"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:email:EmailMockAgnosticHttp:SimulateErrors", "false"),
            ("Operators:email:EmailMockAgnosticHttp:Url", "http://canonical-marker:9000"),
            ("Operators:email:EmailMockAgnosticHttp:TimeoutSeconds", "0.0011"));

        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { LocalKey, HttpKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Empty(api.GetServices<IMessageSender>());
            Assert.Equal("http", api.GetRequiredService<OperatorMeasurementProfile>().Mode);
        }

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        await using var worker = workerServices.BuildServiceProvider();
        var local = worker.GetRequiredKeyedService<TestOperatorSettings>(LocalKey);
        Assert.Equal(TestSenderMode.Inprocess, local.Mode);
        Assert.True(local.SimulateErrors);
        Assert.Equal(TimeSpan.FromSeconds(5), local.Timeout);
        Assert.Null(local.OperatorUrl);

        var http = worker.GetRequiredKeyedService<TestOperatorSettings>(HttpKey);
        Assert.Equal(TestSenderMode.Http, http.Mode);
        Assert.False(http.SimulateErrors);
        Assert.Equal(new Uri("http://canonical-marker:9000"), http.OperatorUrl);
        Assert.Equal(TimeSpan.FromMilliseconds(2), http.Timeout);

        Assert.IsType<MockEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(HttpKey));
        Assert.IsType(expectedChannelSender, worker.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.Equal(new[] { LocalKey, HttpKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
    }

    [Fact]
    public async Task CanonicalEnabledWithoutLegacyModeRegistersPairsButNoChannelAlias()
    {
        var configuration = Config(
            ("Operators:email:EmailMockAgnostic:Enabled", "true"),
            ("Operators:email:EmailMockAgnostic:SimulateErrors", "true"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:email:EmailMockAgnosticHttp:Url", "http://localhost:9000"),
            ("Operators:email:EmailMockAgnosticHttp:TimeoutSeconds", "1.1"));

        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { LocalKey, HttpKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Empty(api.GetServices<IMessageSender>());
        }

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(new[] { LocalKey, HttpKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Null(worker.GetKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.IsType<MockEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(HttpKey));
        Assert.True(worker.GetRequiredKeyedService<TestOperatorSettings>(LocalKey).SimulateErrors);
        var http = worker.GetRequiredKeyedService<TestOperatorSettings>(HttpKey);
        Assert.Equal(TestSenderMode.Http, http.Mode);
        Assert.Equal(TimeSpan.FromMilliseconds(1100), http.Timeout);
    }

    [Fact]
    public async Task CanonicalDisabledFlagOverridesMatchingLegacyMode()
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", "http"),
            ("TEST_OPERATOR_URL", "http://localhost:8000"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", "false"));

        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Empty(api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.All(api.GetRequiredService<IOperatorCatalog>().Routes, route => Assert.False(route.Enabled));
        }

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        Assert.DoesNotContain(workerServices, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Empty(worker.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.False(worker.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.Null(worker.GetKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.Null(worker.GetKeyedService<IMessageSender>(LocalKey));
        Assert.Null(worker.GetKeyedService<IMessageSender>(HttpKey));
    }

    [Theory]
    [InlineData("inprocess", typeof(MockEmailSender))]
    [InlineData("http", typeof(HttpTestEmailSender))]
    public async Task MissingSectionsWithLegacyModeEnableOnlyMatchingEmailAndReadLegacyParameters(
        string mode, Type expectedSender)
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", mode),
            ("TEST_SIMULATE_ERRORS", "true"),
            ("TEST_OPERATOR_URL", "http://legacy:9000"),
            ("TEST_OPERATOR_TIMEOUT_SECONDS", "0.0011"));
        var expectedKey = mode == "inprocess" ? LocalKey : HttpKey;
        var otherKey = mode == "inprocess" ? HttpKey : LocalKey;

        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { expectedKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Empty(api.GetServices<IMessageSender>());
        }

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(new[] { expectedKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Null(worker.GetKeyedService<TestOperatorSettings>(otherKey));
        Assert.Null(worker.GetKeyedService<IMessageSender>(otherKey));
        var settings = worker.GetRequiredKeyedService<TestOperatorSettings>(expectedKey);
        Assert.True(settings.SimulateErrors);
        Assert.IsType(expectedSender, worker.GetRequiredKeyedService<IMessageSender>(expectedKey));
        Assert.IsType(expectedSender, worker.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
        if (mode == "inprocess")
        {
            Assert.Equal(TestSenderMode.Inprocess, settings.Mode);
            Assert.Equal(TimeSpan.FromSeconds(5), settings.Timeout);
            Assert.Null(settings.OperatorUrl);
        }
        else
        {
            Assert.Equal(TestSenderMode.Http, settings.Mode);
            Assert.Equal(new Uri("http://legacy:9000"), settings.OperatorUrl);
            Assert.Equal(TimeSpan.FromMilliseconds(2), settings.Timeout);
        }
    }

    [Fact]
    public async Task MissingEnabledAndParametersFallBackIndividuallyToLegacyValues()
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", "http"),
            ("TEST_SIMULATE_ERRORS", "true"),
            ("TEST_OPERATOR_URL", "http://legacy:9999"),
            ("TEST_OPERATOR_TIMEOUT_SECONDS", "7"),
            ("Operators:email:EmailMockAgnosticHttp:Url", "http://section:9000"));

        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, BuiltIns());
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { HttpKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
        }

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(new[] { HttpKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        var settings = worker.GetRequiredKeyedService<TestOperatorSettings>(HttpKey);
        Assert.Equal(TestSenderMode.Http, settings.Mode);
        Assert.True(settings.SimulateErrors);
        Assert.Equal(new Uri("http://section:9000"), settings.OperatorUrl);
        Assert.Equal(TimeSpan.FromSeconds(7), settings.Timeout);
        Assert.IsType<HttpTestEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
    }

    [Fact]
    public async Task MissingEnabledAndParametersFallBackForLocalEmailSlice()
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", "inprocess"),
            ("TEST_SIMULATE_ERRORS", "false"),
            ("Operators:email:EmailMockAgnostic:SimulateErrors", "true"));

        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, BuiltIns());
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(new[] { LocalKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        var settings = worker.GetRequiredKeyedService<TestOperatorSettings>(LocalKey);
        Assert.Equal(TestSenderMode.Inprocess, settings.Mode);
        Assert.True(settings.SimulateErrors);
        Assert.Equal(TimeSpan.FromSeconds(5), settings.Timeout);
        Assert.Null(settings.OperatorUrl);
        Assert.IsType<MockEmailSender>(worker.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
    }

    [Theory]
    [InlineData("Operators:email:EmailMockAgnostic:Enabled")]
    [InlineData("Operators:EmailMockAgnostic:Enabled")]
    [InlineData("Operators:email:EmailMockAgnosticHttp:Enabled")]
    [InlineData("Operators:EmailMockAgnosticHttp:Enabled")]
    [InlineData("Operators:telegram:telegram-bot:Enabled")]
    [InlineData("Operators:telegram-bot:Enabled")]
    public async Task InvalidEnabledFlagRejectsBothHostsNamingFullKey(string enabledKey)
    {
        var configuration = Config((enabledKey, "yes"));
        var error = await AssertRejectedBothHosts(BuiltIns(), configuration);
        Assert.Equal($"{enabledKey}: invalid or missing configuration.", error.Message);
    }

    [Theory]
    [InlineData("Operators:email:EmailMockAgnostic:SimulateErrors")]
    [InlineData("Operators:EmailMockAgnostic:SimulateErrors")]
    [InlineData("Operators:email:EmailMockAgnosticHttp:Url")]
    [InlineData("Operators:EmailMockAgnosticHttp:Url")]
    [InlineData("Operators:email:EmailMockAgnosticHttp:TimeoutSeconds")]
    [InlineData("Operators:EmailMockAgnosticHttp:TimeoutSeconds")]
    public async Task InvalidSliceParameterRejectsBothHostsNamingFullKey(string invalidKey)
    {
        var mode = invalidKey.Contains("EmailMockAgnosticHttp", StringComparison.Ordinal) ? "http" : "inprocess";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TEST_SENDER_MODE"] = mode,
            ["TEST_OPERATOR_URL"] = "http://localhost:8000",
            [invalidKey] = invalidKey.EndsWith("TimeoutSeconds", StringComparison.Ordinal) ? "31"
                : invalidKey.EndsWith("Url", StringComparison.Ordinal) ? "http://localhost/path" : "not-a-bool"
        }).Build();
        var error = await AssertRejectedBothHosts(BuiltIns(), configuration);
        Assert.Equal($"{invalidKey}: invalid or missing configuration.", error.Message);
    }

    [Theory]
    [InlineData("htpp")]
    [InlineData("bogus")]
    [InlineData("")]
    [InlineData(" ")]
    public async Task LegacyModeTypoRejectsBothHostsEvenWhenEmailDisabled(string mode)
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", mode),
            ("Operators:email:EmailMockAgnostic:Enabled", "false"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", "false"));
        var error = await AssertRejectedBothHosts(BuiltIns(), configuration);
        Assert.Equal("TEST_SENDER_MODE: invalid or missing configuration.", error.Message);
    }

    [Theory]
    [InlineData("Operators:email:EmailMockAgnostic:Enabled", "email/EmailMockAgnostic")]
    [InlineData("Operators:EmailMockAgnostic:Enabled", "email/EmailMockAgnostic")]
    [InlineData("Operators:email:EmailMockAgnosticHttp:Enabled", "email/EmailMockAgnosticHttp")]
    [InlineData("Operators:EmailMockAgnosticHttp:Enabled", "email/EmailMockAgnosticHttp")]
    public async Task ProdRejectsCanonicalOrAliasEnabledEmailOnBothHosts(string enabledKey, string moduleKey)
    {
        var configuration = Config((enabledKey, "true"));
        var error = await AssertRejectedBothHosts(BuiltIns(), configuration, PackCallEnvironment.Prod);
        Assert.Contains(moduleKey, error.Message);
        Assert.Contains("prod", error.Message);
    }

    [Theory]
    [InlineData("inprocess")]
    [InlineData("http")]
    [InlineData("unknown-secret-marker")]
    public async Task ProdRejectsAnyLegacyModeOnBothHostsEvenWhenEmailsDisabled(string mode)
    {
        var configuration = Config(
            ("TEST_SENDER_MODE", mode),
            ("Operators:email:EmailMockAgnostic:Enabled", "false"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", "false"));
        var error = await AssertRejectedBothHosts(BuiltIns(), configuration, PackCallEnvironment.Prod);
        Assert.Equal(
            "TEST_SENDER_MODE: invalid or missing configuration. Test operators email/EmailMockAgnostic " +
            "and email/EmailMockAgnosticHttp are not supported in prod.", error.Message);
        if (mode.Contains("marker", StringComparison.Ordinal))
            Assert.DoesNotContain(mode, error.Message);
    }

    [Theory]
    [InlineData("123:token-marker", "http://127.0.0.1:8081", "TelegramFakeTokenForbidden")]
    [InlineData(" ", "http://127.0.0.1:8081", "TelegramFakeTokenForbidden")]
    [InlineData(null, "https://api.telegram.org/path-marker", "TelegramInvalidBaseUrl")]
    [InlineData(null, "https://API.TELEGRAM.ORG.:443/path-marker", "TelegramInvalidBaseUrl")]
    [InlineData(null, "localhost/path-marker", "TelegramInvalidBaseUrl")]
    [InlineData(null, "ftp://localhost/path-marker", "TelegramInvalidBaseUrl")]
    [InlineData(null, "http://user-marker:password-marker@localhost", "TelegramInvalidBaseUrl")]
    [InlineData(null, "http://localhost?query-marker", "TelegramInvalidBaseUrl")]
    [InlineData(null, "http://localhost#fragment-marker", "TelegramInvalidBaseUrl")]
    [InlineData(null, null, "TelegramInvalidBaseUrl")]
    public async Task TelegramTestGuardRejectsBothHostsWithSafeCodeWithoutValues(
        string? token, string? url, string expectedCode)
    {
        var configuration = Config(
            ("Operators:telegram:telegram-bot:Enabled", "true"),
            ("TELEGRAM_BOT_TOKEN", token),
            ("TELEGRAM_API_BASE_URL", url));
        var getMeCalls = 0;
        var module = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref getMeCalls);
            return Task.FromResult(1L);
        });

        var error = await AssertRejectedBothHosts([module], configuration);
        Assert.Equal(expectedCode, error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("marker", error.Message);
        Assert.Equal(0, Volatile.Read(ref getMeCalls));
    }

    [Fact]
    public async Task CanonicalTelegramEnabledInProdDescribesWithoutTokenAndCallsGetMeOnlyDuringWorkerPreparation()
    {
        var configuration = Config(
            ("Operators:telegram:telegram-bot:Enabled", "true"),
            ("TELEGRAM_TEST_CHAT_ID", "12345"),
            ("TELEGRAM_BOT_TOKEN", "123:token-marker"));
        var apiGetMeCalls = 0;
        var apiModule = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref apiGetMeCalls);
            throw new InvalidOperationException("getMe must not be called by API");
        });
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(configuration, PackCallEnvironment.Prod, [apiModule]);
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Equal(new[] { TelegramKey }, api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.Equal(new[] { new OperatorRoute("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) } },
                api.GetRequiredService<IOperatorCatalog>().Routes);
            Assert.Empty(api.GetServices<IMessageSender>());
            Assert.Null(api.GetKeyedService<IMessageSender>(TelegramKey));
            Assert.Null(api.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
            Assert.False(api.GetRequiredService<IChannelOperatorAvailability>().IsReady(TelegramKey));
        }
        Assert.Equal(0, Volatile.Read(ref apiGetMeCalls));

        var workerGetMeCalls = 0;
        var workerModule = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref workerGetMeCalls);
            return Task.FromResult(777L);
        });
        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Prod, [workerModule]);
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Equal(0, Volatile.Read(ref workerGetMeCalls));
        var availability = worker.GetRequiredService<IChannelOperatorAvailability>();
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.IsReady(TelegramKey));
        Assert.Throws<InvalidOperationException>(() =>
            worker.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        var initializer = Assert.Single(worker.GetKeyedServices<IWorkerOperatorInitializer>(TelegramKey));
        await initializer.PrepareAsync(default);
        await initializer.PrepareAsync(default);
        Assert.IsType<TelegramSender>(worker.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        Assert.IsType<TelegramSender>(worker.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.Equal(new[] { TelegramKey }, worker.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.True(availability.IsReady(TelegramKey));
        Assert.Equal(1, Volatile.Read(ref workerGetMeCalls));
    }

    [Theory]
    [InlineData(PackCallEnvironment.Test, "Operators:telegram:telegram-bot:Enabled", null)]
    [InlineData(PackCallEnvironment.Test, "Operators:telegram:telegram-bot:Enabled", "123:token-marker")]
    [InlineData(PackCallEnvironment.Test, "Operators:telegram-bot:Enabled", null)]
    [InlineData(PackCallEnvironment.Test, "Operators:telegram-bot:Enabled", "123:token-marker")]
    [InlineData(PackCallEnvironment.Prod, "Operators:telegram:telegram-bot:Enabled", null)]
    [InlineData(PackCallEnvironment.Prod, "Operators:telegram:telegram-bot:Enabled", "123:token-marker")]
    [InlineData(PackCallEnvironment.Prod, "Operators:telegram-bot:Enabled", null)]
    [InlineData(PackCallEnvironment.Prod, "Operators:telegram-bot:Enabled", "123:token-marker")]
    public async Task DisabledTelegramDoesNotReadTokenCallGetMeOrRegisterSenders(
        PackCallEnvironment environment, string enabledKey, string? token)
    {
        var data = Config(
            (enabledKey, "false"),
            ("TELEGRAM_API_BASE_URL", "https://external-secret-marker.example.test"),
            ("TELEGRAM_TEST_CHAT_ID", "12345"),
            ("TELEGRAM_BOT_TOKEN", token));

        var apiTracking = new TrackingConfiguration(data);
        var apiGetMeCalls = 0;
        var apiModule = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref apiGetMeCalls);
            return Task.FromResult(1L);
        });
        var apiServices = new ServiceCollection();
        apiServices.AddOperatorCatalog(apiTracking, environment, [apiModule]);
        await using (var api = apiServices.BuildServiceProvider())
        {
            Assert.Empty(api.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.All(api.GetRequiredService<IOperatorCatalog>().Routes, route => Assert.False(route.Enabled));
            Assert.False(api.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
            Assert.Null(api.GetKeyedService<IMessageSender>(TelegramKey));
            Assert.Null(api.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
        }
        Assert.Equal(0, Volatile.Read(ref apiGetMeCalls));
        AssertTokenNotRead(apiTracking);

        var workerTracking = new TrackingConfiguration(data);
        var workerGetMeCalls = 0;
        var workerModule = new TelegramBotModule((_, _) =>
        {
            Interlocked.Increment(ref workerGetMeCalls);
            return Task.FromResult(1L);
        });
        var workerServices = WorkerServices();
        await workerServices.AddWorkerOperatorsAsync(workerTracking, environment, [workerModule]);
        Assert.DoesNotContain(workerServices, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        await using var worker = workerServices.BuildServiceProvider();
        Assert.Empty(worker.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.False(worker.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
        Assert.Null(worker.GetKeyedService<IMessageSender>(TelegramKey));
        Assert.Null(worker.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.Equal(0, Volatile.Read(ref workerGetMeCalls));
        AssertTokenNotRead(workerTracking);
    }

    private static void AssertTokenNotRead(TrackingConfiguration configuration)
    {
        Assert.DoesNotContain(configuration.Accessed,
            key => key.Contains("TELEGRAM_BOT_TOKEN", StringComparison.OrdinalIgnoreCase));
        Assert.All(configuration.Accessed, key => Assert.Contains(key, new[]
        {
            "Operators:telegram:telegram-bot:Enabled",
            "Operators:telegram-bot:Enabled"
        }));
    }

    private static string LegacyAlias(OperatorKey key) => key.Name switch
    {
        "EmailMockAgnostic" => "Operators:EmailMockAgnostic",
        "EmailMockAgnosticHttp" => "Operators:EmailMockAgnosticHttp",
        "telegram-bot" => "Operators:telegram-bot",
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private sealed class CountingModule(OperatorKey key) : IOperatorModule
    {
        public int DescribeCalls;
        public int RegisterCalls;
        public OperatorKey Key { get; } = key;
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } =
            [PackCallEnvironment.Test, PackCallEnvironment.Prod];

        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
        {
            Interlocked.Increment(ref DescribeCalls);
            return new OperatorRouteDescription(true, null);
        }

        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            Interlocked.Increment(ref RegisterCalls);
            return Task.CompletedTask;
        }
    }

    private sealed class SliceModule(OperatorKey key) : IOperatorModule
    {
        public int DescribeCalls;
        public int RegisterCalls;
        public string? Marker { get; private set; }
        public OperatorKey Key { get; } = key;
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
        {
            Interlocked.Increment(ref DescribeCalls);
            var enabled = OperatorConfiguration.EnabledFlag(configuration, Key);
            Marker = OperatorConfiguration.GetValue(configuration, Key, "Marker").Value;
            return enabled ? new OperatorRouteDescription(true, null) : OperatorRouteDescription.Disabled;
        }

        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            Interlocked.Increment(ref RegisterCalls);
            services.AddKeyedSingleton<IMessageSender>(Key, new MarkerSender(Marker ?? ""));
            return Task.CompletedTask;
        }
    }

    private sealed class MarkerSender(string marker) : IMessageSender
    {
        public string Marker { get; } = marker;
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
            Task.FromResult(SendResult.Success());
    }

    private sealed class RecordingQuotaStore : ISendQuotaStore
    {
        public Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct) => Task.CompletedTask;
        public Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class TrackingConfiguration(IConfiguration inner) : IConfiguration
    {
        public List<string> Accessed { get; } = [];

        public string? this[string key]
        {
            get
            {
                Accessed.Add(key);
                return inner[key];
            }
            set => inner[key] = value;
        }

        public IEnumerable<IConfigurationSection> GetChildren() => inner.GetChildren();
        public IConfigurationSection GetSection(string key) => inner.GetSection(key);
        public IChangeToken GetReloadToken() => inner.GetReloadToken();
    }
}
