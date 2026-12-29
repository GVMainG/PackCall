using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;

namespace PackCall.Core.Services;

/// <summary>Запись импорта: имя и пары канал/адрес как в исходном файле, без нормализации.</summary>
public sealed record ContactImportEntry(
    string? DisplayName, IReadOnlyList<(string? Channel, string? Address)>? Channels);

/// <summary>Пропуск импорта: номер записи в исходном файле и причины отказа.</summary>
public sealed record ContactImportSkip(int RecordNumber, IReadOnlyList<string> Reasons);

/// <summary>Итог импорта пакета: число сохранённых контактов и все пропущенные записи.</summary>
public sealed record ContactImportResult(int ImportedCount, IReadOnlyList<ContactImportSkip> Skipped);

/// <summary>
/// Синхронно импортирует пакет контактов: сохраняет корректные записи и возвращает пропуски с причинами.
/// Занятый адрес пропускается без дубля, поэтому повтор после потери ответа безопасен.
/// </summary>
public sealed class ContactImportService(IContactRepository contacts)
{
    /// <summary>Предельное число записей одного синхронного пакета.</summary>
    public const int MaxBatchSize = 10000;

    /// <summary>Импортирует пакет; номера записей в исходном файле начинаются с firstRecordNumber.</summary>
    public async Task<ContactImportResult> ImportAsync(
        int firstRecordNumber, IReadOnlyList<ContactImportEntry> entries, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(firstRecordNumber, 1);
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count is 0 or > MaxBatchSize)
            throw new ArgumentException($"Пакет должен содержать от 1 до {MaxBatchSize} записей.", nameof(entries));
        if ((long)firstRecordNumber + entries.Count - 1 > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(firstRecordNumber), "Номера записей выходят за диапазон int.");

        var skipped = new List<ContactImportSkip>();
        var valid = new List<(int RecordNumber, Contact Contact)>();
        for (var index = 0; index < entries.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var recordNumber = firstRecordNumber + index;
            if (TryCreateContact(entries[index], out var contact, out var reasons))
                valid.Add((recordNumber, contact!));
            else
                skipped.Add(new ContactImportSkip(recordNumber, reasons));
        }

        var importedCount = 0;
        if (valid.Count > 0)
        {
            var saved = await contacts.ImportAsync(valid.Select(item => item.Contact).ToArray(), ct);
            for (var index = 0; index < valid.Count; index++)
            {
                if (saved[index])
                    importedCount++;
                else
                    skipped.Add(new ContactImportSkip(valid[index].RecordNumber, ["Адрес канала уже занят."]));
            }
        }

        skipped.Sort((left, right) => left.RecordNumber.CompareTo(right.RecordNumber));
        return new ContactImportResult(importedCount, skipped);
    }

    /// <summary>Проверяет запись доменными правилами создания контакта и собирает все причины отказа.</summary>
    private static bool TryCreateContact(ContactImportEntry entry, out Contact? contact, out List<string> reasons)
    {
        reasons = [];
        if (entry.DisplayName is { Length: > 255 })
            reasons.Add("Имя контакта должно содержать не более 255 символов.");
        if (entry.DisplayName?.Contains('\0') == true)
            reasons.Add("Имя контакта содержит недопустимый символ.");

        contact = null;
        try
        {
            contact = Contact.Create((entry.Channels ?? []).Select(pair => pair.Channel is null
                ? throw new ContactValidationException("Укажите канал и адрес для каждой записи.")
                : (pair.Channel, pair.Address)), DateTime.UtcNow);
            contact.DisplayName = entry.DisplayName;
        }
        catch (ContactValidationException exception)
        {
            reasons.Add(exception.Message);
        }

        return reasons.Count == 0;
    }
}
