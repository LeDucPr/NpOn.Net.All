using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore;
using NpOn.LocalQueryCatalog;
using NpOn.Security.EdgeSync;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using NpOn.Hosting.AspNetCore.Health;

namespace MicroServices.Account.Service.NpOn.AccountService.Security;

internal static class AccountEdgeSnapshotMapper
{
    public static EdgeAuthSnapshotModel ToPlatformModel(EdgeAuthSnapshotRModel source)
    {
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

    public static AccountPermissionControllerAddOrChangeCommand[] ToControllerCommands(
        PermissionCatalogSyncBatch batch)
    {
        return batch.Entries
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
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
}

/// <summary>
/// In-process <see cref="IEdgeAuthSnapshotClient"/> for <c>AccountService</c>,
/// hydrating L1 <see cref="ITokenRevocationCache"/>, <see cref="IEdgePermissionEvaluator"/>,
/// and <see cref="IJwksKeyProvider"/> directly from <see cref="IAccountAuthSnapshotStore"/>
/// and <see cref="AsymmetricJwtTokenIssuer"/> without self-HTTP loopback calls.
/// </summary>
public sealed class InProcessAccountEdgeAuthSnapshotClient(
    IServiceScopeFactory scopeFactory,
    AsymmetricJwtTokenIssuer jwtIssuer,
    IJwksKeyProvider jwksKeyProvider) : IEdgeAuthSnapshotClient
{
    public async Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default)
    {
        _ = knownCatalogVersion;
        jwksKeyProvider.UpdateKeys(jwtIssuer.GetPublicSigningKeys());

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAccountAuthSnapshotStore snapshotStore = scope.ServiceProvider.GetRequiredService<IAccountAuthSnapshotStore>();
        EdgeAuthSnapshotRModel snapshot = await snapshotStore.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return AccountEdgeSnapshotMapper.ToPlatformModel(snapshot);
    }
}

/// <summary>
/// In-process <see cref="IPermissionCatalogSyncTransport"/> invoking <see cref="IAccountPermissionService"/>
/// directly inside <c>AccountService</c>.
/// </summary>
public sealed class InProcessPermissionCatalogSyncTransport(
    IServiceScopeFactory scopeFactory) : IPermissionCatalogSyncTransport
{
    public async Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Entries.Count == 0)
            return true;

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAccountPermissionService permissionService =
            scope.ServiceProvider.GetRequiredService<IAccountPermissionService>();

        AccountPermissionControllerAddOrChangeCommand[] commands =
            AccountEdgeSnapshotMapper.ToControllerCommands(batch);

        CommonResponse<bool> res = await permissionService
            .SyncPermissionWithController(commands)
            .ConfigureAwait(false);

        return res.Status && res.Data;
    }
}

/// <summary>
/// Readiness check verifying that <see cref="ILocalQueryCatalogClient"/> loaded its queries,
/// startup PostgreSQL schema bootstrap (if enabled) succeeded, AND local Edge auth state
/// (<see cref="ITokenRevocationCache"/> + <see cref="IJwksKeyProvider"/>) is hydrated and fresh.
/// </summary>
public sealed class AccountServiceReadinessCheck(
    ILocalQueryCatalogClient catalogClient,
    AccountSchemaBootstrapState bootstrapState,
    ITokenRevocationCache revocationCache,
    IJwksKeyProvider jwksKeyProvider,
    IOptionsMonitor<EdgeSecurityOptions> securityOptions) : IReadinessCheck
{
    public string Name => "AccountService";

    public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (catalogClient.Count <= 0)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(Name, "LocalQueryCatalog is empty."));

        if (!bootstrapState.IsReady)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(
                Name,
                bootstrapState.LastError ?? "PostgreSQL schema bootstrap has not completed."));

        if (!revocationCache.IsHydrated)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(
                Name,
                "L1 Edge auth revocation cache is not yet hydrated."));

        if (revocationCache.IsCapacityExceeded)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(
                Name,
                "L1 Edge auth revocation cache hard ceiling exceeded."));

        EdgeSecurityOptions opts = securityOptions.CurrentValue;
        if (opts.FailClosedOnStoreOutage)
        {
            DateTimeOffset? lastSynced = revocationCache.LastSyncedUtc;
            if (!lastSynced.HasValue ||
                (DateTimeOffset.UtcNow - lastSynced.Value).TotalSeconds > Math.Max(1, opts.MaxStaleWindowSeconds))
            {
                return ValueTask.FromResult(ReadinessCheckResult.Unready(
                    Name,
                    "L1 Edge auth snapshot exceeds MaxStaleWindowSeconds."));
            }
        }

        if (!jwksKeyProvider.HasCachedSigningKeys)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(
                Name,
                "No JWKS signing keys are cached."));

        return ValueTask.FromResult(ReadinessCheckResult.Ready(
            Name,
            $"CatalogQueries={catalogClient.Count}, AuthHydrated=true"));
    }
}
