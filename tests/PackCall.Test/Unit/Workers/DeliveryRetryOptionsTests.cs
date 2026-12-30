using PackCall.Infrastructure.Hosting;

namespace PackCall.Core.Test;

// #148 (3.3): политика повторов по умолчанию — три неопределённости с диапазонами 30–36 и 120–144 секунды.
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public class DeliveryRetryOptionsTests
{
    [Fact]
    public void DefaultsAllowThreeUnknownsWithSpecifiedRanges()
    {
        var options = new DeliveryRetryOptions();
        Assert.True(options.IsValid());
        Assert.Equal(3, options.MaxUnknownOutcomes);
        Assert.Equal(TimeSpan.FromSeconds(30), options.FirstDelay);
        Assert.Equal(TimeSpan.FromSeconds(120), options.SecondDelay);
        Assert.Equal(0.2, options.JitterFactor);
    }

    // #178 (3.1.7): обе границы диапазона заданы настройками и не зависят от случайной выборки.
    [Theory]
    [InlineData(1, 30, 36)]
    [InlineData(2, 120, 144)]
    public void DelayBoundsFollowBaseDelayAndJitterFactor(int unknownCount, int minSeconds, int maxSeconds)
    {
        var options = new DeliveryRetryOptions();
        Assert.Equal(TimeSpan.FromSeconds(minSeconds), options.BaseDelay(unknownCount));
        Assert.Equal(TimeSpan.FromSeconds(maxSeconds), options.MaxDelay(unknownCount));
    }

    [Fact]
    public void JitterScalesWithCustomBaseDelays()
    {
        var options = new DeliveryRetryOptions
        {
            FirstDelay = TimeSpan.FromSeconds(10),
            SecondDelay = TimeSpan.FromSeconds(50)
        };
        Assert.Equal(TimeSpan.FromSeconds(12), options.MaxDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(60), options.MaxDelay(2));
    }

    [Theory]
    [InlineData(0, 30, 120, 0.2)]
    [InlineData(3, 0, 120, 0.2)]
    [InlineData(3, 30, -1, 0.2)]
    [InlineData(3, 30, 120, -0.1)]
    [InlineData(3, 30, 120, 1.1)]
    public void InvalidSettingsAreRejected(int maxUnknown, int first, int second, double jitterFactor)
    {
        var options = new DeliveryRetryOptions
        {
            MaxUnknownOutcomes = maxUnknown,
            FirstDelay = TimeSpan.FromSeconds(first),
            SecondDelay = TimeSpan.FromSeconds(second),
            JitterFactor = jitterFactor
        };
        Assert.False(options.IsValid());
    }
}
