using System.Security.Claims;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonMode;
using Controllers.NpOn.SSO.InterfaceGrpcControllers;
using Controllers.NpOn.SSO.Mappings.Account;
using Controllers.NpOn.SSO.OutputModels;
using Controllers.NpOn.SSO.Requests;
using Controllers.NpOn.SSO.Validators;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace Controllers.NpOn.SSO.Controllers;

public sealed class AccountController(
    ILogger<AccountController> logger,
    ContextService contextService,
    IAuthenticationService authenticationService,
    IAccountPermissionService accountPermissionService,
    ITokenRevocationCache revocationCache,
    IOptions<EdgeSecurityOptions> edgeSecurityOptions
) : BaseSsoController(logger, contextService), IAccountGrpcController
{
    private readonly ContextService _contextService = contextService;

    [AllowAnonymous]
    [EnableRateLimiting(CommonProgram.RateLimitPolicyAuthStrict)]
    [HttpPost]
    public async Task<CommonApiResponse<object>> Signup([FromBody] AccountSignupRequest request)
    {
        return await ProcessRequest<object>(async response =>
        {
            var validator = AccountSignupRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            string? signupIp = _contextService.GetIp();
            var command = new AccountSignupCommand
            {
                AuthType = request.AuthType,
                ClientId = _contextService.ClientId,
                Email = request.Email.AsEmptyString(),
                PhoneNumber = request.PhoneNumber.AsEmptyString(),
                UserName = request.UserName.AsEmptyString(),
                Password = request.Password.AsEmptyString(),
                LoginType = ELoginType.Default,
                FullName = request.FullName.AsEmptyString(),
                SignupIp = string.IsNullOrEmpty(signupIp) ? null : signupIp,
                DeviceSignupInfo = request.DeviceInfo,
                AuthenApplicationId = request.AppId,
                AvatarUrl = request.AvatarUrl
            };

            var signupResponse = await authenticationService.Signup(command).ConfigureAwait(false);
            if (!signupResponse.Status)
            {
                string errMessages = signupResponse.ErrorMessages.AsArrayJoin();
                response.SetFail(!string.IsNullOrWhiteSpace(errMessages) ? errMessages : "Signup fail");
                return;
            }

            response.Data = new
            {
                Model = signupResponse.Data?.ToModel()
            };
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountStatusChange, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    [HttpPost]
    public async Task<CommonApiResponse<string>> ChangeAccountStatus([FromBody] AccountChangeStatusRequest request)
    {
        return await ProcessRequest<string>(async response =>
        {
            var statusResponse = await authenticationService.ChangeAccountStatus(
                new AccountSetStatusCommand
                {
                    AccountId = request.AccountId,
                    AccountStatus = request.AccountStatus
                }).ConfigureAwait(false);

            if (!statusResponse.Status)
            {
                string errMessages = statusResponse.ErrorMessages.AsArrayJoin();
                response.SetFail(!string.IsNullOrWhiteSpace(errMessages) ? errMessages : "Change Account Status fail");
                return;
            }

            response.Data = "Change Account Status successful";
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountPasswordChange, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    [HttpPost]
    public async Task<CommonApiResponse<object>> ChangePassword([FromBody] ChangeAccountPasswordRequest request)
    {
        return await ProcessRequest<object>(async response =>
        {
            var validator = ChangeAccountPasswordRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            var changeResponse = await authenticationService.ChangeAccountPassword(
                new AccountChangePasswordCommand
                {
                    AccountId = request.AccountId,
                    NewPassword = request.NewPassword.AsEmptyString()
                }).ConfigureAwait(false);

            if (!changeResponse.Status || !changeResponse.Data)
            {
                response.SetFail("Change Account Password fail");
                return;
            }

            response.Data = "Change Account Password successful";
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [AllowAnonymous]
    [EnableRateLimiting(CommonProgram.RateLimitPolicyAuthStrict)]
    [HttpPost]
    public async Task<CommonApiResponse<AccountLoginResponseWrapper>> Login([FromBody] AccountLoginRequest request)
    {
        return await ProcessRequest<AccountLoginResponseWrapper>(async response =>
        {
            var validator = AccountLoginRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            bool isUseMultiDevice = !string.IsNullOrWhiteSpace(request.DeviceInfo) &&
                                    request.AuthType == EAuthentication.WebApp;
            string? ip = _contextService.GetIp();
            var query = new AccountLoginQuery
            {
                ClientId = _contextService.ClientId,
                Password = request.Password.AsEmptyString(),
                AuthType = request.AuthType,
                IsEnableMultiDevice = isUseMultiDevice,
                Email = request.Email,
                PhoneNumber = request.PhoneNumber,
                UserName = request.UserName,
                DeviceLoginInfo = request.DeviceInfo,
                LoginType = request.LoginType ?? ELoginType.Default,
                Ip = string.IsNullOrEmpty(ip) ? null : ip,
                AuthenApplicationId = request.AppId
            };

            var accountLoginResponse = await authenticationService.Login(query).ConfigureAwait(false);
            if (!accountLoginResponse.Status)
            {
                response.SetFail(accountLoginResponse.ErrorMessages);
                return;
            }

            if (accountLoginResponse.Data == null || string.IsNullOrEmpty(accountLoginResponse.Data.Token))
            {
                response.SetFail("Login fail");
                return;
            }

            response.Data = new AccountLoginResponseWrapper
            {
                Model = accountLoginResponse.Data.ToModel()
            };
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [AllowAnonymous]
    [EnableRateLimiting(CommonProgram.RateLimitPolicyAuthStrict)]
    [HttpPost]
    public async Task<CommonApiResponse<object>> RefreshToken([FromBody] AccountRefreshTokenRequest request)
    {
        return await ProcessRequest<object>(async response =>
        {
            string? authorizationHeader = HttpContext?.Request.Headers[HeaderNames.Authorization];
            if (string.IsNullOrEmpty(authorizationHeader) ||
                !authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                if (HttpContext != null)
                    HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                response.SetFail(EErrorCode.Unauthorized);
                return;
            }

            EdgeSecurityOptions opts = edgeSecurityOptions.Value;
            if (revocationCache.IsCapacityExceeded || (opts.FailClosedOnStoreOutage && IsRevocationStoreOutage(opts)))
            {
                if (HttpContext != null)
                    HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                response.SetFail("Edge revocation store is unavailable, stale, or capacity exceeded.");
                return;
            }

            CancellationToken ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            string token = authorizationHeader["Bearer ".Length..].Trim();
            (bool isValid, ClaimsPrincipal? claimsPrincipal) = await _contextService
                .TryValidateTokenIgnoringLifetimeAsync(token, ct)
                .ConfigureAwait(false);

            if (!isValid || claimsPrincipal == null)
            {
                if (HttpContext != null)
                    HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                response.SetFail(EErrorCode.Unauthorized);
                return;
            }

            string? uid = claimsPrincipal.FindFirst(SecurityClaimConstants.SubClaim)?.Value
                          ?? claimsPrincipal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            string? sessionId = claimsPrincipal.FindFirst(SecurityClaimConstants.SessionIdClaim)?.Value;
            string? jti = claimsPrincipal.FindFirst(SecurityClaimConstants.JwtIdClaim)?.Value;

            if (string.IsNullOrWhiteSpace(uid) ||
                string.IsNullOrWhiteSpace(sessionId) ||
                string.IsNullOrWhiteSpace(jti))
            {
                if (HttpContext != null)
                    HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                response.SetFail(EErrorCode.Unauthorized);
                return;
            }

            if (await revocationCache.IsRevokedAsync(sessionId, ct).ConfigureAwait(false) ||
                await revocationCache.IsRevokedAsync(jti, ct).ConfigureAwait(false) ||
                await revocationCache.IsAccountDisabledAsync(uid, ct).ConfigureAwait(false))
            {
                if (HttpContext != null)
                    HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                response.SetFail(EErrorCode.Unauthorized);
                return;
            }

            var validator = AccountRefreshTokenValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            var query = new AccountRefreshTokenQuery
            {
                RefreshToken = request.RefreshToken,
                AuthType = request.AuthType,
                SessionId = sessionId,
                ProcessUId = uid,
                DeviceInfo = request.DeviceInfo,
                LoginType = request.LoginType
            };

            var accountLoginResponse = await authenticationService.RefreshToken(query).ConfigureAwait(false);
            if (!accountLoginResponse.Status)
            {
                response.SetFail(accountLoginResponse.ErrorMessages);
                return;
            }

            if (accountLoginResponse.Data == null || string.IsNullOrEmpty(accountLoginResponse.Data.Token))
            {
                response.SetFail("Login invalid");
                return;
            }

            response.Data = new
            {
                Model = accountLoginResponse.Data.ToModel()
            };
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [HttpPost]
    public async Task<CommonApiResponse<string>> Logout([FromBody] AccountLogoutRequest request)
    {
        _ = request;
        return await ProcessRequest<string>(async response =>
        {
            var query = new AccountLogoutQuery
            {
                SessionId = _contextService.GetSessionKey().AsDefaultString(),
                ProcessUId = _contextService.GetAccountIdAsString()
            };

            var logoutResponse = await authenticationService.LogOut(query).ConfigureAwait(false);

            response.Data = logoutResponse.Status ? "Logout successful" : "Logout fail";
            if (!logoutResponse.Status)
            {
                response.SetFail(logoutResponse.ErrorMessages);
                return;
            }

            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountPermissionManage, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired("Add/Change Permission for user (API)", EPermission.SystemAdministrator, EPermission.Administrator)]
    [HttpPost]
    public async Task<CommonApiResponse<string>> ChangePermission(
        [FromBody] AccountPermissionAddOrChangeRequest request)
    {
        return await ProcessRequest<string>(async response =>
        {
            var validator = AccountPermissionRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            var commands = request.Controllers
                .Select(controller => new AccountPermissionExceptionAddOrChangeCommand
                {
                    AccountId = request.AccountId,
                    ControllerCode = controller.ControllerCode,
                    AccessPermission = controller.AccessPermission
                })
                .ToArray();

            var addOrChangePermissionResponse =
                await accountPermissionService.AddOrChangeAccountPermissionException(commands).ConfigureAwait(false);

            response.Data = addOrChangePermissionResponse.Status
                ? "Change Permission successful"
                : "Change Permission fail";
            if (!addOrChangePermissionResponse.Status)
            {
                response.SetFail(addOrChangePermissionResponse.ErrorMessages);
                return;
            }

            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountPermissionManageMany, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    [HttpPost]
    public async Task<CommonApiResponse<string>> ChangePermissionMany(
        [FromBody] AccountPermissionExceptionAddOrChangeManyRequest request)
    {
        return await ProcessRequest<string>(async response =>
        {
            var validator = AccountPermissionExceptionAddOrChangeManyRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            var command = new AccountPermissionExceptionAddOrChangeManyCommand
            {
                AccountIds = request.AccountIds,
                GroupIds = request.GroupIds,
                ControllerComponents = request.Controllers?
                    .Select(c => new AccountPermissionExceptionAddOrChangeManyControllerCodeCommand
                    {
                        ControllerCode = c.ControllerCode,
                        AccessPermission = c.AccessPermission
                    })
                    .ToArray()
            };

            var addOrChangePermissionResponse =
                await accountPermissionService.AddOrChangeManyAccountPermissionException(command).ConfigureAwait(false);

            response.Data = addOrChangePermissionResponse.Status
                ? "Change Permission successful"
                : "Change Permission fail";
            if (!addOrChangePermissionResponse.Status)
            {
                response.SetFail(addOrChangePermissionResponse.ErrorMessages);
                return;
            }

            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    private bool IsRevocationStoreOutage(EdgeSecurityOptions opts)
    {
        if (!revocationCache.IsHydrated)
            return true;

        DateTimeOffset? lastSynced = revocationCache.LastSyncedUtc;
        if (!lastSynced.HasValue)
            return true;

        return (DateTimeOffset.UtcNow - lastSynced.Value).TotalSeconds > Math.Max(1, opts.MaxStaleWindowSeconds);
    }
}
