using System.Security.Cryptography;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore.Services;
using NpOn.Security.Jwt.Attributes;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Data.Postgres;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Core authentication and token issuance gRPC service for <c>NpOn.AccountService</c>.
/// Persists <c>acc_srv_account_login</c> and <c>acc_srv_account_login_hist</c> directly
/// within the Account database transaction and publishes cross-service revocation/disablement
/// integration events through the Saga Outbox to <c>npon.edge.auth.invalidation</c>.
/// </summary>
public sealed class AuthenticationService(
    IPostgresFactoryWrapper baseRepository,
    IAuthenticationStorageAdapter authenticationStorageAdapter,
    IAccountPermissionInternalService accountPermissionService,
    IAccountTokenAndPermissionRedisRepository redisRepository,
    AsymmetricJwtTokenIssuer jwtIssuer,
    IOptions<JwtIssuerOptions> jwtOptions,
    ILogger<AuthenticationService> logger,
    ISagaRuntimeAccessor? sagaRuntimeAccessor = null,
    IAccountAuthSnapshotStore? snapshotStore = null
) : CommonService(logger), IAuthenticationService
{
    private readonly IPostgresFactoryWrapper _baseRepository =
        baseRepository ?? throw new ArgumentNullException(nameof(baseRepository));
    private readonly IAuthenticationStorageAdapter _authenticationStorageAdapter =
        authenticationStorageAdapter ?? throw new ArgumentNullException(nameof(authenticationStorageAdapter));
    private readonly IAccountPermissionInternalService _accountPermissionService =
        accountPermissionService ?? throw new ArgumentNullException(nameof(accountPermissionService));
    private readonly IAccountTokenAndPermissionRedisRepository _redisRepository =
        redisRepository ?? throw new ArgumentNullException(nameof(redisRepository));
    private readonly AsymmetricJwtTokenIssuer _jwtIssuer =
        jwtIssuer ?? throw new ArgumentNullException(nameof(jwtIssuer));
    private readonly JwtIssuerOptions _jwtOptions =
        (jwtOptions ?? throw new ArgumentNullException(nameof(jwtOptions))).Value;
    private static readonly string DummyPasswordHash =
        PasswordSecurityMode.HashPassword("npon-dummy-constant-time-guard");
    private static readonly SemaphoreSlim[] RefreshTokenStripes =
        Enumerable.Range(0, 64).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly ISagaRuntimeAccessor? _sagaRuntimeAccessor = sagaRuntimeAccessor;

    private static SemaphoreSlim GetRefreshTokenLock(string refreshToken)
    {
        int hash = StringComparer.Ordinal.GetHashCode(refreshToken) & 0x7FFFFFFF;
        return RefreshTokenStripes[hash % RefreshTokenStripes.Length];
    }

    #region Signup And Account Lifecycle

    [AllowAnonymous]
    public async Task<CommonResponse<AccountLoginRModel>> Signup(AccountSignupCommand command)
    {
        return await CommonProcess<AccountLoginRModel>(async response =>
        {
            List<AccountRModel>? existAccounts =
                await _authenticationStorageAdapter.AccountGetByNumberPhoneOrEmailOrUsername(
                    command.PhoneNumber,
                    command.Email,
                    command.UserName);

            if (existAccounts is { Count: > 0 })
            {
                if (existAccounts.Any(x => x.PhoneNumber == command.PhoneNumber))
                    response.SetFail("NumberPhone is Existed");
                if (existAccounts.Any(x => x.UserName == command.UserName))
                    response.SetFail("UserName is Existed");
                if (existAccounts.Any(x => x.Email == command.Email))
                    response.SetFail("Email is Existed");
                return;
            }

            if (string.IsNullOrWhiteSpace(command.Password))
            {
                response.SetFail("Password is required");
                return;
            }

            string hashedPassword = HashPasswordIfNeeded(command.Password);
            var accountCommand = command with { Password = hashedPassword };
            var account = new Contracts.NpOn.AccountServiceDomain.Domains.Account(accountCommand);

            AccountRModel createdAccount = new()
            {
                Id = account.Id,
                UserName = account.UserName,
                Password = account.Password,
                FullName = account.FullName,
                PhoneNumber = account.PhoneNumber,
                AvatarUrl = account.AvatarUrl,
                Permission = account.Permission,
                Email = account.Email,
                CreatedAt = account.CreatedAt,
                UpdatedAt = account.UpdatedAt,
                Status = account.Status
            };

            long catalogVersion = await _redisRepository.GetPermissionCatalogVersion();
            (AccountLoginRModel loginRModel, string jwtId, DateTime expiresUtc) =
                IssueLoginSession(createdAccount, command.AuthType, ELoginType.Default, catalogVersion);
            var loginDomain = new AccountLogin(loginRModel);
            var loginHist = new AccountLoginHist(loginDomain);

            var sagaCommit = await _baseRepository
                .WithSaga(account.Id, _sagaRuntimeAccessor)
                .Merge([account], isUseDefaultWhenNull: false)
                .Add([loginDomain])
                .Add([loginHist])
                .CommitAsync(response, "Add new Account fail");

            if (!sagaCommit.Succeeded)
            {
                return;
            }

            await _redisRepository.TrackActiveSessionAsync(
                account.Id.ToString("D"),
                loginRModel.SessionId,
                jwtId,
                expiresUtc);
            await _accountPermissionService.HealAndRefreshPermissionState(account.Id.ToString("D"));

            response.Data = loginRModel;
            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountStatusChange, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    public async Task<CommonResponse<bool>> ChangeAccountStatus(AccountSetStatusCommand command)
    {
        return await CommonProcess<bool>(async response =>
        {
            string accountIdAsString = command.AccountId.AsDefaultString();
            AccountRModel? existingAccount =
                await _authenticationStorageAdapter.AccountGetById(accountIdAsString);
            if (existingAccount == null)
            {
                response.SetFail("Account not found");
                response.Data = false;
                return;
            }

            if (existingAccount.Status == command.AccountStatus)
            {
                response.Data = true;
                response.SetSuccess();
                return;
            }

            var accountToUpdate = new Contracts.NpOn.AccountServiceDomain.Domains.Account(existingAccount);
            accountToUpdate.ChangeStatus(command);

            bool isDisabled = command.AccountStatus != EAccountStatus.Active;
            var disabledEvent = new AccountDisabledEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = existingAccount.Id,
                Status = command.AccountStatus,
                IsDisabled = isDisabled,
                OccurredUtc = DateTime.UtcNow
            };

            var sagaCommit = await _baseRepository
                .WithSaga(existingAccount.Id, _sagaRuntimeAccessor)
                .Update([accountToUpdate])
                .PublishOutboxEvent(
                    nameof(AccountDisabledEvent),
                    accountIdAsString,
                    disabledEvent,
                    preVersion: 0,
                    postVersion: 1)
                .CommitAsync(response, $"Account Change Status {command.AccountStatus.AsDefaultString()} fail");

            if (!sagaCommit.Succeeded)
            {
                response.Data = false;
                return;
            }

            await _redisRepository.MarkAccountDisabled(accountIdAsString, isDisabled);
            await _accountPermissionService.HealAndRefreshPermissionState(accountIdAsString);

            response.Data = true;
            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountPasswordChange, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    public async Task<CommonResponse<bool>> ChangeAccountPassword(AccountChangePasswordCommand command)
    {
        return await CommonProcess<bool>(async response =>
        {
            string accountIdAsString = command.AccountId.AsDefaultString();
            AccountRModel? existingAccount =
                await _authenticationStorageAdapter.AccountGetById(accountIdAsString);
            if (existingAccount == null)
            {
                response.SetFail("Account not found");
                response.Data = false;
                return;
            }

            if (string.IsNullOrWhiteSpace(command.NewPassword))
            {
                response.SetFail("NewPassword is required");
                response.Data = false;
                return;
            }

            string hashedPassword = HashPasswordIfNeeded(command.NewPassword);
            var updateCommand = command with { NewPassword = hashedPassword };

            var accountToUpdate = new Contracts.NpOn.AccountServiceDomain.Domains.Account(existingAccount);
            accountToUpdate.ChangeNewPassword(updateCommand);

            IReadOnlyList<ActiveAccountSessionEntry> activeSessions =
                await _redisRepository.GetActiveSessionsAsync(accountIdAsString);

            DateTime nowUtc = DateTime.UtcNow;
            DateTime fallbackExpiryUtc = nowUtc.AddMinutes(Math.Max(1, _jwtOptions.AccessTokenExpiresMinutes));
            var sagaBuilder = _baseRepository
                .WithSaga(existingAccount.Id, _sagaRuntimeAccessor)
                .Update([accountToUpdate]);

            if (activeSessions.Count > 0)
            {
                foreach (ActiveAccountSessionEntry activeSession in activeSessions)
                {
                    var sessionRevokedEvent = new SessionRevokedEvent
                    {
                        EventId = IndexerMode.CreateGuidV7(),
                        AccountId = existingAccount.Id,
                        SessionId = activeSession.SessionId,
                        JwtId = activeSession.JwtId,
                        ExpiresUtc = activeSession.ExpiresUtc,
                        Reason = "PasswordChanged",
                        OccurredUtc = nowUtc
                    };
                    sagaBuilder.PublishOutboxEvent(
                        nameof(SessionRevokedEvent),
                        activeSession.SessionId,
                        sessionRevokedEvent,
                        preVersion: 0,
                        postVersion: 1);
                }
            }

            var sagaCommit = await sagaBuilder
                .CommitAsync(response, "Account Change Password fail");

            if (!sagaCommit.Succeeded)
            {
                response.Data = false;
                return;
            }

            if (activeSessions.Count == 0)
            {
                await _redisRepository.BumpAccountPermissionVersionAsync(accountIdAsString);
            }

            foreach (ActiveAccountSessionEntry activeSession in activeSessions)
            {
                if (!await _redisRepository.MarkSessionRevoked(activeSession.SessionId, activeSession.ExpiresUtc))
                    logger.LogWarning("Failed to mark session revoked in Redis for account {AccountId}", accountIdAsString);
                if (!string.IsNullOrWhiteSpace(activeSession.JwtId) &&
                    !await _redisRepository.MarkJwtRevoked(activeSession.JwtId, activeSession.ExpiresUtc))
                    logger.LogWarning("Failed to mark JWT revoked in Redis for account {AccountId}", accountIdAsString);
            }

            await _redisRepository.ClearActiveSessionsAsync(accountIdAsString);
            await _accountPermissionService.HealAndRefreshPermissionState(accountIdAsString);

            response.Data = true;
            response.SetSuccess();
        });
    }

    #endregion Signup And Account Lifecycle

    #region Login / Refresh / Logout / Snapshot

    [AllowAnonymous]
    public async Task<CommonResponse<AccountLoginRModel>> Login(AccountLoginQuery query)
    {
        return await CommonProcess<AccountLoginRModel>(async response =>
        {
            string phoneNumber = query.PhoneNumber.AsDefaultString();
            string email = query.Email.AsDefaultString();
            string userName = query.UserName.AsDefaultString();
            string inputPassword = query.Password.AsDefaultString();

            string lockoutKey = (!string.IsNullOrWhiteSpace(userName) ? userName
                : !string.IsNullOrWhiteSpace(email) ? email
                : phoneNumber).Trim().ToLowerInvariant();

            if (!string.IsNullOrWhiteSpace(lockoutKey) &&
                await _redisRepository.IsAccountLockedOutAsync(lockoutKey))
            {
                response.SetFail("Account temporarily locked due to too many failed login attempts");
                return;
            }

            List<AccountRModel>? matchedAccounts =
                await _authenticationStorageAdapter.AccountGetByNumberPhoneOrEmailOrUsername(
                    phoneNumber, email, userName);

            AccountRModel? accountRModel = matchedAccounts?.FirstOrDefault(a =>
                (!string.IsNullOrWhiteSpace(userName) && string.Equals(a.UserName, userName, StringComparison.Ordinal)) ||
                (!string.IsNullOrWhiteSpace(email) && string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(phoneNumber) && string.Equals(a.PhoneNumber, phoneNumber, StringComparison.Ordinal)));

            // Constant-time guard: always execute password verification even when account is missing.
            string hashToVerify = accountRModel?.Password ?? DummyPasswordHash;
            bool passwordMatches = PasswordSecurityMode.VerifyPassword(
                inputPassword, hashToVerify, ContextServiceCode.DefaultSaltPassword);

            if (accountRModel == null ||
                accountRModel.Status != EAccountStatus.Active ||
                !passwordMatches)
            {
                if (!string.IsNullOrWhiteSpace(lockoutKey))
                    await _redisRepository.RecordFailedLoginAttemptAsync(lockoutKey);
                response.SetFail("Account not found");
                return;
            }

            if (!string.IsNullOrWhiteSpace(lockoutKey))
                await _redisRepository.ClearFailedLoginAttemptsAsync(lockoutKey);

            string accountIdStr = accountRModel.Id.ToString("D");
            IReadOnlyList<ActiveAccountSessionEntry> existingSessions = query.IsEnableMultiDevice
                ? []
                : await _redisRepository.GetActiveSessionsAsync(accountIdStr);

            long catalogVersion = await _redisRepository.GetPermissionCatalogVersion();
            var healedPermission = await _accountPermissionService.HealAndRefreshPermissionState(accountIdStr);
            long accountVersion = await _redisRepository.GetAccountPermissionVersionAsync(accountIdStr);
            long permissionVersion = Math.Max(
                catalogVersion,
                Math.Max(healedPermission.Data?.PermissionVersion ?? 0L, accountVersion));

            (AccountLoginRModel loginRModel, string jwtId, DateTime expiresUtc) = IssueLoginSession(
                accountRModel,
                query.AuthType,
                ELoginType.Default,
                permissionVersion);

            var loginDomain = new AccountLogin(loginRModel);
            var loginHist = new AccountLoginHist(loginDomain);

            var sagaBuilder = _baseRepository.WithSaga(accountRModel.Id, _sagaRuntimeAccessor);

            if (PasswordSecurityMode.NeedsRehash(accountRModel.Password))
            {
                var upgradedAccount = new Contracts.NpOn.AccountServiceDomain.Domains.Account(accountRModel);
                upgradedAccount.UpgradePasswordHash(PasswordSecurityMode.HashPassword(inputPassword));
                sagaBuilder.Update([upgradedAccount]);
            }

            DateTime nowUtc = DateTime.UtcNow;
            foreach (ActiveAccountSessionEntry priorSession in existingSessions)
            {
                var revokedEvent = new SessionRevokedEvent
                {
                    EventId = IndexerMode.CreateGuidV7(),
                    AccountId = accountRModel.Id,
                    SessionId = priorSession.SessionId,
                    JwtId = priorSession.JwtId,
                    ExpiresUtc = priorSession.ExpiresUtc,
                    Reason = "SingleDeviceLogin",
                    OccurredUtc = nowUtc
                };
                sagaBuilder.PublishOutboxEvent(
                    nameof(SessionRevokedEvent),
                    priorSession.SessionId,
                    revokedEvent,
                    preVersion: 0,
                    postVersion: 1);
            }

            var loginCommit = await sagaBuilder
                .Add([loginDomain])
                .Add([loginHist])
                .CommitAsync(response, "Account login persistence fail");

            if (!loginCommit.Succeeded)
            {
                return;
            }

            foreach (ActiveAccountSessionEntry priorSession in existingSessions)
            {
                if (!await _redisRepository.MarkSessionRevoked(priorSession.SessionId, priorSession.ExpiresUtc))
                    logger.LogWarning("Failed to revoke prior session in Redis for account {AccountId}", accountIdStr);
                if (!string.IsNullOrWhiteSpace(priorSession.JwtId) &&
                    !await _redisRepository.MarkJwtRevoked(priorSession.JwtId, priorSession.ExpiresUtc))
                    logger.LogWarning("Failed to revoke prior JWT in Redis for account {AccountId}", accountIdStr);
                await _redisRepository.RemoveActiveSessionAsync(accountIdStr, priorSession.SessionId);
            }

            await _redisRepository.TrackActiveSessionAsync(
                accountRModel.Id.ToString("D"),
                loginRModel.SessionId,
                jwtId,
                expiresUtc);

            response.Data = loginRModel;
            response.SetSuccess();
        });
    }

    [AllowAnonymous]
    public async Task<CommonResponse<AccountLoginRModel>> RefreshToken(AccountRefreshTokenQuery query)
    {
        return await CommonProcess<AccountLoginRModel>(async response =>
        {
            if (string.IsNullOrWhiteSpace(query.RefreshToken))
            {
                response.SetFail("RefreshToken not found");
                return;
            }

            SemaphoreSlim refreshLock = GetRefreshTokenLock(query.RefreshToken);
            await refreshLock.WaitAsync();
            try
            {
                List<AccountLoginRModel>? accountInfoObjects =
                    await _authenticationStorageAdapter.AccountLoginInfoGetByRefreshToken(query.RefreshToken);

                if (accountInfoObjects is not { Count: > 0 })
                {
                    response.SetFail("RefreshToken not found");
                    return;
                }

                AccountLoginRModel existingLogin = accountInfoObjects.First();
                string accountId = existingLogin.AccountId.AsDefaultString();

                bool isSessionInactiveOrRevoked =
                    existingLogin.TokenStatus != ETokenStatus.Active ||
                    await _redisRepository.IsSessionRevoked(existingLogin.SessionId);

                if (isSessionInactiveOrRevoked)
                {
                    await RevokeAllActiveSessionsOnReuseAsync(existingLogin.AccountId, accountId, "RefreshTokenReuseDetected", response);
                    response.SetFail("RefreshToken reuse detected");
                    return;
                }

                if (existingLogin.SessionId != query.SessionId)
                {
                    response.SetFail("SessionId does not match");
                    return;
                }

                DateTime nowUtc = DateTime.UtcNow;
                DateTime? effectiveRefreshExpiry = existingLogin.RefreshTokenDate
                    ?? existingLogin.CreatedAt?.AddMinutes(Math.Max(5, _jwtOptions.RefreshTokenExpiresMinutes));
                if (effectiveRefreshExpiry.HasValue && effectiveRefreshExpiry.Value <= nowUtc)
                {
                    response.SetFail("RefreshToken expired");
                    return;
                }

                DateTime claimExpiry = effectiveRefreshExpiry ?? nowUtc.AddMinutes(Math.Max(5, _jwtOptions.RefreshTokenExpiresMinutes));
                bool claimed = await _redisRepository.TryClaimRefreshTokenRotationAsync(query.RefreshToken, claimExpiry);
                if (!claimed)
                {
                    await RevokeAllActiveSessionsOnReuseAsync(existingLogin.AccountId, accountId, "RefreshTokenReuseDetected", response);
                    response.SetFail("RefreshToken reuse detected");
                    return;
                }

                AccountRModel? accountObject =
                    await _authenticationStorageAdapter.AccountGetById(accountId);
                if (accountObject == null || accountObject.Status != EAccountStatus.Active)
                {
                    response.SetFail("Account not found");
                    return;
                }

                long catalogVersion = await _redisRepository.GetPermissionCatalogVersion();
                var healedPermission = await _accountPermissionService.HealAndRefreshPermissionState(accountId);
                long accountVersion = await _redisRepository.GetAccountPermissionVersionAsync(accountId);
                long permissionVersion = Math.Max(
                    catalogVersion,
                    Math.Max(healedPermission.Data?.PermissionVersion ?? 0L, accountVersion));

                var oldLoginDomain = new AccountLogin(existingLogin);
                oldLoginDomain.Logout();

                (AccountLoginRModel newLoginRModel, string newJwtId, DateTime newExpiresUtc) = IssueLoginSession(
                    accountObject,
                    query.AuthType,
                    existingLogin.LoginType,
                    permissionVersion);

                var newLoginDomain = new AccountLogin(newLoginRModel);
                var newLoginHist = new AccountLoginHist(newLoginDomain);

                DateTime oldExpiresUtc = nowUtc.AddMinutes(Math.Max(1, existingLogin.MinuteExpire));
                var revokedEvent = new SessionRevokedEvent
                {
                    EventId = IndexerMode.CreateGuidV7(),
                    AccountId = existingLogin.AccountId,
                    SessionId = existingLogin.SessionId,
                    ExpiresUtc = oldExpiresUtc,
                    Reason = "RefreshTokenRotation",
                    OccurredUtc = nowUtc
                };

                var refreshCommit = await _baseRepository
                    .WithSaga(accountObject.Id, _sagaRuntimeAccessor)
                    .Update([oldLoginDomain])
                    .Add([newLoginDomain])
                    .Add([newLoginHist])
                    .PublishOutboxEvent(
                        nameof(SessionRevokedEvent),
                        existingLogin.SessionId,
                        revokedEvent,
                        preVersion: 1,
                        postVersion: 2)
                    .CommitAsync(response, "RefreshToken persistence fail");

                if (!refreshCommit.Succeeded)
                {
                    return;
                }

                if (!await _redisRepository.MarkSessionRevoked(existingLogin.SessionId, oldExpiresUtc))
                    logger.LogWarning("Failed to mark rotated session revoked in Redis for account {AccountId}", accountId);
                await _redisRepository.RemoveActiveSessionAsync(accountId, existingLogin.SessionId);
                await _redisRepository.TrackActiveSessionAsync(accountId, newLoginRModel.SessionId, newJwtId, newExpiresUtc);

                response.Data = newLoginRModel;
                response.SetSuccess();
            }
            finally
            {
                refreshLock.Release();
            }
        });
    }

    [InterServiceOnly]
    [Obsolete("Deprecated in V3; use Stateless Edge Auth (JWKS + EdgeAuthSnapshot).")]
    public async Task<CommonResponse<AccountLoginRModel>> GetLogonTokenBySessionId(
        AccountGetLogonInfoBySessionIdQuery query)
    {
        return await CommonProcess<AccountLoginRModel>(async response =>
        {
            if (!string.IsNullOrWhiteSpace(query.SessionId) &&
                await _redisRepository.IsSessionRevoked(query.SessionId))
            {
                response.Data = new AccountLoginRModel
                {
                    AccountId = Guid.Empty,
                    UserName = string.Empty,
                    Password = string.Empty,
                    AuthType = EAuthentication.WebApp,
                    LoginType = ELoginType.Default,
                    SessionId = query.SessionId,
                    TokenStatus = ETokenStatus.Inactive
                };
                response.SetSuccess();
                return;
            }

            AccountLoginRModel? accountLoginInfoRModel =
                await _authenticationStorageAdapter.AccountLoginInfoGetBySessionId(query.SessionId);
            if (accountLoginInfoRModel == null)
            {
                response.SetFail("AccountLoginInfo not found");
                return;
            }

            response.Data = accountLoginInfoRModel;
            response.SetSuccess();
        });
    }

    [InterServiceOnly]
    [Obsolete("Deprecated in V3; use Stateless Edge Auth (JWKS + EdgeAuthSnapshot).")]
    public async Task<CommonResponse<bool>> IsValidLogonPermissionExceptionControllers(
        AccountPermissionExceptionCachingCheckValidQuery query)
    {
        return await CommonProcess<bool>(async response =>
        {
            long currentCatalogVersion = await _redisRepository.GetPermissionCatalogVersion();
            AccountPermissionExceptionCacheState? state =
                await _redisRepository.GetAccountPermissionState(query.AccountId);

            if (state == null || state.CatalogVersion != currentCatalogVersion)
            {
                var healed = await _accountPermissionService.HealAndRefreshPermissionState(query.AccountId);
                state = healed.Status ? healed.Data : null;
            }

            if (state == null || !state.IsAccountActive)
            {
                response.Data = false;
                response.SetSuccess();
                return;
            }

            AccountPermissionExceptionCacheItem? matchedException = state.Exceptions.FirstOrDefault(x =>
                string.Equals(x.ControllerCode, query.ControllerCode, StringComparison.OrdinalIgnoreCase));
            if (matchedException != null)
            {
                response.Data = matchedException.AccessPermission == EPermissionAccessController.Enable;
                response.SetSuccess();
                return;
            }

            var controllerResp = await _accountPermissionService.GetPermissionControllerByCode(query.ControllerCode);
            if (controllerResp.Status && controllerResp.Data != null)
            {
                response.Data = AccountPermissionService.HasEffectiveBasePermission(
                    state.BasePermissionMask,
                    controllerResp.Data.Permission,
                    controllerResp.Data.RequiredPermission);
                response.SetSuccess();
                return;
            }

            response.Data = false;
            response.SetSuccess();
        });
    }

    public async Task<CommonResponse<string>> LogOut(AccountLogoutQuery query)
    {
        return await CommonProcess<string>(async response =>
        {
            if (string.IsNullOrWhiteSpace(query.SessionId))
            {
                response.SetFail("Invalid Token");
                return;
            }

            AccountLoginRModel? accountLoginInfo =
                await _authenticationStorageAdapter.AccountLoginInfoGetBySessionId(query.SessionId);
            if (accountLoginInfo == null)
            {
                if (!string.IsNullOrWhiteSpace(query.ProcessUId))
                {
                    await _redisRepository.MarkSessionRevoked(query.SessionId);
                    response.Data = "Logout successful";
                    response.SetSuccess();
                    return;
                }

                response.SetFail("Invalid Token");
                return;
            }

            DateTime expiresUtc = DateTime.UtcNow.AddMinutes(Math.Max(1, accountLoginInfo.MinuteExpire));

            if (accountLoginInfo.TokenStatus == ETokenStatus.Active)
            {
                var domain = new AccountLogin(accountLoginInfo);
                domain.Logout();

                var revokedEvent = new SessionRevokedEvent
                {
                    EventId = IndexerMode.CreateGuidV7(),
                    AccountId = accountLoginInfo.AccountId,
                    SessionId = accountLoginInfo.SessionId,
                    ExpiresUtc = expiresUtc,
                    Reason = "Logout",
                    OccurredUtc = DateTime.UtcNow
                };

                var logoutCommit = await _baseRepository
                    .WithSaga(accountLoginInfo.AccountId, _sagaRuntimeAccessor)
                    .Update([domain])
                    .PublishOutboxEvent(
                        nameof(SessionRevokedEvent),
                        accountLoginInfo.SessionId,
                        revokedEvent,
                        preVersion: 1,
                        postVersion: 2)
                    .CommitAsync(response, "Logout persistence fail");

                if (!logoutCommit.Succeeded)
                {
                    return;
                }
            }

            await _redisRepository.MarkSessionRevoked(accountLoginInfo.SessionId, expiresUtc);
            await _redisRepository.RemoveActiveSessionAsync(
                accountLoginInfo.AccountId.ToString("D"),
                accountLoginInfo.SessionId);

            response.Data = "Logout successful";
            response.SetSuccess();
        });
    }

    [InterServiceOnly]
    public async Task<CommonResponse<EdgeAuthSnapshotRModel>> GetEdgeAuthSnapshotAsync(EdgeAuthSnapshotRequest request)
    {
        return await CommonProcess<EdgeAuthSnapshotRModel>(async response =>
        {
            EdgeAuthSnapshotRModel snapshot = snapshotStore != null
                ? await snapshotStore.GetSnapshotAsync().ConfigureAwait(false)
                : await _redisRepository.BuildEdgeAuthSnapshotAsync().ConfigureAwait(false);
            response.Data = snapshot;
            response.SetSuccess();
        });
    }

    #endregion Login / Refresh / Logout / Snapshot

    #region Private Helpers

    private static string HashPasswordIfNeeded(string? rawPassword)
    {
        if (string.IsNullOrWhiteSpace(rawPassword))
        {
            return string.Empty;
        }

        return rawPassword.StartsWith(PasswordSecurityMode.CurrentFormatPrefix, StringComparison.Ordinal)
            ? rawPassword
            : PasswordSecurityMode.HashPassword(rawPassword);
    }

    private (AccountLoginRModel Model, string JwtId, DateTime ExpiresUtc) IssueLoginSession(
        AccountRModel account,
        EAuthentication authType,
        ELoginType loginType,
        long permissionVersion)
    {
        IssuedJwtToken issued = _jwtIssuer.IssueToken(account, authType, loginType, permissionVersion);
        int minuteExpire = Math.Max(1, _jwtOptions.AccessTokenExpiresMinutes);

        var model = new AccountLoginRModel
        {
            AccountId = account.Id,
            UserName = account.UserName,
            Password = string.Empty,
            FullName = account.FullName,
            PhoneNumber = account.PhoneNumber,
            Email = account.Email,
            AvatarUrl = account.AvatarUrl,
            AuthType = authType,
            LoginType = loginType,
            SessionId = issued.SessionId,
            MinuteExpire = minuteExpire,
            RefreshToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
            RefreshTokenDate = DateTime.UtcNow.AddMinutes(Math.Max(5, _jwtOptions.RefreshTokenExpiresMinutes)),
            Permission = account.Permission,
            TokenStatus = ETokenStatus.Active,
            Token = issued.AccessToken,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        return (model, issued.JwtId, issued.ExpiresUtc);
    }

    private async Task RevokeAllActiveSessionsOnReuseAsync(
        Guid accountId,
        string accountIdStr,
        string reason,
        CommonResponse<AccountLoginRModel> response)
    {
        logger.LogWarning("Refresh token reuse detected for account {AccountId}; revoking all active sessions", accountIdStr);
        IReadOnlyList<ActiveAccountSessionEntry> activeSessions =
            await _redisRepository.GetActiveSessionsAsync(accountIdStr);

        if (activeSessions.Count > 0)
        {
            DateTime nowUtc = DateTime.UtcNow;
            var sagaBuilder = _baseRepository.WithSaga(accountId, _sagaRuntimeAccessor);
            foreach (ActiveAccountSessionEntry session in activeSessions)
            {
                var revokedEvent = new SessionRevokedEvent
                {
                    EventId = IndexerMode.CreateGuidV7(),
                    AccountId = accountId,
                    SessionId = session.SessionId,
                    JwtId = session.JwtId,
                    ExpiresUtc = session.ExpiresUtc,
                    Reason = reason,
                    OccurredUtc = nowUtc
                };
                sagaBuilder.PublishOutboxEvent(
                    nameof(SessionRevokedEvent),
                    session.SessionId,
                    revokedEvent,
                    preVersion: 0,
                    postVersion: 1);
            }

            await sagaBuilder.CommitAsync(response, "RefreshToken reuse revocation fail");

            foreach (ActiveAccountSessionEntry session in activeSessions)
            {
                await _redisRepository.MarkSessionRevoked(session.SessionId, session.ExpiresUtc);
                if (!string.IsNullOrWhiteSpace(session.JwtId))
                    await _redisRepository.MarkJwtRevoked(session.JwtId, session.ExpiresUtc);
            }
        }

        await _redisRepository.ClearActiveSessionsAsync(accountIdStr);
    }

    #endregion Private Helpers
}
