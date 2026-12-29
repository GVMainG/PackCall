using System.ComponentModel.DataAnnotations;
using PackCall.Core.Services;

namespace PackCall.Api.Models;

/// <summary>Адрес канала как в исходном файле; значения не нормализуются.</summary>
public sealed record ImportChannelRequest(string? Channel, string? Address);

/// <summary>Запись импорта: имя и адреса как в исходном файле.</summary>
public sealed record ImportContactRequest(ImportChannelRequest?[]? Channels, string? DisplayName = null);

/// <summary>Пакет импорта; firstRecordNumber задаёт номер первой записи в исходном файле.</summary>
public sealed record ImportContactsRequest(
    [Required, MinLength(1), MaxLength(ContactImportService.MaxBatchSize)] ImportContactRequest?[] Contacts,
    [Range(1, int.MaxValue)] int FirstRecordNumber = 1);

/// <summary>Пропущенная запись: номер в исходном файле, исходные значения и причины отказа.</summary>
public sealed record ImportSkippedRecordResponse(
    int RecordNumber, ImportContactRequest? Contact, IReadOnlyList<string> Reasons);

/// <summary>Итог импорта: число сохранённых контактов и все пропущенные записи.</summary>
public sealed record ImportContactsResponse(
    int ImportedCount, int SkippedCount, IReadOnlyList<ImportSkippedRecordResponse> Skipped);
