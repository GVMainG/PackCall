namespace PackCall.Core.Exceptions;

// Несколько включённых операторов канала без явного выбора: маршрут не определён.
public sealed class CampaignRouteAmbiguousException(string channel, IReadOnlyList<string> operators)
    : DomainException($"Для канала «{channel}» включено несколько операторов: {string.Join(", ", operators)}. " +
        "Укажите оператора явно в поле operators.")
{
}
