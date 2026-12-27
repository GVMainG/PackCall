using System.Collections.ObjectModel;

namespace PackCall.Core.Entities;

/// <summary>Перечисляет состояния доставки с зафиксированными целыми значениями для контракта C# и Python.</summary>
public enum DeliveryStatus
{
    Failed = -1,
    Waiting = 0,
    InProgress = 1,
    /// <summary>Провайдер подтвердил приём сообщения.</summary>
    Sent = 2
}

/// <summary>
/// Допустимые переходы статусов доставки.
/// </summary>
public static class DeliveryStatusTransitions
{
    private static readonly ReadOnlySet<DeliveryStatus> WaitingTargets = [DeliveryStatus.InProgress];
    private static readonly ReadOnlySet<DeliveryStatus> InProgressTargets =
        [DeliveryStatus.Sent, DeliveryStatus.Failed, DeliveryStatus.Waiting];

    /// <summary>Проверяет, допустим ли переход между статусами доставки.</summary>
    public static bool CanTransition(DeliveryStatus from, DeliveryStatus to) =>
        GetAllowedTargets(from).Contains(to);

    /// <summary>Возвращает множество допустимых целевых статусов доставки; для конечных статусов оно пусто.</summary>
    public static IReadOnlySet<DeliveryStatus> GetAllowedTargets(DeliveryStatus from) => from switch
    {
        DeliveryStatus.Waiting => WaitingTargets,
        DeliveryStatus.InProgress => InProgressTargets,
        _ => ReadOnlySet<DeliveryStatus>.Empty
    };
}
