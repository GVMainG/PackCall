using Microsoft.Extensions.Configuration;

namespace PackCall.Core.Test;

public abstract class OperatorTestBase
{
    private protected static IConfiguration Config(string? environment = "test", string? mode = "inprocess", string? simulate = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["PACKCALL_ENVIRONMENT"] = environment, ["TEST_SENDER_MODE"] = mode,
            ["TEST_SIMULATE_ERRORS"] = simulate, ["TEST_OPERATOR_URL"] = "http://localhost:8000" }).Build();
}
