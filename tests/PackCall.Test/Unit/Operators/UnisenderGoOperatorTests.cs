using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators;
using PackCall.Operators.Email.UnisenderGo;

namespace PackCall.Core.Test;

// E11-REQ-03, INV-2: canonical-настройки email/UnisenderGo, изоляция окружений и граница секрета только Worker.
[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public class UnisenderGoOperatorTests
{
    private static readonly OperatorKey Key = new(ContactChannel.Email, "UnisenderGo");
    private const string EnabledKey = "Operators:email:UnisenderGo:Enabled";
    private const string UrlKey = "Operators:email:UnisenderGo:Url";
    private const string SubjectKey = "Operators:email:UnisenderGo:Subject";
    private const string FromEmailKey = "Operators:email:UnisenderGo:FromEmail";
    private const string EmulatorUrl = "http://packcall.test-unisender-go:8000";
    private const string SendEndpoint = EmulatorUrl + "/ru/transactional/api/v1/email/send.json";

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static UnisenderGoSettings Parse(string environment, params (string Key, string? Value)[] values) =>
        UnisenderGoSettings.Parse(Config(values),
            environment == "prod" ? PackCallEnvironment.Prod : PackCallEnvironment.Test);

    private static (string Key, string? Value)[] TestConfig(params (string Key, string? Value)[] extra) =>
        [(EnabledKey, "true"), (UrlKey, EmulatorUrl), .. extra];

    private static (string Key, string? Value)[] ProdConfig(params (string Key, string? Value)[] extra) =>
        [(EnabledKey, "true"), (SubjectKey, "Тема"), (FromEmailKey, "from@example.test"), .. extra];

    [Fact]
    public void TestUrlBuildsFixedSendEndpointWithDefaults()
    {
        var settings = Parse("test", (UrlKey, EmulatorUrl));
        Assert.Equal(new Uri(SendEndpoint), settings.Endpoint);
        Assert.Equal("PackCall test", settings.Subject);
        Assert.Equal("noreply@packcall.test", settings.FromEmail);
    }

    [Fact]
    public void TestKeepsConfiguredSubjectAndFromEmail()
    {
        var settings = Parse("test", (UrlKey, EmulatorUrl), (SubjectKey, " Своя тема "), (FromEmailKey, "sender@example.test"));
        Assert.Equal("Своя тема", settings.Subject);
        Assert.Equal("sender@example.test", settings.FromEmail);
    }

    [Fact]
    public void TimeoutDefaultsToFiveSecondsInBothEnvironments()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), Parse("test", (UrlKey, EmulatorUrl)).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(5), Parse("prod", (SubjectKey, "Тема"), (FromEmailKey, "from@example.test")).Timeout);
    }

    [Theory]
    [InlineData("30", 30000)]
    [InlineData("0.5", 500)]
    [InlineData("2.5", 2500)]
    public void TimeoutSecondsIsConfigurable(string raw, int expectedMs)
    {
        var settings = Parse("prod", (SubjectKey, "Тема"), (FromEmailKey, "from@example.test"),
            ("Operators:email:UnisenderGo:TimeoutSeconds", raw));
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), settings.Timeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("31")]
    [InlineData("abc")]
    public void InvalidTimeoutSecondsNamesFullKey(string raw)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            Parse("test", (UrlKey, EmulatorUrl), ("Operators:email:UnisenderGo:TimeoutSeconds", raw)));
        Assert.Equal("Operators:email:UnisenderGo:TimeoutSeconds: invalid or missing configuration.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("key-marker")]
    [InlineData(" ")]
    public void TestRejectsAnyApiKeyWithSafeCode(string apiKey)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            Parse("test", (UrlKey, EmulatorUrl), ("UNISENDER_GO_API_KEY", apiKey)));
        Assert.Equal("UnisenderGoFakeKeyForbidden", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("key-marker", error.Message);
    }

    [Fact]
    public void TestAllowsEmptyApiKey()
    {
        var settings = Parse("test", (UrlKey, EmulatorUrl), ("UNISENDER_GO_API_KEY", ""));
        Assert.Equal(new Uri(SendEndpoint), settings.Endpoint);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost/path-marker")]
    [InlineData("ftp://localhost")]
    [InlineData("http://localhost?query-marker")]
    [InlineData("http://localhost#fragment-marker")]
    [InlineData("http://user-marker:password-marker@localhost")]
    [InlineData("http://localhost/path-marker")]
    [InlineData("https://goapi.unisender.ru")]
    [InlineData("https://GOAPI.UNISENDER.RU.:443/")]
    public void TestRejectsInvalidOrOfficialUrlNamingFullKey(string? url)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() => Parse("test", (UrlKey, url)));
        Assert.Equal($"{UrlKey}: invalid or missing configuration.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://goapi.unisender.ru/ru/transactional/api/v1/email/send.json")]
    [InlineData("https://goapi.unisender.ru/ru/transactional/api/v1/email/send.json/")]
    [InlineData("HTTPS://GOAPI.UNISENDER.RU/ru/transactional/api/v1/email/send.json")]
    public void ProdUsesOnlyOfficialEndpoint(string? url)
    {
        var settings = Parse("prod", (UrlKey, url), (SubjectKey, "Тема"), (FromEmailKey, "from@example.test"));
        Assert.Equal(new Uri("https://goapi.unisender.ru/ru/transactional/api/v1/email/send.json"), settings.Endpoint);
        Assert.Equal("Тема", settings.Subject);
        Assert.Equal("from@example.test", settings.FromEmail);
    }

    [Theory]
    [InlineData("https://goapi.unisender.ru/other")]
    [InlineData("https://go1.unisender.ru/ru/transactional/api/v1/email/send.json")]
    [InlineData("http://localhost")]
    [InlineData("https://goapi.unisender.ru.example.test/ru/transactional/api/v1/email/send.json")]
    public void ProdRejectsForeignUrlWithSafeCode(string url)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            Parse("prod", (UrlKey, url), (SubjectKey, "Тема"), (FromEmailKey, "from@example.test")));
        Assert.Equal("UnisenderGoInvalidUrl", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(SubjectKey)]
    [InlineData(FromEmailKey)]
    public void ProdRequiresSubjectAndFromEmailNamingFullKey(string missingKey)
    {
        var values = ProdConfig().Where(pair => pair.Key != missingKey).ToArray();
        var error = Assert.Throws<PackCallConfigurationException>(() => Parse("prod", values));
        Assert.Equal($"{missingKey}: invalid or missing configuration.", error.Message);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("a b@example.test")]
    public void InvalidFromEmailIsRejectedInBothEnvironments(string fromEmail)
    {
        var testError = Assert.Throws<PackCallConfigurationException>(() =>
            Parse("test", (UrlKey, EmulatorUrl), (FromEmailKey, fromEmail)));
        Assert.Equal($"{FromEmailKey}: invalid or missing configuration.", testError.Message);
        var prodError = Assert.Throws<PackCallConfigurationException>(() =>
            Parse("prod", (SubjectKey, "Тема"), (FromEmailKey, fromEmail)));
        Assert.Equal(testError.Message, prodError.Message);
    }

    [Fact]
    public void ProdRouteDescriptionNeverReadsApiKey()
    {
        var tracking = new TrackingConfiguration(Config(ProdConfig(("UNISENDER_GO_API_KEY", "key-marker"))));
        var route = new UnisenderGoModule().DescribeRoute(tracking, PackCallEnvironment.Prod);
        Assert.True(route.Enabled);
        Assert.DoesNotContain(tracking.Accessed, key => key.Contains("UNISENDER_GO_API_KEY", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(PackCallEnvironment.Test)]
    [InlineData(PackCallEnvironment.Prod)]
    public async Task DisabledModuleDoesNotReadKeyOrRegisterSenders(PackCallEnvironment environment)
    {
        var data = Config(
            (EnabledKey, "false"),
            (UrlKey, "https://external-secret-marker.example.test"),
            ("UNISENDER_GO_API_KEY", "key-marker"));
        var tracking = new TrackingConfiguration(data);
        var services = new ServiceCollection();
        services.AddOperatorCatalog(tracking, environment, [new UnisenderGoModule()]);
        await using (var provider = services.BuildServiceProvider())
        {
            Assert.Empty(provider.GetRequiredService<ConfiguredOperators>().Keys);
            Assert.All(provider.GetRequiredService<IOperatorCatalog>().Routes, route => Assert.False(route.Enabled));
            Assert.Null(provider.GetKeyedService<IMessageSender>(Key));
        }
        Assert.DoesNotContain(tracking.Accessed, key => key.Contains("UNISENDER_GO_API_KEY", StringComparison.OrdinalIgnoreCase));

        var workerTracking = new TrackingConfiguration(data);
        var workerServices = new ServiceCollection();
        await workerServices.AddWorkerOperatorsAsync(workerTracking, environment, [new UnisenderGoModule()]);
        Assert.DoesNotContain(workerServices, descriptor => descriptor.ServiceType == typeof(IMessageSender));
        Assert.DoesNotContain(workerTracking.Accessed, key => key.Contains("UNISENDER_GO_API_KEY", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ApiCatalogPublishesPairWithoutSendersOrReadiness()
    {
        var services = new ServiceCollection();
        services.AddOperatorCatalog(Config(TestConfig()), PackCallEnvironment.Test, [new UnisenderGoModule()]);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { Key }, provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Equal(new[] { new OperatorRoute("email", "UnisenderGo", true) },
            provider.GetRequiredService<IOperatorCatalog>().Routes);
        Assert.Empty(provider.GetServices<IMessageSender>());
        Assert.Null(provider.GetKeyedService<IMessageSender>(Key));
        Assert.False(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
    }

    [Fact]
    public async Task WorkerRegistersOnlyKeyedPairAndImmediateReadiness()
    {
        var services = new ServiceCollection();
        await services.AddWorkerOperatorsAsync(Config(TestConfig()), PackCallEnvironment.Test, [new UnisenderGoModule()]);
        await using var provider = services.BuildServiceProvider();
        Assert.IsType<UnisenderGoSender>(provider.GetRequiredKeyedService<IMessageSender>(Key));
        Assert.True(provider.GetRequiredService<IChannelOperatorAvailability>().IsReady(Key));
        // Канальный ключ email и legacy-владелец остаются у моков: новая пара их не занимает.
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.Empty(provider.GetKeyedServices<IWorkerOperatorInitializer>(Key));
        Assert.Equal(new[] { Key }, provider.GetRequiredService<ConfiguredOperators>().Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ProdWorkerRequiresApiKeyWithSafeCode(string? apiKey)
    {
        var services = new ServiceCollection();
        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            services.AddWorkerOperatorsAsync(Config(ProdConfig(("UNISENDER_GO_API_KEY", apiKey))),
                PackCallEnvironment.Prod, [new UnisenderGoModule()]));
        Assert.Equal("UnisenderGoInvalidApiKey", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMessageSender));
    }

    [Fact]
    public async Task ProdWorkerRegistersSenderWithEnvKey()
    {
        var services = new ServiceCollection();
        await services.AddWorkerOperatorsAsync(Config(ProdConfig(("UNISENDER_GO_API_KEY", " key-marker "))),
            PackCallEnvironment.Prod, [new UnisenderGoModule()]);
        await using var provider = services.BuildServiceProvider();
        Assert.IsType<UnisenderGoSender>(provider.GetRequiredKeyedService<IMessageSender>(Key));
        Assert.True(provider.GetRequiredService<IChannelOperatorAvailability>().IsReady(Key));
    }

    [Fact]
    public async Task InvalidEnabledFlagRejectsBothHostsNamingFullKey()
    {
        var configuration = Config((EnabledKey, "yes"));
        var catalogServices = new ServiceCollection();
        var catalogError = Assert.Throws<PackCallConfigurationException>(() =>
            catalogServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [new UnisenderGoModule()]));
        Assert.Equal($"{EnabledKey}: invalid or missing configuration.", catalogError.Message);
        var workerServices = new ServiceCollection();
        var workerError = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, [new UnisenderGoModule()]));
        Assert.Equal(catalogError.Message, workerError.Message);
        Assert.DoesNotContain(workerServices, descriptor => descriptor.ServiceType == typeof(IMessageSender));
    }

    [Fact]
    public async Task TestKeyGuardRejectsBothHostsWithSameSafeMessage()
    {
        var configuration = Config(TestConfig(("UNISENDER_GO_API_KEY", "key-marker")));
        var catalogServices = new ServiceCollection();
        var catalogError = Assert.Throws<PackCallConfigurationException>(() =>
            catalogServices.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [new UnisenderGoModule()]));
        Assert.Equal("UnisenderGoFakeKeyForbidden", catalogError.Message);
        Assert.DoesNotContain(catalogServices, descriptor => descriptor.ServiceType == typeof(ConfiguredOperators));
        var workerServices = new ServiceCollection();
        var workerError = await Assert.ThrowsAsync<PackCallConfigurationException>(() =>
            workerServices.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test, [new UnisenderGoModule()]));
        Assert.Equal(catalogError.Message, workerError.Message);
        Assert.DoesNotContain(workerServices, descriptor => descriptor.ServiceType == typeof(IMessageSender));
    }

    [Fact]
    public async Task ShortAliasDoesNotEnablePair()
    {
        var configuration = Config(("Operators:UnisenderGo:Enabled", "true"), (UrlKey, EmulatorUrl));
        var services = new ServiceCollection();
        services.AddOperatorCatalog(configuration, PackCallEnvironment.Test, [new UnisenderGoModule()]);
        await using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.All(provider.GetRequiredService<IOperatorCatalog>().Routes, route => Assert.False(route.Enabled));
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
