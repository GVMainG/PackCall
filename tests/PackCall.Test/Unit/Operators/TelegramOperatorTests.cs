using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Infrastructure.Sending;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public class TelegramOperatorTests
{
    internal static TelegramOperatorSettings Parse(string? mode, string? url = null, string? token = null,
        string? chatId = null) =>
        TelegramOperatorSettings.Parse(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["TELEGRAM_SEND_MODE"] = mode,
                ["TELEGRAM_API_BASE_URL"] = url,
                ["TELEGRAM_BOT_TOKEN"] = token,
                ["TELEGRAM_TEST_CHAT_ID"] = chatId
            }).Build());

    [Theory]
    [InlineData(null)]
    [InlineData("disabled")]
    public void DisabledDoesNotRegisterTelegram(string? mode)
    {
        using var provider = new ServiceCollection()
            .AddChannelOperators(new(TestSenderMode.Inprocess, false))
            .AddTelegramOperator(Parse(mode, "invalid-url", "unused-token"))
            .BuildServiceProvider();
        var availability = provider.GetRequiredService<IChannelOperatorAvailability>();
        Assert.False(availability.HasOperator(ContactChannel.Telegram));
        Assert.True(availability.HasOperator(ContactChannel.Email));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://api.telegram.org/")]
    public void LiveApiAdvertisesTelegramWithoutCredentials(string? baseUrl)
    {
        var settings = Parse("live", baseUrl, chatId: "12345");
        using var provider = new ServiceCollection()
            .AddChannelOperators(new(TestSenderMode.Inprocess, false))
            .AddTelegramOperator(settings)
            .BuildServiceProvider();

        Assert.Equal(12345L, settings.LiveChatId);
        Assert.True(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
        Assert.True(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Email));
        Assert.Null(provider.GetKeyedService<IMessageSender>(ContactChannel.Telegram));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123:token-marker/unsafe-path")]
    public async Task LiveWorkerRejectsMissingOrUnsafeTokenBeforeHttp(string? token)
    {
        var settings = Parse("live", chatId: "12345");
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
        var settings = Parse("fake", url, "");
        Assert.Equal(new Uri(endpoint), settings.Endpoint);
        using var provider = new ServiceCollection()
            .AddStorage("Host=localhost;Database=telegram_registration_test")
            .AddChannelOperators(new(TestSenderMode.Inprocess, false))
            .AddTelegramOperator(settings)
            .BuildServiceProvider();
        Assert.True(provider.GetRequiredService<IChannelOperatorAvailability>().HasOperator(ContactChannel.Telegram));
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.IsType<MockEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
    }

    [Theory]
    [InlineData("mode-marker", "http://localhost/path-marker", "token-marker", "TelegramInvalidMode")]
    [InlineData("", "http://localhost/path-marker", null, "TelegramInvalidMode")]
    [InlineData("live", null, "token-marker", "TelegramInvalidTestChatId")]
    [InlineData("live", "http://api.telegram.org", "token-marker", "TelegramInvalidBaseUrl")]
    [InlineData("live", "https://api.telegram.org/other", "token-marker", "TelegramInvalidBaseUrl")]
    [InlineData("live", "https://localhost", "token-marker", "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://localhost/path-marker", "token-marker", "TelegramFakeTokenForbidden")]
    [InlineData("fake", "http://localhost/path-marker", " ", "TelegramFakeTokenForbidden")]
    [InlineData("fake", null, null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "localhost/path-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "ftp://localhost/path-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "https://api.telegram.org", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "https://API.TELEGRAM.ORG.:443/path-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://user-marker:password-marker@localhost", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://@localhost", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://localhost?query-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://localhost#fragment-marker", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://localhost?", null, "TelegramInvalidBaseUrl")]
    [InlineData("fake", "http://localhost#", null, "TelegramInvalidBaseUrl")]
    public void InvalidConfigurationReportsOnlySafeCode(string mode, string? url, string? token, string code)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() => Parse(mode, url, token));
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
    }
}
