namespace PackCall.Core.Repositorys;

/// <summary>Пропуск журнала: переходы доставки, не записанные в журнал.</summary>
/// <param name="DeliveryId">Идентификатор доставки.</param>
/// <param name="TransitionCount">Число зафиксированных смен состояния доставки.</param>
/// <param name="MaxJournalTransitionNo">Максимальный номер перехода в журнале; null при отсутствии записей.</param>
/// <param name="MissingTransitions">Число переходов без нумерованной записи журнала.</param>
public sealed record DeliveryJournalGap(Guid DeliveryId, int TransitionCount, int? MaxJournalTransitionNo, int MissingTransitions);
