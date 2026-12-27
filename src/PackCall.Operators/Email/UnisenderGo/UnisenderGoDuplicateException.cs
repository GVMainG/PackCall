using PackCall.Core.Diagnostics;

namespace PackCall.Operators.Email.UnisenderGo;

/// <summary>
/// Возникает, когда Unisender Go отклоняет повторный запрос с тем же idempotence_key в минутном окне (код 1573):
/// исход первой попытки неизвестен, терминальной записи нет.
/// </summary>
public sealed class UnisenderGoDuplicateException() : TestOperatorException("UnisenderGoDuplicate", Outcome.Protocol);
