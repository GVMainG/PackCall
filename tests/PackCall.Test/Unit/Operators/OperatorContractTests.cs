using System.Reflection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Sending;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public class OperatorContractTests
{
    [Fact]
    public void OperatorKeyComparesChannelAndNameExactlyWithCase()
    {
        var key = new OperatorKey("email", "EmailMockAgnostic");
        Assert.Equal(new OperatorKey("email", "EmailMockAgnostic"), key);
        Assert.Equal(new OperatorKey("email", "EmailMockAgnostic").GetHashCode(), key.GetHashCode());
        Assert.NotEqual(new OperatorKey("Email", "EmailMockAgnostic"), key);
        Assert.NotEqual(new OperatorKey("email", "emailmockagnostic"), key);
        Assert.NotEqual(new OperatorKey("email", "EmailMockAgnosticHttp"), key);
        Assert.NotEqual(new OperatorKey("a/b", "c"), new OperatorKey("a", "b/c"));
        Assert.Equal("email/EmailMockAgnostic", key.ToString());
    }

    [Theory]
    [InlineData(Outcome.Validation)]
    [InlineData(Outcome.Service)]
    [InlineData(Outcome.Protocol)]
    [InlineData(Outcome.Transport)]
    [InlineData(Outcome.Timeout)]
    public void CoreSendExceptionCarriesSafeCodeAndMeasurementCategory(Outcome expected)
    {
        var exception = new CoreSendFailure("SafeCode", expected);
        Assert.IsAssignableFrom<IMeasuredFailure>(exception);
        Assert.Equal(expected, exception.MeasurementOutcome);
        Assert.Equal(expected, MeasuredOperation.Failure(exception));
        Assert.Equal("SafeCode", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.IsNotAssignableFrom<OperationCanceledException>(exception);
    }

    [Fact]
    public void OperationCancellationIsNotASendFailure() =>
        Assert.Equal(Outcome.Cancelled, MeasuredOperation.Failure(new OperationCanceledException()));

    [Fact]
    public void MeasurementProfileDefaultAndShapeAreSafe()
    {
        Assert.Equal("inprocess", OperatorMeasurementProfile.Default.Mode);
        Assert.Equal(TimeSpan.FromSeconds(5), OperatorMeasurementProfile.Default.Timeout);
        Assert.False(OperatorMeasurementProfile.Default.SimulateErrors);
        Assert.Equal(new[] { "Mode", "Timeout", "SimulateErrors" },
            typeof(OperatorMeasurementProfile).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(property => property.Name));
    }

    private sealed class CoreSendFailure(string code, Outcome outcome) : SendException(code, outcome);
}
