using System.Collections.ObjectModel;

namespace PackCall.Core.Entities;

/// <summary>Перечисляет состояния доставки с зафиксированными целыми значениями для контракта C# и Python.</summary>
public enum DeliveryStatus
{
    /// <summary>Конечное состояние: оператор канала ответил отказом на отправку.</summary>
    Failed = -1,
    /// <summary>Начальное состояние: доставка ждёт захвата воркером; сюда её возвращают пауза кампании и восстановление после истечения аренды.</summary>
    Waiting = 0,
    /// <summary>Доставка захвачена воркером под аренду и отправляется оператору канала.</summary>
    InProgress = 1,
    /// <summary>Провайдер подтвердил приём сообщения.</summary>
    Sent = 2,
    /// <summary>Конечное состояние: лимит неопределённых исходов исчерпан, автоматические повторы прекращены.</summary>
    Unknown = 3,
    /// <summary>Конечное состояние: доставка отменена без отправки.</summary>
    Cancelled = 4
}

/// <summary>
/// Допустимые переходы статусов доставки.
/// </summary>
public static class DeliveryStatusTransitions
{
    private static readonly ReadOnlySet<DeliveryStatus> WaitingTargets = [DeliveryStatus.InProgress];
    private static readonly ReadOnlySet<DeliveryStatus> InProgressTargets =
        [DeliveryStatus.Sent, DeliveryStatus.Failed, DeliveryStatus.Waiting, DeliveryStatus.Unknown];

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
