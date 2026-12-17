using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.ICommonDb.DbResults;

namespace NpOn.Core.Tests;

public class ObjectPoolStoreTests
{
    [Fact]
    public void ObjectPool_GetAndReturn_ShouldRecycleInstances()
    {
        var pool = new ObjectPool<NpOnWrapperResult>(() => new NpOnWrapperResult());

        var item1 = pool.Get();
        Assert.NotNull(item1);

        pool.Return(item1);

        var item2 = pool.Get();

        Assert.Same(item1, item2);
    }

    [Fact]
    public void ObjectPoolStore_PreAllocate_ShouldInitializePool()
    {
        IObjectPoolStore store = new ObjectPoolStore();

        store.PreAllocate(() => new NpOnWrapperResult(), 50);
        var pool = store.GetPool(() => new NpOnWrapperResult());

        Assert.NotNull(pool);
        var item = pool.Get();
        Assert.NotNull(item);
        pool.Return(item);
    }

    [Fact]
    public void ObjectPool_MultithreadedAccess_ShouldBeThreadSafe()
    {
        var pool = new ObjectPool<List<int>>(() => new List<int>());
        const int threadCount = 20;
        const int iterationsPerThread = 500;
        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, threadCount, _ =>
        {
            try
            {
                for (int i = 0; i < iterationsPerThread; i++)
                {
                    var list = pool.Get();
                    list.Add(i);
                    list.Clear();
                    pool.Return(list);
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        Assert.Empty(exceptions);
    }
}
