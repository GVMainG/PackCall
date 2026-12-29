using Microsoft.Extensions.Configuration;
using PackCall.Core.Hosting;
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
    [InlineData("test", PackCallEnvironment.Test)]
    [InlineData("prod", PackCallEnvironment.Prod)]
    [InlineData(" TEST ", PackCallEnvironment.Test)]
    [InlineData("Prod", PackCallEnvironment.Prod)]
    public void ValidEnvironmentIsNormalized(string value, PackCallEnvironment expected)
    {
        var environment = PackCallConfiguration.ParseEnvironment(Config(("PACKCALL_ENVIRONMENT", value)));
        Assert.Equal(expected, environment);
        Assert.Equal(value.Trim().ToLowerInvariant(), PackCallConfiguration.Name(environment));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("stage")]
    [InlineData("unknown")]
    public void MissingOrUnknownEnvironmentNamesKeyAndAllowedValues(string? value)
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            PackCallConfiguration.ParseEnvironment(Config(("PACKCALL_ENVIRONMENT", value))));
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
            PackCallConfiguration.ParseEnvironment(Config(("PACKCALL_ENVIRONMENT", "test"), ("TELEGRAM_SEND_MODE", mode))));
        Assert.Equal(
            "TELEGRAM_SEND_MODE: invalid or missing configuration. This switch is removed; " +
            "set PACKCALL_ENVIRONMENT=test|prod and Operators:telegram-bot:Enabled=true|false.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void SendModeSwitchIsRejectedEvenWhenEnvironmentIsMissing()
    {
        var error = Assert.Throws<PackCallConfigurationException>(() =>
            PackCallConfiguration.ParseEnvironment(Config(("TELEGRAM_SEND_MODE", "live"))));
        Assert.Contains("TELEGRAM_SEND_MODE", error.Message);
    }

    [Theory]
    [InlineData("test", PackCallEnvironment.Test)]
    [InlineData(" TEST ", PackCallEnvironment.Test)]
    [InlineData("prod", PackCallEnvironment.Prod)]
    [InlineData(" PROD ", PackCallEnvironment.Prod)]
    public void TryParseNormalizesKnownValues(string value, PackCallEnvironment expected)
    {
        Assert.True(PackCallConfiguration.TryParse(value, out var environment));
        Assert.Equal(expected, environment);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("stage")]
    [InlineData("test1")]
    public void TryParseRejectsUnknownValues(string? value)
    {
        Assert.False(PackCallConfiguration.TryParse(value, out var environment));
        Assert.Equal(default, environment);
    }

    [Fact]
    public void NameUsesCanonicalNames() =>
        Assert.Equal(new[] { "test", "prod" }, Enum.GetValues<PackCallEnvironment>().Select(PackCallConfiguration.Name));
}
