using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Services;

namespace PackCall.Api.Controllers;

/// <summary>Создание, запуск, приостановка, возобновление и чтение кампаний.</summary>
[ApiController]
[Route("api/campaigns")]
public sealed class CampaignsController(ICampaignService campaigns) : ControllerBase
{
    /// <summary>Возвращает страницу кампаний.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(PageResponse<CampaignResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PageResponse<CampaignResponse>>> GetCampaigns(
        [FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var page = await campaigns.GetCampaignsAsync(pageNumber, pageSize, ct);
        return Ok(page.ToResponse(pageNumber, pageSize, campaign => campaign.ToResponse()));
    }

    /// <summary>Возвращает кампанию, число доставок по статусам и итоги формирования.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(CampaignDetailsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CampaignDetailsResponse>> GetCampaign(Guid id, CancellationToken ct)
    {
        var details = await campaigns.GetCampaignDetailsAsync(id, ct);
        if (details is null)
            return NotFound();

        return Ok(new CampaignDetailsResponse(details.Campaign.ToResponse(), details.Deliveries.ToResponse(),
            new CampaignFormationResponse(details.SelectedContactCount, details.Channels,
                details.Deliveries.Total, details.SkippedDeliveryCount, details.PlannedReachCount),
            new CampaignSummaryResponse(details.DeliveryProgressPercent, details.ConfirmedReachCount, details.ReachPercent,
                details.RouteNotices.Select(notice => new CampaignRouteNoticeResponse(notice.Channel, notice.Operator, notice.Reason)).ToArray(),
                details.RetryCancellationBases.Select(basis =>
                    new RetryCancellationBasisResponse(basis.DeliveryId, basis.CampaignId, basis.DeliveryCount)).ToArray())));
    }

