using Microsoft.Extensions.Configuration;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public class EnvironmentGuardTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>();
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    [Theory]
    [InlineData("test")]
    [InlineData("prod")]
    [InlineData(" TEST ")]
    [InlineData("Prod")]
    public void ValidEnvironmentIsNormalized(string value) =>
        Assert.Equal(value.Trim().ToLowerInvariant(), PackCallEnvironment.Parse(Config(("PACKCALL_ENVIRONMENT", value))));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("stage")]
    [InlineData("unknown")]
    public void MissingOrUnknownEnvironmentNamesKeyAndAllowedValues(string? value)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            PackCallEnvironment.Parse(Config(("PACKCALL_ENVIRONMENT", value))));
        Assert.Equal("PACKCALL_ENVIRONMENT: invalid or missing configuration. Allowed values: test, prod.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("fake")]
    [InlineData("live")]
    [InlineData("bogus")]
    [InlineData("")]
    public void AnyPresentSendModeSwitchStopsStartupWithTransitionHint(string mode)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            PackCallEnvironment.Parse(Config(("PACKCALL_ENVIRONMENT", "test"), ("TELEGRAM_SEND_MODE", mode))));
        Assert.Contains("TELEGRAM_SEND_MODE", error.Message);
        Assert.Contains("PACKCALL_ENVIRONMENT=test|prod", error.Message);
        Assert.Contains("Operators:telegram-bot:Enabled", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void SendModeSwitchIsRejectedEvenWhenEnvironmentIsMissing()
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            PackCallEnvironment.Parse(Config(("TELEGRAM_SEND_MODE", "live"))));
        Assert.Contains("TELEGRAM_SEND_MODE", error.Message);
    }
}
