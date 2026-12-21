using PackCall.Core.Diagnostics;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

public abstract class TestOperatorException(string code, Outcome outcome) : SendException(code, outcome);

public sealed class TestOperatorValidationException() : TestOperatorException("TestOperatorValidation", Outcome.Validation);
public sealed class TestOperatorProtocolException() : TestOperatorException("TestOperatorProtocol", Outcome.Protocol);
public sealed class TestOperatorServiceException() : TestOperatorException("TestOperatorService", Outcome.Service);
public sealed class TestOperatorTransportException() : TestOperatorException("TestOperatorTransport", Outcome.Transport);
public sealed class TestOperatorTimeoutException() : TestOperatorException("TestOperatorTimeout", Outcome.Timeout);
