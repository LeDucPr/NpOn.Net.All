using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using Microsoft.Extensions.Options;
using NpOn.Data.Redis;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public sealed record AccountTokenCacheOptions
{
    public const string SectionName = "JwtIssuer";

    [Range(1, 525_600)]
    public int AccessTokenExpiresMinutes { get; set; } = 60;

    [Range(1, 525_600)]
    public int RefreshTokenExpiresMinutes { get; set; } = 10_080;
}

public sealed record ActiveAccountSessionEntry
{
    public ActiveAccountSessionEntry()
    {
    }

    public string SessionId { get; set; } = string.Empty;
    public string? JwtId { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

public interface IAccountTokenAndPermissionRedisRepository
{
    Task<bool> AddCachingPermissionException(
        string accountId,
        AccountPermissionExceptionRModel[]? accountPermissions);

    Task<string[]?> GetCachingPermissionException(string accountId);

    Task<bool> SetAccountPermissionState(string accountId, AccountPermissionExceptionCacheState state);

    Task<AccountPermissionExceptionCacheState?> GetAccountPermissionState(string accountId);

    Task<long> GetPermissionCatalogVersion();

    Task<long> BumpPermissionCatalogVersion();

    Task<long> AdvancePermissionCatalogVersionAsync(
        long minimumVersion,
        CancellationToken cancellationToken = default);

    Task<long> GetAccountPermissionVersionAsync(string accountId);

    Task<long> BumpAccountPermissionVersionAsync(string accountId);

    Task<long> AdvanceAccountPermissionVersionAsync(
        string accountId,
        long minimumVersion,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteCachingPermissionExceptionsByAccountId(string accountId);

    Task<bool> DeleteCachingPermissionExceptionsByAccountIds(string[] accountIds);

    Task<bool> MarkSessionRevoked(string sessionId, DateTime? expiresUtc = null);

    Task<bool> MarkJwtRevoked(string jwtId, DateTime? expiresUtc = null);

    Task<bool> IsSessionRevoked(string sessionId);

    Task<bool> TryClaimRefreshTokenRotationAsync(string refreshToken, DateTime expiresUtc);

    Task<bool> IsAccountLockedOutAsync(string accountKey);

    Task<bool> RecordFailedLoginAttemptAsync(
        string accountKey,
        int maxAttempts = 5,
        int windowMinutes = 15,
        int lockoutMinutes = 15);

    Task ClearFailedLoginAttemptsAsync(string accountKey);

    Task MarkAccountDisabled(string accountId, bool isDisabled);

    Task TrackActiveSessionAsync(string accountId, string sessionId, string? jwtId, DateTime expiresUtc);

    Task<IReadOnlyList<ActiveAccountSessionEntry>> GetActiveSessionsAsync(string accountId);

    Task RemoveActiveSessionAsync(string accountId, string sessionId);

    Task ClearActiveSessionsAsync(string accountId);

    Task<bool> IsSnapshotHydratedAsync(CancellationToken cancellationToken = default);

    Task<bool> IsRedisReachableAsync(CancellationToken cancellationToken = default);

    Task<bool> BackfillEdgeAuthSnapshotAsync(
        IReadOnlyList<string> disabledAccountIds,
        IReadOnlyList<EdgeAuthPermissionOverrideRModel> overrides,
        CancellationToken cancellationToken = default);

    Task<long> NextSnapshotSequenceAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetOverrideAccountIdsAsync(CancellationToken cancellationToken = default);

    Task<EdgeAuthSnapshotRModel> BuildEdgeAuthSnapshotAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Redis/Dragonfly backing store for AccountService session revocations, active sessions,
/// permission state caches, version counters, and Edge auth snapshots.
/// Intentionally lock-free (no Redis distributed locks; durability and concurrency are enforced
/// inside PostgreSQL Saga ACID transactions).
/// </summary>
public sealed partial class AccountTokenAndPermissionRedisRepository : IAccountTokenAndPermissionRedisRepository
{
    private static readonly TimeSpan PersistentMetaTtl = TimeSpan.FromDays(3650);

    private readonly IRedisFactoryWrapper? _redisFactory;
    private readonly int _expirePermissionCacheMinutes;
    private long _lastKnownCatalogVersion = 1;

    // Used ONLY when _redisFactory is null (unit tests running without Redis/Dragonfly).
    private readonly InMemoryNoRedisStore _noRedisStore = new();

    public AccountTokenAndPermissionRedisRepository(
        IRedisFactoryWrapper? redisFactory = null,
        IOptions<AccountTokenCacheOptions>? cacheOptions = null)
    {
        _redisFactory = redisFactory;
        AccountTokenCacheOptions opts = cacheOptions?.Value ?? new AccountTokenCacheOptions();
        int baseMinutes = Math.Max(opts.RefreshTokenExpiresMinutes, opts.AccessTokenExpiresMinutes);
        _expirePermissionCacheMinutes = baseMinutes > 1 ? baseMinutes + 1 : 480;
    }

    private static EdgeAuthPermissionOverrideRModel ToOverrideSnapshot(
        string accountId,
        AccountPermissionExceptionCacheState state)
    {
        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (AccountPermissionExceptionCacheItem item in state.Exceptions)
        {
            if (!string.IsNullOrWhiteSpace(item.ControllerCode))
            {
                overrides[item.ControllerCode] = item.AccessPermission == EPermissionAccessController.Enable;
            }
        }

        return new EdgeAuthPermissionOverrideRModel
        {
            AccountId = accountId,
            PermissionVersion = Math.Max(state.CatalogVersion, state.PermissionVersion),
            Overrides = overrides
        };
    }

    private void UpdateLastKnownCatalogVersion(long candidate)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _lastKnownCatalogVersion);
            if (candidate <= current)
                break;
        } while (Interlocked.CompareExchange(ref _lastKnownCatalogVersion, candidate, current) != current);
    }

    private static bool IsRedisNullResult(INpOnWrapperResult? res) =>
        res is { Status: false } &&
        (string.Equals(res.ErrorMessage, EDbError.RedisValueIsNull.GetDisplayName(), StringComparison.OrdinalIgnoreCase) ||
         string.Equals(res.ErrorMessage, EDbError.RedisValueIsNull.ToString(), StringComparison.OrdinalIgnoreCase) ||
         (res.ErrorMessage?.Contains("RedisValueIsNull", StringComparison.OrdinalIgnoreCase) ?? false));

    private static DateTime NormalizeUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value.ToUniversalTime()
        };
    }
}
