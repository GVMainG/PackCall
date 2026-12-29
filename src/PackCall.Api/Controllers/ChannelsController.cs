using Microsoft.AspNetCore.Mvc;
using PackCall.Core.Channels;

namespace PackCall.Api.Controllers;

/// <summary>Предоставляет HTTP-эндпоинт со списком каналов, поддерживаемых моделью PackCall.</summary>
[ApiController]
[Route("api/channels")]
public sealed class ChannelsController : ControllerBase
{
    /// <summary>Возвращает каналы, поддерживаемые моделью PackCall.</summary>
    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType<IReadOnlyList<string>>(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<string>> GetChannels() => Ok(ChannelRegistry.Names);
}
