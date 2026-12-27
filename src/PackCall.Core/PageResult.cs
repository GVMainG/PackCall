namespace PackCall.Core
{
    /// <summary>Хранит страницу элементов и общее число записей для пагинации.</summary>
    public sealed record PageResult<T>(IReadOnlyList<T> Items, int TotalCount);
}
