namespace PackCall.Core.Exceptions;

/// <summary>
/// Возникает, когда у канала включено несколько операторов, а явный выбор не сделан. Подсказку конкретной операции (создание или старт) добавляет контроллер в catch.
/// </summary>
public sealed class CampaignRouteAmbiguousException(string channel, IReadOnlyList<string> operators)
    : DomainException($"Для канала «{channel}» включено несколько операторов: {string.Join(", ", operators)}.")
{
    public string Channel => channel;
    public IReadOnlyList<string> Operators => operators;
}
