using System.Collections.Concurrent;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public sealed partial class AccountTokenAndPermissionRedisRepository
{
    private sealed class InMemoryNoRedisStore
    {
        public ConcurrentDictionary<string, AccountPermissionExceptionCacheState> PermissionStates { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, EdgeAuthPermissionOverrideRModel> PermissionOverrides { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, long> AccountVersions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, byte> DisabledAccounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> RevokedTokens { get; } =
            new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, DateTime> ConsumedRefreshTokens { get; } =
            new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, (int Count, DateTime WindowExpiryUtc)> FailedLoginAttempts { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> LockedOutAccounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ConcurrentDictionary<string, ActiveAccountSessionEntry>> ActiveSessions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public long CatalogVersion = 1;
        public long SnapshotSequence;
    }
}