    /// <summary>Создаёт кампанию и доставки для выбранных контактов и каналов.</summary>
    [HttpPost]
    [EndpointDescription(
        "Поля name, messageText, selection и channels обязательны. Имя и текст должны содержать непробельные символы. " +
        "В режиме all поле contactIds отсутствует или равно null. В режиме contactIds требуется непустой массив существующих UUID. " +
        "Допустимые каналы возвращает GET /api/channels. С каналом telegram текст ограничен 4096 кодовыми точками Unicode включительно. " +
        "Повторяющиеся UUID и каналы учитываются один раз. Снимок включает контакты без адреса выбранного канала. " +
        "Необязательное поле operators задаёт явный выбор оператора парами channel/name для каналов из channels. " +
        "Без явного выбора канал требует единственного включённого оператора; несколько включённых дают 400 с диагностикой. " +
        "Черновик допускается и без включённых операторов; старт такой кампании отклоняется с 409. " +
        "Необязательный заголовок Idempotency-Key (1–255 символов) защищает от повторного создания: " +
        "повтор совпадающего запроса возвращает прежнюю кампанию, включая стадию Forming; " +
        "изменённый запрос с тем же ключом получает 409. Без ключа каждый запрос создаёт новую кампанию.")]
    [ProducesResponseType<CampaignResponse>(StatusCodes.Status201Created,
        Description = "Кампания в Draft после завершения формирования, включая случай без доставок. " +
            "При повторе с тем же Idempotency-Key возвращается прежняя кампания, возможно ещё в Forming.")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict,
        Description = "Ключ идемпотентности уже использован с другим запросом.")]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json",
        Description = "Ошибка формата, валидации или отсутствующий контакт. Причина указана в errors. " +
            "Ключ errors регистронезависим: «Operators» — модельная валидация формата, «operators» — сервисные ошибки " +
            "выбора оператора (неизвестная или чужая пара, неоднозначность маршрута).")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError, "application/problem+json",
        Description = "Ошибка при формировании кампании.")]
    public async Task<ActionResult<CampaignResponse>> CreateCampaign(
        CreateCampaignRequest request, CancellationToken ct,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
    {
        // Пробельное значение заголовка привязка модели трактует как отсутствие ключа.
        if (idempotencyKey is { Length: > 255 })
            throw new ArgumentException("Ключ идемпотентности должен содержать не более 255 символов.");
        try
        {
            var campaign = await campaigns.CreateCampaignAsync(request.Name, request.MessageText,
                request.ContactIds, request.Channels, ct,
                request.Operators?.Select(selection => (selection.Channel, selection.Name)).ToArray(), idempotencyKey,
                request.TelegramBudgetStars);
            return CreatedAtAction(nameof(GetCampaign), new { id = campaign.Id }, campaign.ToResponse());
        }
        catch (CampaignContactsNotFoundException)
        {
            ModelState.AddModelError("contactIds", CampaignContactsNotFoundException.Reason);
            return ValidationProblem(ModelState);
        }
        catch (CampaignMessageValidationException error)
        {
            ModelState.AddModelError(nameof(CreateCampaignRequest.MessageText), error.Reason);
            return ValidationProblem(ModelState);
        }
        catch (ArgumentException error)
        {
            ModelState.AddModelError("operators", error.Message);
            return ValidationProblem(ModelState);
        }
        catch (CampaignRouteAmbiguousException error)
        {
            ModelState.AddModelError("operators", $"{error.Message} Укажите оператора явно в поле operators.");
            return ValidationProblem(ModelState);
        }
    }

    /// <summary>Изменяет поля черновика кампании.</summary>
    [HttpPatch("{id:guid}")]
    [ProducesResponseType(typeof(CampaignResponse), StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json",
        Description = "Ошибка валидации. Новый текст должен содержать непробельные символы, быть корректным Unicode, " +
            "не содержать U+0000 и удовлетворять правилам сохранённых каналов (errors.messageText). " +
            "Имя должно содержать непробельные символы (errors.name). " +
            "Если ни одного поля не указано, возвращается ProblemDetails без errors.")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CampaignResponse>> UpdateCampaign(
        Guid id, UpdateCampaignRequest request, CancellationToken ct)
    {
        var existing = await campaigns.GetCampaignAsync(id, ct);
        if (existing is null)
            return NotFound();
        if (request.Name is null && request.MessageText is null)
            return BadRequest(new ProblemDetails { Status = 400, Title = "Укажите хотя бы одно поле." });

        try
        {
            var updated = await campaigns.UpdateCampaignAsync(
                id, request.Name ?? existing.Name, request.MessageText ?? existing.MessageText, ct);
            return Ok(updated.ToResponse());
        }
        catch (ArgumentException error)
        {
            ModelState.AddModelError(error.ParamName ?? "messageText", error.Message);
            return ValidationProblem(ModelState);
        }
    }

    /// <summary>Создаёт черновик связанного повтора для выбранных исходов.</summary>
    [HttpPost("{id:guid}/retry")]
    [ProducesResponseType(typeof(CampaignResponse), StatusCodes.Status201Created)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CampaignResponse>> CreateRetry(Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateCampaignRetryRequest? request, CancellationToken ct)
    {
        try
        {
            if (request?.Operators?.Any(item => item is null) == true)
                throw new ArgumentException("Укажите канал и имя оператора.", "operators");

            var retry = await campaigns.CreateRetryAsync(id, request?.Categories ?? [DeliveryStatus.Failed],
                request?.Operators?.Select(item => (item.Channel, item.Name)).ToArray() ?? [], ct,
                request?.TelegramBudgetStars ?? 0);
            return CreatedAtAction(nameof(GetCampaign), new { id = retry.Id }, retry.ToResponse());
        }
        catch (ArgumentException error)
        {
            ModelState.AddModelError(error.ParamName ?? "categories", error.Message);
            return ValidationProblem(ModelState);
        }
    }

    /// <summary>Запускает черновик кампании; повторный запуск уже запущенной кампании безопасен.</summary>
    [HttpPost("{id:guid}/start")]
    [ProducesResponseType(typeof(CampaignResponse), StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json",
        Description = "Неоднозначный маршрут канала: несколько включённых операторов без закреплённого выбора. Причина указана в errors.")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict,
        "text/plain", "application/json", "text/json", "application/problem+json")]
    public async Task<ActionResult<CampaignResponse>> StartCampaign(Guid id, CancellationToken ct)
    {
        try
        {
            return await ApplyTransitionAsync(campaigns.StartCampaignAsync, id, ct);
        }
        catch (CampaignRouteAmbiguousException error)
        {
            // Старт не принимает поле operators: подсказка объясняет, как обеспечить единственный маршрут.
            ModelState.AddModelError("operators",
                $"{error.Message} Обеспечьте единственный доступный маршрут: отключите лишний модуль или пересоздайте кампанию с явным operators.");
            return ValidationProblem(ModelState);
        }
    }

    /// <summary>Приостанавливает запущенную кампанию; начатые отправки могут завершиться. Повторный запрос безопасен.</summary>
    [HttpPost("{id:guid}/pause")]
    [ProducesResponseType(typeof(CampaignResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<CampaignResponse>> PauseCampaign(Guid id, CancellationToken ct) =>
        ApplyTransitionAsync(campaigns.PauseCampaignAsync, id, ct);

    /// <summary>Возобновляет приостановленную кампанию. Повторный запрос для запущенной кампании безопасен.</summary>
    [HttpPost("{id:guid}/resume")]
    [ProducesResponseType(typeof(CampaignResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<CampaignResponse>> ResumeCampaign(Guid id, CancellationToken ct, [FromQuery] bool confirmCurrent = false) =>
        ApplyTransitionAsync((campaignId, token) => campaigns.ResumeCampaignAsync(campaignId, token, confirmCurrent), id, ct);

    /// <summary>Удаляет кампанию, если она не обрабатывается и не приостановлена.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCampaign(Guid id, CancellationToken ct) =>
        await campaigns.DeleteCampaignAsync(id, ct) ? NoContent() : NotFound();

    /// <summary>Отменяет формирование кампании: удаляет её, только если она ещё Forming.</summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict,
        Description = "Кампания больше не формируется: черновик сохранён либо кампания удалена.")]
    public async Task<IActionResult> CancelForming(Guid id, CancellationToken ct)
    {
        await campaigns.CancelFormingAsync(id, ct);
        return NoContent();
    }

    /// <summary>Возвращает страницу доставок кампании.</summary>
    [HttpGet("{id:guid}/deliveries")]
    [ProducesResponseType(typeof(PageResponse<DeliveryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PageResponse<DeliveryResponse>>> GetDeliveries(
        Guid id, [FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        // Отсутствующая кампания даёт 404, а существующая без доставок — пустую страницу.
        if (await campaigns.GetCampaignAsync(id, ct) is null)
            return NotFound();

        var page = await campaigns.GetDeliveriesAsync(id, pageNumber, pageSize, ct);
        return Ok(page.ToResponse(pageNumber, pageSize, delivery => delivery.ToResponse()));
    }

    /// <summary>Применяет переход статуса кампании и возвращает её актуальное состояние в ответе 200.</summary>
    private async Task<ActionResult<CampaignResponse>> ApplyTransitionAsync(
        Func<Guid, CancellationToken, Task<Campaign>> transition, Guid id, CancellationToken ct)
    {
        var saved = await transition(id, ct);
        var campaign = await campaigns.GetCampaignAsync(id, ct) ?? saved;
        return Ok(campaign.ToResponse());
    }
}
