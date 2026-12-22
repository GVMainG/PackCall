using PackCall.Core.Channels;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Unit")]
[Trait("Module", "Channels")]
public sealed class ChannelRegistryTests
{
    [Fact]
    public void DiscoversCoreStrategiesAndResolvesExactNames()
    {
        Assert.Equal(new[] { "email", "probe-demo", "telegram" }, ChannelRegistry.Names);
        Assert.Equal("email", ChannelRegistry.Resolve("email").Name);
        Assert.Equal("telegram", ChannelRegistry.Resolve("telegram").Name);
        Assert.Throws<ContactValidationException>(() => ChannelRegistry.Resolve("Email"));
        Assert.Throws<ContactValidationException>(() => ChannelRegistry.Resolve("sms"));
    }

    [Fact]
    public void RegisterAddsProbeAndDisposeRemovesIt()
    {
        var probe = new ProbeChannel();
        using (ChannelRegistry.Register(probe))
        {
            Assert.Contains("probe", ChannelRegistry.Names);
            Assert.Same(probe, ChannelRegistry.Resolve("probe"));
            Assert.Throws<InvalidOperationException>(() => ChannelRegistry.Register(new ProbeChannel()));
        }
        Assert.DoesNotContain("probe", ChannelRegistry.Names);
        Assert.Throws<ContactValidationException>(() => ChannelRegistry.Resolve("probe"));
    }

    [Fact]
    public void RegisterRejectsExistingNameWithoutChangingRegistry()
    {
        Assert.Throws<InvalidOperationException>(() => ChannelRegistry.Register(new EmailChannel()));
        Assert.Equal(new[] { "email", "probe-demo", "telegram" }, ChannelRegistry.Names);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("probe\0channel")]
    [InlineData("123456789012345678901234567890123")]
    public void RegisterRejectsInvalidNameWithoutChangingRegistry(string name)
    {
        var original = ChannelRegistry.Names;
        Assert.Throws<InvalidOperationException>(() => ChannelRegistry.Register(new ProbeChannel(name)));
        Assert.Equal(original, ChannelRegistry.Names);
    }

    [Fact]
    public void RegisterCountsUnicodeScalars()
    {
        var name = new string('x', 31) + "🚀";
        var probe = new ProbeChannel(name);
        using var registration = ChannelRegistry.Register(probe);

        Assert.Same(probe, ChannelRegistry.Resolve(name));
        Assert.Throws<InvalidOperationException>(() => ChannelRegistry.Register(new ProbeChannel(name + "x")));
    }

    [Fact]
    public void RegisterRejectsMalformedUtf16WithoutChangingRegistry()
    {
        var original = ChannelRegistry.Names;
        var name = new string('\uD800', 1);
        Assert.Throws<InvalidOperationException>(() => ChannelRegistry.Register(new ProbeChannel(name)));
        Assert.Equal(original, ChannelRegistry.Names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleRegistrationDoesNotRemoveReRegisteredChannel(bool reuseInstance)
    {
        var probe = new ProbeChannel();
        var stale = ChannelRegistry.Register(probe);
        stale.Dispose();
        var second = reuseInstance ? probe : new ProbeChannel();
        using var current = ChannelRegistry.Register(second);
        stale.Dispose();
        Assert.Same(second, ChannelRegistry.Resolve("probe"));
    }

    [Theory]
    [InlineData(" User@Mail.RU ", "user@mail.ru")]
    [InlineData("USER@EXAMPLE.COM", "user@example.com")]
    public void EmailNormalizesAddress(string address, string expected) =>
        Assert.Equal(expected, new EmailChannel().NormalizeAddress(address));

    [Theory]
    [InlineData("+0012345", "12345")]
    [InlineData(" -00042 ", "-42")]
    public void TelegramNormalizesAddress(string address, string expected) =>
        Assert.Equal(expected, new TelegramChannel().NormalizeAddress(address));

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("000")]
    public void TelegramRejectsZeroChatId(string address) =>
        Assert.Throws<ContactValidationException>(() => new TelegramChannel().NormalizeAddress(address));

    [Fact]
    public void MessageRulesArePerChannel()
    {
        var boundary = new string('t', 4095) + "😀";
        var telegram = new TelegramChannel();
        Assert.Null(telegram.ValidateMessage(boundary));
        Assert.Contains("4096 символов", telegram.ValidateMessage(boundary + "t"));
        Assert.Null(new EmailChannel().ValidateMessage(boundary + "t"));
    }
}
