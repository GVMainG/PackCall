using Microsoft.AspNetCore.Mvc;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Api.Controllers;

/// <summary>Показывает настроенное окружение хоста API.</summary>
[ApiController]
[Route("api/environment")]
public sealed class EnvironmentController(IConfiguration configuration) : ControllerBase
{
    /// <summary>Возвращает окружение test или prod; без настроенного значения — unknown.</summary>
    [HttpGet]
    [ProducesResponseType<EnvironmentResponse>(StatusCodes.Status200OK)]
    public ActionResult<EnvironmentResponse> Get()
    {
        var name = PackCallConfiguration.TryParse(configuration["PACKCALL_ENVIRONMENT"], out var environment)
            ? PackCallConfiguration.Name(environment)
            : "unknown";
        return Ok(new EnvironmentResponse(name));
    }
}

/// <summary>Окружение хоста API.</summary>
public sealed record EnvironmentResponse(string Environment);
