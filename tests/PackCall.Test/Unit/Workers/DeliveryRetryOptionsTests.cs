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
        Assert.Equal(TimeSpan.FromSeconds(6), options.Jitter);
    }

    [Theory]
    [InlineData(0, 30, 120, 6)]
    [InlineData(3, 0, 120, 6)]
    [InlineData(3, 30, -1, 6)]
    [InlineData(3, 30, 120, -1)]
    public void InvalidSettingsAreRejected(int maxUnknown, int first, int second, int jitter)
    {
        var options = new DeliveryRetryOptions
        {
            MaxUnknownOutcomes = maxUnknown,
            FirstDelay = TimeSpan.FromSeconds(first),
            SecondDelay = TimeSpan.FromSeconds(second),
            Jitter = TimeSpan.FromSeconds(jitter)
        };
        Assert.False(options.IsValid());
    }
}
