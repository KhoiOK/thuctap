using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace UserManagement.Api.Controllers;

/// <summary>
/// Health-check controller. It is the ONE controller that stays reachable without a
/// token, so a monitoring system can check the service without holding a credential.
///
/// <para>
/// The deployment platform should use <c>/health/ready</c> instead: it also verifies
/// MongoDB and the REQUIRED indexes (see <c>Program.cs</c>).
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Produces("application/json")]
[AllowAnonymous]
public class HealthController : AppControllerBase
{
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Get() => Ok(new
    {
        status = "ok",
        service = "UserManagement.Api",
        version = "v1",
        utcNow = DateTime.UtcNow
    });
}
