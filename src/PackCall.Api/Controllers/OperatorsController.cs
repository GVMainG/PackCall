using Microsoft.AspNetCore.Mvc;
using PackCall.Api.Models;
using PackCall.Core.Sending;

namespace PackCall.Api.Controllers;

/// <summary>Предоставляет HTTP-эндпоинт со списком включённых операторов из каталога модулей.</summary>
[ApiController]
[Route("api/operators")]
public sealed class OperatorsController(IOperatorCatalog catalog) : ControllerBase
{
    /// <summary>Возвращает включённые пары канал/имя оператора из каталога модулей.</summary>
    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType<IReadOnlyList<OperatorResponse>>(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<OperatorResponse>> GetOperators() =>
        Ok(catalog.Routes.Where(route => route.Enabled)
            .Select(route => new OperatorResponse(route.Channel, route.Name) { Broadcast = route.Broadcast }).ToArray());
}
