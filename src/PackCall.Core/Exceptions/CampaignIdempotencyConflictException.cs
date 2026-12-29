namespace PackCall.Core.Exceptions;

/// <summary>Ключ идемпотентности уже использован с другим запросом на создание кампании.</summary>
public sealed class CampaignIdempotencyConflictException : DomainException
{
    private const string Description = "Ключ идемпотентности уже использован с другим запросом.";

    public CampaignIdempotencyConflictException() : base(Description) { }
}
