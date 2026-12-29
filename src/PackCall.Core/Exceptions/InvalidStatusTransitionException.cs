using PackCall.Core.Entities;

namespace PackCall.Core.Exceptions;

/// <summary>Попытка выполнить недопустимый переход статуса.</summary>
public sealed class InvalidStatusTransitionException : DomainException
{
    public InvalidStatusTransitionException(string entityName, object previousStatus, object targetStatus)
        : base(BuildMessage(entityName, previousStatus, targetStatus))
    {
    }

    /// <summary>Строит сообщение о недопустимом переходе со списком допустимых целевых статусов.</summary>
    private static string BuildMessage(string entityName, object previousStatus, object targetStatus)
    {
        var allowed = previousStatus switch
        {
            DeliveryStatus from => string.Join(", ", DeliveryStatusTransitions.GetAllowedTargets(from)),
            CampaignStatus from => string.Join(", ", CampaignStatusTransitions.GetAllowedTargets(from)),
            _ => string.Empty
        };

        var suffix = allowed.Length == 0
            ? "переходы из этого статуса запрещены"
            : $"допустимые переходы: {allowed}";

        return $"Недопустимый переход статуса сущности {entityName} из \"{previousStatus}\" в \"{targetStatus}\": {suffix}.";
    }
}
