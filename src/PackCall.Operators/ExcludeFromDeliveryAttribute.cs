namespace PackCall.Operators;

/// <summary>
/// Помечает модуль оператора, сохранённый в коде, но исключённый из состава поставки:
/// он не обнаруживается каталогом API и Worker и не входит в комплект выпуска.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class ExcludeFromDeliveryAttribute : Attribute
{
}
