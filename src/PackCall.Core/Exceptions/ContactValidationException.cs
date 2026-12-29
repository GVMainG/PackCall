namespace PackCall.Core.Exceptions;

/// <summary>Возникает, когда адрес или канал контакта не проходит проверку допустимости.</summary>
public sealed class ContactValidationException(string message) : DomainException(message);
