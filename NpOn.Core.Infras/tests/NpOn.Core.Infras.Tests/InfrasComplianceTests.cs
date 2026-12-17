using System.Reflection;
using Common.Extensions.NpOn.BaseDbFactory;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.CassandraFactory;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Common.Infrastructures.DbFactories.NpOn.YugaByteFactory;
using Common.Infrastructures.NpOn.KafkaExtCm;
using Common.Infrastructures.NpOn.MqttExtCm;
using Common.Infrastructures.NpOn.NatsExtCm;
using Common.Infrastructures.NpOn.RabbitMqExtMs;
using Common.Infrastructures.NpOn.ZeroMqExtCm;
using Microsoft.Extensions.DependencyInjection;
using NpOn.Data.Cassandra;
using NpOn.Data.ClickHouse;
using NpOn.Data.DuckDb;
using NpOn.Data.ElasticSearch;
using NpOn.Data.MinIo;
using NpOn.Data.MongoDb;
using NpOn.Data.Mssql;
using NpOn.Data.MySql;
using NpOn.Data.Neo4j;
using NpOn.Data.Postgres;
using NpOn.Data.Redis;
using NpOn.Data.Sqlite;
using NpOn.Data.YugaByte;

namespace NpOn.Core.Infras.Tests;

public class InfrasComplianceTests
{
    [Fact]
    public async Task All13DataProviders_AndMessaging_AndSagaAdapters_RegisterCleanly()
    {
        var services = new ServiceCollection();
        services.AddNpOnPostgres("Host=localhost")
            .AddNpOnRedis("localhost:6379")
            .AddNpOnClickHouse("Host=localhost")
            .AddNpOnCassandra("127.0.0.1", "test_ks")
            .AddNpOnDuckDb("DataSource=:memory:")
            .AddNpOnElasticSearch("http://localhost:9200")
            .AddNpOnMinIo("localhost:9000")
            .AddNpOnMongoDb("mongodb://localhost:27017")
            .AddNpOnMssql("Server=localhost")
            .AddNpOnMySql("Server=localhost")
            .AddNpOnNeo4j("bolt://localhost:7687")
            .AddNpOnSqlite("Data Source=:memory:")
            .AddNpOnYugaByte("Host=localhost")
            .AddNpOnKafka()
            .AddNpOnRabbitMq()
            .AddNpOnZeroMq()
            .AddNpOnMqtt()
            .AddNpOnNats()
            .AddNpOnSagaPostgres()
            .AddNpOnSagaClickHouse()
            .AddNpOnSagaRabbitMq();

        await using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.Equal(5, provider.GetServices<IMessagingProducer>().Count());
        Assert.NotNull(provider.GetRequiredService<ISagaOutboxStore>());
        Assert.NotNull(provider.GetRequiredService<ISagaAuditSink>());
        Assert.NotNull(provider.GetRequiredService<ISagaInboxStore>());
        Assert.Equal(EDb.Postgres, provider.GetRequiredService<IPostgresFactoryWrapper>().GetDbType());
        Assert.Equal(EDb.YugaBytePg, provider.GetRequiredService<IYugaByteFactoryWrapper>().GetDbType());
        var registry = provider.GetRequiredService<INpOnDbFactoryRegistry>();
        Assert.True(registry.IsRegistered(EDb.Postgres));
        Assert.True(registry.IsRegistered(EDb.YugaBytePg));
        Assert.True(registry.IsRegistered(EDb.Cassandra));
        Assert.Equal(EDb.Cassandra, provider.GetRequiredService<ICassandraFactoryWrapper>().GetDbType());
    }

    [Fact]
    public void All5MessagingProviders_MustNotReferenceNpOnData_OrAspNetCore()
    {
        Assembly[] messagingAssemblies =
        [
            typeof(KafkaMessagingProducer).Assembly,
            typeof(RabbitMqMessagingProducer).Assembly,
            typeof(ZeroMqMessagingProducer).Assembly,
            typeof(MqttMessagingProducer).Assembly,
            typeof(NatsMessagingProducer).Assembly
        ];

        foreach (Assembly asm in messagingAssemblies)
        {
            foreach (AssemblyName referenced in asm.GetReferencedAssemblies())
            {
                string name = referenced.Name ?? string.Empty;
                Assert.False(name.Equals("NpOn.Data", StringComparison.OrdinalIgnoreCase),
                    $"{asm.GetName().Name} must be decoupled from NpOn.Data.");
                Assert.False(name.Equals("NpOn.Data.Abstractions", StringComparison.OrdinalIgnoreCase),
                    $"{asm.GetName().Name} must be decoupled from NpOn.Data.Abstractions.");
                Assert.False(name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase),
                    $"{asm.GetName().Name} must not reference AspNetCore.");
            }
        }
    }

    [Fact]
    public void All21InfrasSrcProjects_MustNotReferenceApplicationConfigModeConfigs_OrPlatform()
    {
        string repoRoot = NpOn.Core.Tests.Infrastructure.LiveTestEndpoints.FindRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");
        string[] csFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(csFiles);
        foreach (string file in csFiles)
        {
            string content = File.ReadAllText(file);
            Assert.DoesNotContain("ApplicationConfigMode.Configs", content, StringComparison.Ordinal);
            Assert.DoesNotContain("Common.Applications.NpOn", content, StringComparison.Ordinal);
            Assert.DoesNotContain("NpOn.Platform", content, StringComparison.Ordinal);
        }
    }
}
