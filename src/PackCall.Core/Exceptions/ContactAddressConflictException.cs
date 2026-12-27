namespace PackCall.Core.Exceptions;

/// <summary>Возникает при попытке занять адрес, уже закреплённый за другим контактом в том же канале.</summary>
public sealed class ContactAddressConflictException : DomainException
{
    private const string Description = "Этот адрес канала уже принадлежит другому контакту.";

    public ContactAddressConflictException() : base(Description) { }

    public ContactAddressConflictException(Exception innerException) : base(Description, innerException) { }
}
