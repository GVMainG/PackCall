using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public class TelegramOperatorTests
{
    internal static TelegramOperatorSettings Parse(string environment, string? url = null, string? token = null,
        string? chatId = null, bool liveTest = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["PACKCALL_ENVIRONMENT"] = environment,
                ["TELEGRAM_API_BASE_URL"] = url,
                ["TELEGRAM_BOT_TOKEN"] = token,
                ["TELEGRAM_TEST_CHAT_ID"] = chatId
            }).Build();
        return TelegramOperatorSettings.Parse(configuration, PackCallConfiguration.ParseEnvironment(configuration), liveTest);
    }

    [Fact]
    public void LiveTestPublishesFakeAndRealRoutes()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TELEGRAM_API_BASE_URL"] = "http://packcall.test-telegram:8000",
            ["Operators:telegram:telegram-bot:Enabled"] = "true",
            ["Operators:telegram:telegram-bot-live:Enabled"] = "true"
        }).Build();
        var services = new ServiceCollection().AddOperatorCatalog(configuration, PackCallEnvironment.Test,
            [new TelegramBotModule(), new TelegramLiveBotModule()]);
        using var provider = services.BuildServiceProvider();

        Assert.Equal([TelegramBotModule.RouteKey, TelegramLiveBotModule.LiveRouteKey],
            provider.GetRequiredService<ConfiguredOperators>().Keys);
    }

    [Fact]
    public void LiveTestRequiresOwnWorkerToken()
    {
        var forbidden = Assert.Throws<PackCallConfigurationException>(() =>
            Parse("test", token: "123:prod-marker", liveTest: true));
        Assert.Equal("TelegramFakeTokenForbidden", forbidden.Message);

        var wrongConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TELEGRAM_BOT_TOKEN"] = "123:prod-marker"
        }).Build();
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            TelegramOperatorSettings.GetLiveEndpoint(wrongConfiguration, "TELEGRAM_TEST_BOT_TOKEN"));
        Assert.Equal("TelegramInvalidBotToken", error.Message);
        Assert.DoesNotContain("prod-marker", error.Message);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TELEGRAM_TEST_BOT_TOKEN"] = "123:test-marker"
        }).Build();
        var endpoint = TelegramOperatorSettings.GetLiveEndpoint(configuration, "TELEGRAM_TEST_BOT_TOKEN");
        Assert.Equal("https://api.telegram.org/bot123:test-marker/sendMessage", endpoint.AbsoluteUri);
    }

    [Fact]
    public void ProdRejectsTestToken()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TELEGRAM_TEST_BOT_TOKEN"] = "123:test-marker"
        }).Build();
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            TelegramOperatorSettings.Parse(configuration, PackCallEnvironment.Prod));
        Assert.Equal("TelegramTestTokenForbidden", error.Message);
        Assert.DoesNotContain("test-marker", error.Message);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("prod")]
    public void RemovedChatRestrictionStopsStartupWithSafeCode(string environment)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            Parse(environment, chatId: "12345", liveTest: environment == "test"));
        Assert.Equal("TelegramTestChatIdRemoved", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task DisabledTelegramModuleKeepsStartupWithoutTelegram()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = "inprocess",
            ["Operators:telegram-bot:Enabled"] = "false"
        }).Build();
        var services = new ServiceCollection();
        await services.AddWorkerOperatorsAsync(configuration, PackCallEnvironment.Test);
        await using var provider = services.BuildServiceProvider();
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.False(availability.HasOperator(ContactChannel.Telegram));
        Assert.True(availability.HasOperator(ContactChannel.Email));
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://api.telegram.org/")]
    public void LiveApiAdvertisesTelegramWithoutCredentials(string? baseUrl)
    {
        var settings = Parse("prod", baseUrl);
        using var provider = new ServiceCollection()
            .AddChannelOperators(new(TestSenderMode.Inprocess, false))
            .AddTelegramOperator(settings)
            .BuildServiceProvider();

        var route = Assert.Single(provider.GetRequiredService<IOperatorCatalog>().Routes,
            route => route.Channel == ContactChannel.Telegram);
        Assert.True(route.Enabled);
        Assert.True(route.RequiresIsolation);
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.False(availability.HasOperator(ContactChannel.Telegram));
        Assert.False(availability.IsReady(new OperatorKey(ContactChannel.Telegram, "telegram-bot")));
        Assert.True(availability.HasOperator(ContactChannel.Email));
        Assert.True(availability.IsReady(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic")));
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.Null(provider.GetKeyedService<IMessageSender>(new OperatorKey(ContactChannel.Telegram, "telegram-bot")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123:token-marker/unsafe-path")]
    public async Task LiveWorkerRejectsMissingOrUnsafeTokenBeforeHttp(string? token)
    {
        var settings = Parse("prod");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TELEGRAM_BOT_TOKEN"] = token }).Build();

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(
            () => settings.ValidateLiveEndpointAsync(configuration));
        Assert.Equal("TelegramInvalidBotToken", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8081", "http://127.0.0.1:8081/botpackcall-fake/sendMessage")]
    [InlineData("https://localhost/stand/", "https://localhost/stand/botpackcall-fake/sendMessage")]
    public void FakeRegistersTelegramWithFixedEndpoint(string url, string endpoint)
    {
        var settings = Parse("test", url, "");
        Assert.Equal(new Uri(endpoint), settings.Endpoint);
        using var provider = new ServiceCollection()
            .AddStorage("Host=localhost;Database=telegram_registration_test")
            .AddChannelOperators(new(TestSenderMode.Inprocess, false))
            .AddTelegramOperator(settings)
            .BuildServiceProvider();
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.True(availability.HasOperator(ContactChannel.Telegram));
        Assert.True(availability.IsReady(new OperatorKey(ContactChannel.Telegram, "telegram-bot")));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(new OperatorKey(ContactChannel.Telegram, "telegram-bot")));
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
    }

    [Theory]
    [InlineData("prod", "http://api.telegram.org", "token-marker", "TelegramInvalidBaseUrl")]
    [InlineData("prod", "https://api.telegram.org/other", "token-marker", "TelegramInvalidBaseUrl")]
    [InlineData("prod", "https://localhost", "token-marker", "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://localhost/path-marker", "token-marker", "TelegramFakeTokenForbidden")]
    [InlineData("test", "http://localhost/path-marker", " ", "TelegramFakeTokenForbidden")]
    [InlineData("test", null, null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "localhost/path-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "ftp://localhost/path-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "https://api.telegram.org", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "https://API.TELEGRAM.ORG.:443/path-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://user-marker:password-marker@localhost", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://@localhost", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://localhost?query-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://localhost#fragment-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://localhost?", null, "TelegramInvalidBaseUrl")]
    [InlineData("test", "http://localhost#", null, "TelegramInvalidBaseUrl")]
    public void InvalidConfigurationReportsOnlySafeCode(string environment, string? url, string? token, string code)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() => Parse(environment, url, token));
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("fake")]
    [InlineData("live")]
    [InlineData("bogus")]
    [InlineData("")]
    public void RemovedSendModeSwitchStopsStartupWithTransitionHint(string mode)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TELEGRAM_SEND_MODE"] = mode,
            ["TELEGRAM_API_BASE_URL"] = "http://127.0.0.1:8081"
        }).Build();
        var error = Assert.Throws<PackCallConfigurationException>(() => PackCallConfiguration.ParseEnvironment(configuration));
        Assert.Contains("TELEGRAM_SEND_MODE", error.Message);
        Assert.Contains("PACKCALL_ENVIRONMENT=test|prod", error.Message);
        Assert.Contains("Operators:telegram-bot:Enabled", error.Message);
        Assert.Null(error.InnerException);
    }
}
