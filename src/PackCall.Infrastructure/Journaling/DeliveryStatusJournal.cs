using Microsoft.EntityFrameworkCore;
using PackCall.Core.Journaling;

namespace PackCall.Infrastructure.Journaling;

/// <summary>Дописывает записи о сменах статуса доставки в журнал отдельным контекстом БД.</summary>
internal sealed class DeliveryStatusJournal(IDbContextFactory<AppDbContext> contextFactory)
    : IDeliveryStatusJournal
{
    /// <inheritdoc/>
    public async Task AppendAsync(StatusChangeEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);

        // Отдельный контекст сохраняет запись журнала без накопленных изменений репозитория.
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.DeliveryStatusJournal.Add(DeliveryStatusJournalRecord.FromEntry(entry));
        await context.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public async Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return;

        // Один контекст и одно сохранение на пакет фактических переходов.
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        context.DeliveryStatusJournal.AddRange(entries.Select(DeliveryStatusJournalRecord.FromEntry));
        await context.SaveChangesAsync(ct);
    }
}
