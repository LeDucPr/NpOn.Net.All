using System.Buffers;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonGrpcContract;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow;
using Common.Extensions.NpOn.ICommonDb.DbResults;

namespace NpOn.Core.Tests;

[CollectionDefinition("DriverGcBenchmarks", DisableParallelization = true)]
public sealed class DriverGcBenchmarksCollection;

public sealed class SampleReadModel
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public int Score { get; set; }
}

[Collection("DriverGcBenchmarks")]
public class CoreKernelTests
{
    [Fact]
    public void IndexerMode_CreateGuidV7_ProducesVersion7()
    {
        Guid g1 = IndexerMode.CreateGuidV7();
        Guid g2 = IndexerMode.CreateSagaId();

        Assert.NotEqual(Guid.Empty, g1);
        Assert.NotEqual(Guid.Empty, g2);
        Assert.Equal(7, g1.Version);
        Assert.Equal(7, g2.Version);
        Assert.Equal(22, IndexerMode.CreateShortGuid(g1).Length);
    }

    [Fact]
    public void ObjectPoolStore_RecyclesPooledInstances()
    {
        var store = new ObjectPoolStore();
        store.PreAllocate(() => new List<string>(8), initialSize: 2);

        IObjectPool<List<string>> pool = store.GetPool(() => new List<string>(8));
        Assert.Equal(2, pool.AvailableCount);

        var item = pool.Get();
        Assert.Equal(1, pool.AvailableCount);
        item.Add("v3");
        item.Clear();
        pool.Return(item);
        Assert.Equal(2, pool.AvailableCount);
    }

    [Fact]
    public void DynamicObjectMapper_IlEmit_MapsAndCachesDelegate()
    {
        string[] columns = ["id", "user_name", "score"];
        var mapper1 = DynamicObjectMapper.GetOrCreateRowMapper<SampleReadModel>(columns);
        var mapper2 = DynamicObjectMapper.GetOrCreateRowMapper<SampleReadModel>(columns);

        Assert.Same(mapper1, mapper2);

        Guid id = IndexerMode.CreateGuidV7();
        object?[] buffer = ArrayPool<object?>.Shared.Rent(3);
        buffer[0] = id;
        buffer[1] = "npon_v3";
        buffer[2] = 42;

        using var result = new NpOnWrapperResult(columns, rowCount: 1, buffer);
        SampleReadModel mapped = mapper1(result, 0);

        Assert.Equal(id, mapped.Id);
        Assert.Equal("npon_v3", mapped.UserName);
        Assert.Equal(42, mapped.Score);
    }

    [Fact]
    public void CoreEnums_MustHaveEnglishDisplayAttributes()
    {
        Type[] enumTypes =
        [
            typeof(ESagaStatus),
            typeof(ESagaOutboxStatus),
            typeof(ESagaInboxProcessingResult),
            typeof(EMergeClassification),
            typeof(EDb),
            typeof(EErrorCode),
            typeof(EInterServiceIdentity)
        ];

        foreach (Type enumType in enumTypes)
        {
            foreach (FieldInfo field in enumType.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var display = field.GetCustomAttribute<DisplayAttribute>();
                Assert.NotNull(display);
                Assert.False(string.IsNullOrWhiteSpace(display!.Name));
            }
        }
    }

    [Fact]
    public void NpOnCoreAssemblies_MustNotReferenceAspNetCoreOrDbDrivers()
    {
        Assembly[] coreAssemblies =
        [
            typeof(IndexerMode).Assembly,
            typeof(INpOnWrapperResult).Assembly,
            typeof(INpOnDbFactoryRegistry).Assembly,
            typeof(Common.Extensions.NpOn.Messaging.IMessagingProducer).Assembly,
            typeof(Common.Extensions.NpOn.Saga.ISagaOutboxStore).Assembly
        ];

        string[] forbiddenPrefixes = ["Microsoft.AspNetCore", "Npgsql", "StackExchange.Redis", "Confluent.Kafka", "RabbitMQ.Client"];

        foreach (Assembly asm in coreAssemblies)
        {
            foreach (AssemblyName referenced in asm.GetReferencedAssemblies())
            {
                foreach (string forbidden in forbiddenPrefixes)
                {
                    Assert.False(
                        referenced.Name?.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase) == true,
                        $"NpOn.Core assembly {asm.GetName().Name} must not reference {referenced.Name}.");
                }
            }
        }
    }

    [Fact]
    public void CoreBaseContracts_CommonMessageContent_BaseCtrl_BaseDomain_MustBeAbstractRecords()
    {
        Type[] abstractRecordTypes =
        [
            typeof(CommonMessageContent),
            typeof(BaseCtrl),
            typeof(BaseDomain)
        ];

        foreach (Type t in abstractRecordTypes)
        {
            Assert.True(t.IsAbstract, $"{t.Name} must be abstract.");
            Assert.NotNull(t.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance));
        }
    }

    [Fact]
    public void DynamicObjectMapper_WithObjectPoolStore_10000Iterations_ShouldHaveZeroGcGen2()
    {
        string[] columns = ["id", "user_name", "score"];
        var mapper = DynamicObjectMapper.GetOrCreateRowMapper<SampleReadModel>(columns);
        var store = new ObjectPoolStore();
        store.PreAllocate(() => new List<SampleReadModel>(1), initialSize: 4);
        IObjectPool<List<SampleReadModel>> listPool = store.GetPool(() => new List<SampleReadModel>(1));

        Guid expectedId = IndexerMode.CreateGuidV7();

        for (int i = 0; i < 200; i++)
        {
            object?[] buf = ArrayPool<object?>.Shared.Rent(3);
            buf[0] = expectedId;
            buf[1] = "warmup";
            buf[2] = i;
            using var r = new NpOnWrapperResult(columns, rowCount: 1, buf);
            List<SampleReadModel> list = listPool.Get();
            list.Add(mapper(r, 0));
            list.Clear();
            listPool.Return(list);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int gen2Before = GC.CollectionCount(2);

        for (int i = 0; i < 10_000; i++)
        {
            object?[] buf = ArrayPool<object?>.Shared.Rent(3);
            buf[0] = expectedId;
            buf[1] = "npon_v3";
            buf[2] = 42;
            using var result = new NpOnWrapperResult(columns, rowCount: 1, buf);
            List<SampleReadModel> list = listPool.Get();
            SampleReadModel mapped = mapper(result, 0);
            list.Add(mapped);
            if (list.Count != 1 || list[0].Id != expectedId || list[0].Score != 42)
                throw new InvalidOperationException("DynamicObjectMapper mismatch");
            list.Clear();
            listPool.Return(list);
        }

        int gen2Delta = GC.CollectionCount(2) - gen2Before;
        Assert.Equal(0, gen2Delta);
    }
}
