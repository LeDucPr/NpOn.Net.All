using Common.Extensions.NpOn.CommonInternalCache;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using NpOn.Security.Jwt.Services;
using NpOn.Hosting.AspNetCore.Controllers;

namespace Controllers.NpOn.SSO.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[EnableCors(Constant.CorsPolicy)]
[Produces("application/json")]
[Route("api/[controller]/[action]")]
[Route("api/v1/[controller]/[action]")]
[Route("v1/[controller]/[action]")]
public class BaseSsoController(
    ILogger<BaseSsoController> logger,
    ContextService contextService) : CommonController(logger, contextService)
{
}
