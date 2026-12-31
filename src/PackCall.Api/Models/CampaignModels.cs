using System.ComponentModel.DataAnnotations;
using PackCall.Core.Channels;
using PackCall.Core.Entities;

namespace PackCall.Api.Models;

/// <summary>Явный выбор оператора канала: пара channel/name из каталога подключённых модулей.</summary>
public sealed record CampaignOperatorRequest(string Channel, string Name);

/// <summary>Данные для создания кампании по снимку контактов и каналов.</summary>
public sealed record CreateCampaignRequest : IValidatableObject
{
    /// <summary>Название кампании. От 1 до 255 символов, включая хотя бы один непробельный.</summary>
    [Required(ErrorMessage = "Укажите название кампании.")]
    [UnicodeStringLength(255, MinimumLength = 1, ErrorMessage = "Название кампании должно содержать от 1 до 255 символов.")]
    public string Name { get; init; } = null!;

    /// <summary>Непустой текст сообщения. Для кампании с telegram допускается до 4096 символов включительно.</summary>
    [Required(ErrorMessage = "Укажите текст сообщения.")]
    public string MessageText { get; init; } = null!;

    /// <summary>Режим выбора контактов: all или contactIds.</summary>
    [Required(ErrorMessage = "Укажите режим выборки.")]
    [RegularExpression("^(all|contactIds)$", ErrorMessage = "Допустимые режимы выборки: all и contactIds.")]
    public string Selection { get; init; } = null!;

    /// <summary>Непустой массив UUID в режиме contactIds. В режиме all поле отсутствует или равно null.</summary>
    [MinLength(1, ErrorMessage = "Укажите хотя бы один контакт.")]
    public Guid[]? ContactIds { get; init; }

    /// <summary>Непустой массив каналов. Допустимые значения возвращает GET /api/channels.</summary>
    [Required(ErrorMessage = "Укажите каналы кампании.")]
    [MinLength(1, ErrorMessage = "Укажите хотя бы один канал.")]
    public string[] Channels { get; init; } = null!;

    /// <summary>
    /// Необязательный явный выбор операторов по каналам. Без него канал требует единственного
    /// включённого оператора; несколько включённых без выбора дают ошибку неоднозначности.
    /// </summary>
    public CampaignOperatorRequest[]? Operators { get; init; }

    public decimal TelegramBudgetStars { get; init; }

    /// <summary>
    /// Проверяет согласованность режима выборки, каналов и явного выбора операторов, возвращая ошибки валидации.
    /// </summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Name.Contains('\0'))
            yield return new("Название кампании содержит нулевой символ.", [nameof(Name)]);
        if (Selection == "all" && ContactIds is not null)
            yield return new("В режиме all поле contactIds должно отсутствовать или быть равно null.", [nameof(ContactIds)]);
        if (Selection == "contactIds" && ContactIds is null)
            yield return new("В режиме contactIds укажите хотя бы один контакт.", [nameof(ContactIds)]);
        var names = ChannelRegistry.Names;
        if (Channels.Any(channel => channel is null || !names.Contains(channel, StringComparer.Ordinal)))
            yield return new($"Допустимые каналы: {FormatNames(names)}.", [nameof(Channels)]);
        if (!Campaign.IsValidTelegramBudget(TelegramBudgetStars) ||
            TelegramBudgetStars > 0 && !Channels.Contains(ContactChannel.Telegram, StringComparer.Ordinal))
            yield return new("Для Telegram укажите неотрицательный бюджет Stars с точностью до 0,1.",
                [nameof(TelegramBudgetStars)]);
        if (Operators is null)
            yield break;

        var chosen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selection in Operators)
        {
            if (selection is null || selection.Channel is null || !names.Contains(selection.Channel, StringComparer.Ordinal))
            {
                yield return new($"Допустимые каналы: {FormatNames(names)}.", [nameof(Operators)]);
                continue;
            }
            if (string.IsNullOrWhiteSpace(selection.Name))
            {
                yield return new("Укажите имя оператора.", [nameof(Operators)]);
                continue;
            }
            if (!Channels.Contains(selection.Channel, StringComparer.Ordinal))
                yield return new($"Канал '{selection.Channel}' выбран в operators, но отсутствует в channels.", [nameof(Operators)]);
            if (!chosen.Add(selection.Channel))
                yield return new($"Канал '{selection.Channel}' выбран в operators более одного раза.", [nameof(Operators)]);
        }
    }

    /// <summary>Соединяет имена каналов в перечисление с союзом «и» перед последним.</summary>
    private static string FormatNames(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} и {names[^1]}";
}

/// <summary>Проверяет длину строки в скалярных значениях Unicode, чтобы суррогатные пары считались одним символом.</summary>
file sealed class UnicodeStringLengthAttribute(int maximumLength) : StringLengthAttribute(maximumLength)
{
    /// <summary>Проверяет длину строки в скалярных значениях Unicode; null считает допустимым.</summary>
    public override bool IsValid(object? value)
    {
        if (value is not string text)
            return value is null;

        var length = text.EnumerateRunes().Count();
        return length >= MinimumLength && length <= MaximumLength;
    }
}

/// <summary>Изменяемые поля черновика кампании; пропущенное поле сохраняет прежнее значение.</summary>
public sealed record UpdateCampaignRequest
{
    public string? Name { get; init; }
    public string? MessageText { get; init; }
}

public sealed record CreateCampaignRetryRequest(DeliveryStatus[]? Categories, CampaignOperatorRequest[]? Operators)
{
    public decimal TelegramBudgetStars { get; init; }
}

/// <summary>Кампания.</summary>
public sealed record CampaignResponse(
    Guid Id,
    string Name,
    string MessageText,
    CampaignStatus Status,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ExpiresAt = null,
    Guid? ParentCampaignId = null,
    Guid? RootCampaignId = null)
{
    public decimal TelegramBudgetStars { get; init; }
    public decimal TelegramReservedStars { get; init; }
}

/// <summary>Количество доставок кампании по статусам.</summary>
public sealed record DeliveryStatisticsResponse(
    int Total, int Waiting, int InProgress, int Sent, int Failed, int Unknown, int Cancelled);

/// <summary>Итоги формирования по сохранённым контактам, каналам и доставкам.</summary>
/// <param name="SkippedDeliveryCount">Число выбранных пар без доставки. В статусе Forming равно null.</param>
/// <param name="PlannedReachCount">Уникальные контакты хотя бы с одной созданной доставкой.</param>
public sealed record CampaignFormationResponse(
    long SelectedContactCount, IReadOnlyList<string> Channels, int CreatedDeliveryCount, long? SkippedDeliveryCount,
    long PlannedReachCount);

/// <summary>Кампания со статистикой доставок и итогами формирования.</summary>
public sealed record CampaignDetailsResponse(
    CampaignResponse Campaign, DeliveryStatisticsResponse Deliveries, CampaignFormationResponse Formation,
    CampaignSummaryResponse Summary);

/// <summary>Прогресс доставок и охват уникальных контактов.</summary>
public sealed record CampaignSummaryResponse(decimal DeliveryProgressPercent, long ConfirmedReachCount, decimal ReachPercent,
    IReadOnlyList<CampaignRouteNoticeResponse> RouteNotices, IReadOnlyList<RetryCancellationBasisResponse> RetryCancellationBases);

public sealed record CampaignRouteNoticeResponse(string Channel, string? Operator, string Reason);
public sealed record RetryCancellationBasisResponse(Guid DeliveryId, Guid? CampaignId, int DeliveryCount);
