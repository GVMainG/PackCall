namespace PackCall.Core.Exceptions;

/// <summary>Сбой хранилища квоты отправки с безопасной причиной для журнала.</summary>
public sealed class SendQuotaStoreException : Exception
{
    public SendQuotaStoreException(string operation, string reason, Exception innerException)
        : base($"SendQuotaStore {operation} failed: {reason}.", innerException)
    {
        Operation = operation;
        Reason = reason;
    }

    public string Operation { get; }
    public string Reason { get; }
}
