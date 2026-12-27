namespace PackCall.Core.Exceptions;

/// <summary>Возникает, когда один или несколько выбранных для кампании контактов не найдены.</summary>
public sealed class CampaignContactsNotFoundException()
    : ArgumentException(Reason, "contactIds")
{
    public const string Reason = "Один или несколько выбранных контактов не найдены.";
}
