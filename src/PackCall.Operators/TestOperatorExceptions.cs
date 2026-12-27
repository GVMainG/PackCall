using PackCall.Core.Diagnostics;
using PackCall.Core.Sending;

namespace PackCall.Operators;

/// <summary>Определяет базовое исключение тестового оператора с кодом и исходом измерения.</summary>
public abstract class TestOperatorException(string code, Outcome outcome) : SendException(code, outcome);

/// <summary>Возникает, когда тестовый оператор отклоняет запрос при проверке.</summary>
public sealed class TestOperatorValidationException() : TestOperatorException("TestOperatorValidation", Outcome.Validation);
/// <summary>Возникает, когда ответ тестового оператора нарушает протокол обмена.</summary>
public sealed class TestOperatorProtocolException() : TestOperatorException("TestOperatorProtocol", Outcome.Protocol);
/// <summary>Возникает, когда тестовый оператор сообщает об ошибке на своей стороне.</summary>
public sealed class TestOperatorServiceException() : TestOperatorException("TestOperatorService", Outcome.Service);
/// <summary>Возникает при сбое HTTP-передачи запроса тестовому оператору.</summary>
public sealed class TestOperatorTransportException() : TestOperatorException("TestOperatorTransport", Outcome.Transport);
/// <summary>Возникает, когда ожидание ответа тестового оператора превышает таймаут.</summary>
public sealed class TestOperatorTimeoutException() : TestOperatorException("TestOperatorTimeout", Outcome.Timeout);
