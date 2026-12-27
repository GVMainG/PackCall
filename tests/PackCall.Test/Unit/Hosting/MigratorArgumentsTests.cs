using PackCall.Migrator;

namespace PackCall.Core.Test;

public sealed class MigratorArgumentsTests
{
    [Theory]
    [InlineData("test", "test")]
    [InlineData("prod", "prod")]
    [InlineData(" TEST ", " TEST ")]
    [InlineData("TeSt", "TeSt")]
    public void ConfirmEnvironment_ReturnsRawValueForSingleKeyValueArgument(string raw, string expected)
    {
        Assert.Equal(expected, MigratorArguments.ConfirmEnvironment([$"--confirm-environment={raw}"]));
    }

    [Fact]
    public void ConfirmEnvironment_IgnoresForeignArgumentsAndReturnsOnlyRawMatchingValue()
    {
        var args = new[] { "--environment=test", "--confirm-environment=prod", "positional", "--other=test" };

        Assert.Equal("prod", MigratorArguments.ConfirmEnvironment(args));
    }

    [Fact]
    public void ConfirmEnvironment_PreservesEmptyRawValue()
    {
        Assert.Equal(string.Empty, MigratorArguments.ConfirmEnvironment(["--confirm-environment="]));
    }

    [Fact]
    public void ConfirmEnvironment_ReturnsNullWhenMissingOrOnlyForeignKeys()
    {
        AssertNull();
        AssertNull("--environment=test");
        AssertNull("--confirm=test", "test");
    }

    [Fact]
    public void ConfirmEnvironment_ReturnsNullForSpaceSeparatedForm()
    {
        AssertNull("--confirm-environment", "test");
        AssertNull("--confirm-environment", "--confirm-environment=test");
    }

    [Fact]
    public void ConfirmEnvironment_ReturnsNullForRepeatedKeyValueArguments()
    {
        AssertNull("--confirm-environment=test", "--confirm-environment=test");
        AssertNull("--confirm-environment=test", "--confirm-environment=prod");
        AssertNull("--confirm-environment=", "--confirm-environment=test");
    }

    [Fact]
    public void ConfirmEnvironment_ReturnsNullForOtherFormsOfSameKey()
    {
        AssertNull("--confirm-environment:test");
        AssertNull("--confirm-environment");
        AssertNull("--confirm-environment-extra=test");
        AssertNull("--Confirm-Environment=test");
        AssertNull("-confirm-environment=test");
        AssertNull("confirm-environment=test");
        AssertNull("--confirm-environment=test", "--confirm-environment-extra=test");
        AssertNull("--confirm-environment=test", "--confirm-environment:test");
    }

    [Fact]
    public void ConfirmEnvironment_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => MigratorArguments.ConfirmEnvironment(null!));
    }

    private static void AssertNull(params string[] args) => Assert.Null(MigratorArguments.ConfirmEnvironment(args));
}
