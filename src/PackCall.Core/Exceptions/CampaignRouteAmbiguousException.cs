namespace PackCall.Core.Exceptions;

// Несколько включённых операторов канала без явного выбора: маршрут не определён.
// Подсказку конкретной операции (создание или старт) добавляет контроллер в catch.
public sealed class CampaignRouteAmbiguousException(string channel, IReadOnlyList<string> operators)
    : DomainException($"Для канала «{channel}» включено несколько операторов: {string.Join(", ", operators)}.")
{
    public string Channel => channel;
    public IReadOnlyList<string> Operators => operators;
}
