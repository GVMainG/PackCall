using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using PackCall.Core;

namespace PackCall.Infrastructure.Repositories;

/// <summary>Читает страницу запроса в порядке Id и вычисляет смещение с защитой от переполнения.</summary>
internal static class Pagination
{
    public static async Task<PageResult<T>> ReadPageAsync<T>(
        IQueryable<T> query, Expression<Func<T, Guid>> id, int pageNumber, int pageSize, CancellationToken ct)
    {
        var skip = GetOffset(pageNumber, pageSize);
        var totalCount = await query.CountAsync(ct);
        var items = await query.OrderBy(id).Skip(skip).Take(pageSize).ToListAsync(ct);
        return new PageResult<T>(items, totalCount);
    }

    public static int GetOffset(int pageNumber, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        try
        {
            return checked((pageNumber - 1) * pageSize);
        }
        catch (OverflowException exception)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber), exception);
        }
    }
}
