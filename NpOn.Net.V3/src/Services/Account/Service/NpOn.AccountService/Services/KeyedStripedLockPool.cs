namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Bounded striped in-process <see cref="SemaphoreSlim"/> lock pool with O(1) fixed memory
/// (eliminating unbounded <c>ConcurrentDictionary&lt;string, SemaphoreSlim&gt;</c> leaks).
/// Multi-key acquisition deduplicates and sorts stripe indices in ascending order to prevent deadlocks.
/// Cross-replica mutual exclusion is enforced by PostgreSQL <c>pg_advisory_xact_lock</c> inside Saga transactions.
/// </summary>
internal sealed class KeyedStripedLockPool
{
    public const int DefaultStripeCount = 256;

    private readonly SemaphoreSlim[] _stripes;
    private readonly int _stripeMask;

    public KeyedStripedLockPool(int stripeCount = DefaultStripeCount)
    {
        if (stripeCount <= 0 || (stripeCount & (stripeCount - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(stripeCount), "Stripe count must be a positive power of two.");

        _stripes = new SemaphoreSlim[stripeCount];
        for (int i = 0; i < stripeCount; i++)
        {
            _stripes[i] = new SemaphoreSlim(1, 1);
        }

        _stripeMask = stripeCount - 1;
    }

    public int StripeCount => _stripes.Length;

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        int stripeIndex = GetStripeIndex(key);
        SemaphoreSlim stripe = _stripes[stripeIndex];
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SingleStripeReleaser(stripe);
    }

    public async Task<IDisposable> AcquireManyAsync(
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
            return NoOpReleaser.Instance;

        if (keys.Count == 1)
            return await AcquireAsync(keys[0], cancellationToken).ConfigureAwait(false);

        int[] orderedIndices = keys
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(GetStripeIndex)
            .Distinct()
            .OrderBy(static idx => idx)
            .ToArray();

        if (orderedIndices.Length == 0)
            return NoOpReleaser.Instance;

        if (orderedIndices.Length == 1)
        {
            SemaphoreSlim single = _stripes[orderedIndices[0]];
            await single.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new SingleStripeReleaser(single);
        }

        var acquired = new List<SemaphoreSlim>(orderedIndices.Length);
        try
        {
            foreach (int idx in orderedIndices)
            {
                SemaphoreSlim stripe = _stripes[idx];
                await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired.Add(stripe);
            }

            return new MultiStripeReleaser(acquired);
        }
        catch
        {
            for (int i = acquired.Count - 1; i >= 0; i--)
            {
                acquired[i].Release();
            }

            throw;
        }
    }

    internal int GetStripeIndex(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return 0;

        // Deterministic case-insensitive FNV-1a 32-bit hash.
        const uint fnvOffsetBasis = 2166136261u;
        const uint fnvPrime = 16777619u;
        uint hash = fnvOffsetBasis;
        ReadOnlySpan<char> span = key.AsSpan().Trim();
        for (int i = 0; i < span.Length; i++)
        {
            char upper = char.ToUpperInvariant(span[i]);
            hash ^= upper;
            hash *= fnvPrime;
        }

        return (int)(hash & (uint)_stripeMask);
    }

    private sealed class NoOpReleaser : IDisposable
    {
        public static readonly NoOpReleaser Instance = new();
        public void Dispose() { }
    }

    private sealed class SingleStripeReleaser(SemaphoreSlim stripe) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                stripe.Release();
            }
        }
    }

    private sealed class MultiStripeReleaser(List<SemaphoreSlim> stripes) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            for (int i = stripes.Count - 1; i >= 0; i--)
            {
                stripes[i].Release();
            }
        }
    }
}
