namespace PackCall.Core.Exceptions;

/// <summary>Возникает при сбое формирования кампании и оборачивает исходную причину.</summary>
public sealed class CampaignFormationException(Exception cause)
    : Exception("Не удалось сформировать кампанию.", cause);
