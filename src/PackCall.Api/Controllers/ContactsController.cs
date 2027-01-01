using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using PackCall.Api.Models;
using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;

namespace PackCall.Api.Controllers;

/// <summary>Управление контактами и адресами.</summary>
[ApiController]
[Route("api/contacts")]
public sealed class ContactsController(IContactRepository contacts, ContactImportService import) : ControllerBase
{
    /// <summary>Создаёт контакт с адресами каналов и возвращает 201 со ссылкой на созданный контакт.</summary>
    [HttpPost]
    [ProducesResponseType<ContactResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable, "application/problem+json")]
    public async Task<ActionResult<ContactResponse>> Create(CreateContactRequest request, CancellationToken ct)
    {
        if (request.DisplayName?.Contains('\0') == true)
            throw new ArgumentException("Имя контакта содержит недопустимый символ.");

        var contact = Contact.Create(Addresses(request.Channels), DateTime.UtcNow);
        contact.DisplayName = request.DisplayName;
        var created = await contacts.CreateAsync(contact, ct);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created.ToContactResponse());
    }

    /// <summary>Импортирует пакет до 10 000 записей; возвращает число сохранённых и пропуски с исходными значениями.</summary>
    [HttpPost("import")]
    [ProducesResponseType<ImportContactsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable, "application/problem+json")]
    public async Task<ActionResult<ImportContactsResponse>> Import(ImportContactsRequest request, CancellationToken ct)
    {
        var entries = request.Contacts.Select(record => new ContactImportEntry(
            record?.DisplayName,
            record?.Channels?.Select(channel => (Channel: channel?.Channel, Address: channel?.Address)).ToArray()))
            .ToArray();
        var result = await import.ImportAsync(request.FirstRecordNumber, entries, ct);
        var skipped = result.Skipped.Select(skip => new ImportSkippedRecordResponse(
            skip.RecordNumber, request.Contacts[skip.RecordNumber - request.FirstRecordNumber], skip.Reasons)).ToArray();
        return Ok(new ImportContactsResponse(result.ImportedCount, skipped.Length, skipped));
    }

    /// <summary>Возвращает страницу контактов с адресами каналов.</summary>
    [HttpGet]
    [ProducesResponseType<PageResponse<ContactResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<PageResponse<ContactResponse>>> List(
        [FromQuery, Range(1, int.MaxValue)] int pageNumber = 1,
        [FromQuery, Range(1, 100)] int pageSize = 20,
        [FromQuery] string? channel = null,
        [FromQuery, MaxLength(255)] string? search = null,
        [FromQuery] bool? subscribed = null,
        [FromQuery, Range(1, long.MaxValue)] long? botId = null,
        CancellationToken ct = default)
    {
        if (channel is not null && !ChannelRegistry.Names.Contains(channel, StringComparer.Ordinal))
            throw new ArgumentException($"Неизвестный канал: '{channel}'.", nameof(channel));
        if (botId is not null && subscribed is null)
            throw new ArgumentException("Параметр botId требует параметр subscribed.", nameof(botId));
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var page = await contacts.GetContactsAsync(pageNumber, pageSize, ct, channel, term, subscribed, botId);
        return Ok(page.ToResponse(pageNumber, pageSize, contact => contact.ToContactResponse()));
    }

    /// <summary>Возвращает контакт по идентификатору или 404, если он не найден.</summary>
    [HttpGet("{id}")]
    [ProducesResponseType<ContactResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<ActionResult<ContactResponse>> Get(Guid id, CancellationToken ct)
    {
        var contact = await contacts.GetContactAsync(id, ct);
        return contact is null ? NotFound() : Ok(contact.ToContactResponse());
    }

    /// <summary>Заменяет адреса каналов контакта; возвращает 404, если контакт не найден.</summary>
    [HttpPatch("{id}")]
    [ProducesResponseType<ContactResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable, "application/problem+json")]
    public async Task<ActionResult<ContactResponse>> Replace(Guid id, ReplaceContactAddressesRequest request,
        CancellationToken ct)
    {
        var contact = await contacts.ReplaceAddressesAsync(id, Addresses(request.Channels), ct);
        return contact is null ? NotFound() : Ok(contact.ToContactResponse());
    }

    /// <summary>Преобразует записи каналов в пары канал/адрес; запись null даёт ContactValidationException.</summary>
    private static IEnumerable<(string Channel, string? Address)> Addresses(ContactChannelRequest?[] channels) =>
        channels.Select(channel => channel is null
            ? throw new ContactValidationException("Укажите канал и адрес для каждой записи.")
            : (channel.Channel, (string?)channel.Address)).ToArray();
}
