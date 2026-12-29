namespace PackCall.Core.Repositorys;

/// <summary>Пропуск журнала: переходы доставки, не записанные в журнал.</summary>
/// <param name="DeliveryId">Идентификатор доставки.</param>
/// <param name="TransitionCount">Число зафиксированных смен состояния доставки.</param>
/// <param name="MaxJournalTransitionNo">Максимальный номер перехода в журнале; null при отсутствии записей.</param>
public sealed record DeliveryJournalGap(Guid DeliveryId, int TransitionCount, int? MaxJournalTransitionNo);
