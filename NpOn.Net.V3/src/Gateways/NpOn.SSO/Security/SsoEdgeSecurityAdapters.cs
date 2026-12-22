using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.EdgeSync;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using NpOn.Hosting.AspNetCore.Health;

namespace Controllers.NpOn.SSO.Security;

/// <summary>
/// gRPC <see cref="IEdgeAuthSnapshotClient"/> delegating cold-start snapshot hydration
/// to <see cref="IAuthenticationService.GetEdgeAuthSnapshotAsync"/> in <c>NpOn.AccountService</c>.
/// </summary>
public sealed class GrpcEdgeAuthSnapshotClient(
    IServiceScopeFactory scopeFactory,
    ILogger<GrpcEdgeAuthSnapshotClient> logger) : IEdgeAuthSnapshotClient
{
    public async Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAuthenticationService? authService = scope.ServiceProvider.GetService<IAuthenticationService>();
        if (authService is null)
        {
            logger.LogWarning("IAuthenticationService is not registered; Edge auth snapshot sync skipped.");
            return null;
        }

        var request = new EdgeAuthSnapshotRequest
        {
            KnownCatalogVersion = knownCatalogVersion is > 0 ? knownCatalogVersion : null
        };

        CommonResponse<EdgeAuthSnapshotRModel> response =
            await authService.GetEdgeAuthSnapshotAsync(request).ConfigureAwait(false);
        if (!response.Status || response.Data is null)
        {
            logger.LogWarning(
                "GetEdgeAuthSnapshotAsync failed (Status={Status}, Errors={Errors}).",
                response.Status,
                string.Join(", ", response.ErrorMessages ?? []));
            return null;
        }

        EdgeAuthSnapshotRModel source = response.Data;
        return new EdgeAuthSnapshotModel
        {
            RevokedTokens = source.RevokedTokens
                .Select(static x => new RevokedTokenSnapshotItem
                {
                    SessionOrJwtId = x.SessionOrJwtId,
                    ExpiresUtc = EnsureUtc(x.ExpiresUtc)
                })
                .ToList(),
            DisabledAccountIds = [.. source.DisabledAccountIds],
            CatalogVersion = source.CatalogVersion,
            PermissionOverrides = source.PermissionOverrides
                .Select(static x => new AccountPermissionSnapshotItem
                {
                    AccountId = x.AccountId,
                    PermissionVersion = x.PermissionVersion,
                    Overrides = new Dictionary<string, bool>(x.Overrides, StringComparer.OrdinalIgnoreCase)
                })
                .ToList(),
            GeneratedUtc = EnsureUtc(source.GeneratedUtc),
            SnapshotSequence = source.SnapshotSequence
        };
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
}

/// <summary>
/// gRPC <see cref="IPermissionCatalogSyncTransport"/> delivering <c>NpOn.SSO</c>'s own gateway route
/// catalog batch via <see cref="IAccountPermissionService.SyncPermissionWithController"/>.
/// </summary>
public sealed class GrpcPermissionCatalogSyncTransport(
    IServiceScopeFactory scopeFactory,
    ILogger<GrpcPermissionCatalogSyncTransport> logger) : IPermissionCatalogSyncTransport
{
    public async Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();

        if (batch.Entries.Count == 0)
            return true;

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAccountPermissionService? permissionService = scope.ServiceProvider.GetService<IAccountPermissionService>();
        if (permissionService is null)
        {
            logger.LogWarning("IAccountPermissionService is not registered; SSO permission catalog sync deferred.");
            return false;
        }

        AccountPermissionControllerAddOrChangeCommand[] commands = batch.Entries
            .Select(e => new AccountPermissionControllerAddOrChangeCommand
            {
                HostCode = string.IsNullOrWhiteSpace(e.HostCode) ? batch.HostCode : e.HostCode,
                VersionId = e.VersionId == Guid.Empty ? batch.VersionId : e.VersionId,
                ControllerName = e.Code,
                Permission = (EPermission)e.Permission,
                RequiredPermission = e.RequiredPermission != 0 ? (EPermission)e.RequiredPermission : null,
                Description = e.Description
            })
            .ToArray();

        CommonResponse<bool> response = await permissionService
            .SyncPermissionWithController(commands)
            .ConfigureAwait(false);

        return response.Status && response.Data;
    }
}

/// <summary>
/// Readiness check for <c>NpOn.SSO</c> ensuring L1 revocation hydration, fresh snapshot window,
/// non-exceeded capacity, and at least one loaded JWKS signing key.
/// </summary>
public sealed class SsoEdgeReadinessCheck(
    ITokenRevocationCache revocationCache,
    IJwksKeyProvider jwksKeyProvider,
    IOptionsMonitor<EdgeSecurityOptions> securityOptions) : IReadinessCheck
{
    public string Name => "SsoEdgeAuth";

    public async ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!revocationCache.IsHydrated)
            return ReadinessCheckResult.Unready(Name, "L1 Edge auth snapshot is not yet hydrated.");

        if (revocationCache.IsCapacityExceeded)
            return ReadinessCheckResult.Unready(Name, "L1 revocation cache hard ceiling exceeded.");

        EdgeSecurityOptions opts = securityOptions.CurrentValue;
        if (opts.FailClosedOnStoreOutage)
        {
            DateTimeOffset? lastSynced = revocationCache.LastSyncedUtc;
            if (!lastSynced.HasValue ||
                (DateTimeOffset.UtcNow - lastSynced.Value).TotalSeconds > Math.Max(1, opts.MaxStaleWindowSeconds))
            {
                return ReadinessCheckResult.Unready(Name, "L1 Edge auth snapshot exceeds MaxStaleWindowSeconds.");
            }
        }

        if (!jwksKeyProvider.HasCachedSigningKeys)
        {
            var keys = await jwksKeyProvider.GetSigningKeysAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (keys.Count == 0)
                return ReadinessCheckResult.Unready(Name, "No JWKS public signing keys loaded.");
        }

        return ReadinessCheckResult.Ready(Name, "JwksReady=true");
    }
}
