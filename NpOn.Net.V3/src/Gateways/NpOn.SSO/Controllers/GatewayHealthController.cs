using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Controllers.NpOn.SSO.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/v3/[controller]")]
public sealed class GatewayHealthController : ControllerBase
{
    [HttpGet("ping")]
    public IActionResult Ping() => Ok(new { status = "ok", mode = "stateless-edge-gateway" });
}
