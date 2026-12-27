namespace PackCall.Core.Exceptions;

/// <summary>Возникает при взаимоблокировке транзакций записи контакта в БД, когда запрос нужно повторить.</summary>
public sealed class ContactWriteDeadlockException(Exception innerException)
    : Exception("Запись контакта прервана. Повторите запрос.", innerException);
