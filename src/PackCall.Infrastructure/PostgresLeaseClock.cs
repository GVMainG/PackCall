using Microsoft.EntityFrameworkCore;
using PackCall.Core;

namespace PackCall.Infrastructure;

/// <summary>Предоставляет текущее время часов PostgreSQL, по которым выдано закрепление доставок.</summary>
public sealed class PostgresLeaseClock(IDbContextFactory<AppDbContext> factory) : ILeaseClock
{
    /// <inheritdoc/>
    public async Task<DateTime> GetUtcNowAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
    }
}
