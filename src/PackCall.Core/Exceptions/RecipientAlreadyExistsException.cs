namespace PackCall.Core.Exceptions;

/// <summary>Получатель с таким email уже есть в аудитории.</summary>
public sealed class RecipientAlreadyExistsException(Exception innerException)
    : DomainException("Получатель с таким email уже существует.", innerException);
