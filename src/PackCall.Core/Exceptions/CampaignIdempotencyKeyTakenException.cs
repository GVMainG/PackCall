namespace PackCall.Core.Exceptions;

/// <summary>Конкурентный запрос занял ключ идемпотентности раньше сохранения этой кампании.</summary>
public sealed class CampaignIdempotencyKeyTakenException : Exception
{
    public CampaignIdempotencyKeyTakenException(Exception innerException)
        : base("Ключ идемпотентности занят конкурентным запросом.", innerException) { }
}
