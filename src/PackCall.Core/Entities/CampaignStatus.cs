using System.Collections.ObjectModel;

namespace PackCall.Core.Entities;

/// <summary>Перечисляет состояния жизненного цикла кампании с зафиксированными целыми значениями.</summary>
public enum CampaignStatus
{
    /// <summary>Черновик: начальное и единственное редактируемое состояние; из него кампанию запускают или формируют доставки.</summary>
    Draft = 0,
    /// <summary>Кампания запущена: воркеры захватывают и отправляют её доставки.</summary>
    InProgress = 1,
    /// <summary>Конечное состояние: все доставки кампании достигли конечных статусов, выходов из него нет.</summary>
    Completed = 2,
    /// <summary>Идёт пакетное создание доставок; редактирование и запуск заблокированы, после создания кампания возвращается в черновик.</summary>
    Forming = 3,
    /// <summary>Кампания приостановлена: захваченные доставки возвращаются в очередь, возобновление продолжает рассылку с датой первого запуска.</summary>
    Paused = 4,
    /// <summary>Недостижимое значение: сохраняется в контракте C#/Python как явно неиспользуемое.</summary>
    /// <remarks>Присваивать или читать его как достижимый статус запрещено; удаление допустимо только вместе с обновлением Python-инструментов (ADR 0001, AD-5).</remarks>
    Failed = -1
}

/// <summary>Допустимые переходы статусов кампании.</summary>
public static class CampaignStatusTransitions
{
    private static readonly ReadOnlySet<CampaignStatus> DraftTargets = [CampaignStatus.Forming, CampaignStatus.InProgress];
    private static readonly ReadOnlySet<CampaignStatus> FormingTargets = [CampaignStatus.Draft];
    private static readonly ReadOnlySet<CampaignStatus> InProgressTargets = [CampaignStatus.Completed, CampaignStatus.Paused];
    private static readonly ReadOnlySet<CampaignStatus> PausedTargets = [CampaignStatus.InProgress];

    /// <summary>Проверяет, допустим ли переход между статусами кампании.</summary>
    public static bool CanTransition(CampaignStatus from, CampaignStatus to) =>
        GetAllowedTargets(from).Contains(to);

    /// <summary>Возвращает множество допустимых целевых статусов; для конечных статусов оно пусто.</summary>
    public static IReadOnlySet<CampaignStatus> GetAllowedTargets(CampaignStatus from) => from switch
    {
        CampaignStatus.Draft => DraftTargets,
        CampaignStatus.Forming => FormingTargets,
        CampaignStatus.InProgress => InProgressTargets,
        CampaignStatus.Paused => PausedTargets,
        _ => ReadOnlySet<CampaignStatus>.Empty
    };
}
