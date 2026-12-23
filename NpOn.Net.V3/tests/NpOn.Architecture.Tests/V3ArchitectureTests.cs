using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.Serialization;
using System.ServiceModel;
using System.Text.RegularExpressions;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Messaging;
using Common.Extensions.NpOn.Saga;
using Controllers.NpOn.SSO;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.AccountService;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceDomain.Domains;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceReadModel.ReadModels;
using MicroServices.Tracker.Definitions.NpOn.TrackerEnum;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using MicroServices.Tracker.Service.NpOn.TrackerService;
using MicroServices.Tracker.Service.NpOn.TrackerService.Services;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Hosting.AspNetCore;
using NpOn.LocalQueryCatalog;
using NpOn.Observability.Tracker;
using NpOn.Security.EdgeSync;
using NpOn.Security.Grpc.Interceptors;
using NpOn.Security.Jwt;
using ProtoBuf;

namespace NpOn.Architecture.Tests;

public class V3ArchitectureTests
{
    private static readonly string[] DisallowedGatewayDbTokens =
    [
        "Npgsql", "SqlConnection", "MySqlConnector", "ClickHouse", "Cassandra",
        "MongoDB.Driver", "DuckDB", "Sqlite", "YugaByte", "Elastic", "Neo4j", "Minio",
        "StackExchange.Redis", "NpOn.Data", "NpOn.Data.Postgres", "NpOn.Data.Cassandra",
        "NpOn.Data.ClickHouse", "NpOn.Data.Redis", "NpOn.LocalQueryCatalog", "LocalQueryCatalog"
    ];

    private static string FindV3RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NpOn.Net.V3.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate NpOn.Net.V3.slnx.");
    }

    private static IEnumerable<string> EnumerateSourceFiles(string rootDir, params string[] extensions)
    {
        return Directory.EnumerateFiles(rootDir, "*.*", SearchOption.AllDirectories)
            .Where(p =>
                extensions.Any(ext => p.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) &&
                !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Gateway_NpOnSso_MustHaveZeroDatabaseDriverOrLocalCatalogReferences_WhileAllowingRabbitMq()
    {
        string v3Root = FindV3RepoRoot();
        string gatewaysDir = Path.Combine(v3Root, "src", "Gateways");
        Assert.True(Directory.Exists(gatewaysDir));

        foreach (string file in EnumerateSourceFiles(gatewaysDir, ".cs", ".csproj"))
        {
            string content = File.ReadAllText(file);
            foreach (string token in DisallowedGatewayDbTokens)
            {
                Assert.False(
                    Regex.IsMatch(content, $@"\b{Regex.Escape(token)}\b"),
                    $"Gateway layer violation in '{file}': forbidden DB/Catalog token '{token}'.");
            }
        }

        string ssoCsproj = File.ReadAllText(Path.Combine(gatewaysDir, "NpOn.SSO", "NpOn.SSO.csproj"));
        Assert.Contains("NpOn.Messaging.RabbitMq", ssoCsproj, StringComparison.Ordinal);
        Assert.Contains("NpOn.EdgeAuth.RabbitMq", ssoCsproj, StringComparison.Ordinal);

        // Transitive assembly closure inspection: NpOn.SSO MUST NOT pull NpOn.Data*, NpOn.Saga*, or DB drivers.
        HashSet<string> transitiveClosure = CollectTransitiveAssemblyNames(typeof(SsoEdgeProgram).Assembly);
        string[] forbiddenTransitivePrefixes =
        [
            "NpOn.Data", "NpOn.Saga", "NpOn.LocalQueryCatalog",
            "Npgsql", "StackExchange.Redis", "ClickHouse", "Cassandra",
            "MongoDB", "Microsoft.Data.Sqlite", "Microsoft.Data.SqlClient",
            "MySqlConnector", "DuckDB", "Neo4j", "Minio", "Elastic.Clients"
        ];
        foreach (string asmName in transitiveClosure)
        {
            foreach (string forbidden in forbiddenTransitivePrefixes)
            {
                Assert.False(
                    asmName.Equals(forbidden, StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith(forbidden + ".", StringComparison.OrdinalIgnoreCase),
                    $"Gateway NpOn.SSO transitively references forbidden Data/DB assembly '{asmName}'.");
            }
        }
    }

    private static HashSet<string> CollectTransitiveAssemblyNames(Assembly root)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            Assembly current = queue.Dequeue();
            foreach (AssemblyName refName in current.GetReferencedAssemblies())
            {
                string name = refName.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name) || !visited.Add(name))
                    continue;

                // Only recurse into NpOn.* and non-BCL assemblies so we trace full transitive package graph.
                if (name.StartsWith("System.", StringComparison.Ordinal) ||
                    name.StartsWith("Microsoft.", StringComparison.Ordinal) ||
                    name.Equals("netstandard", StringComparison.Ordinal) ||
                    name.Equals("mscorlib", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    queue.Enqueue(Assembly.Load(refName));
                }
                catch
                {
                    // Name already recorded in visited set.
                }
            }
        }

        return visited;
    }

    [Fact]
    public void TrackerService_MustHaveZeroAccountServiceCoupling()
    {
        string v3Root = FindV3RepoRoot();
        string trackerDir = Path.Combine(v3Root, "src", "Services", "Tracker");
        string[] forbiddenTrackerTokens =
        [
            "NpOn.IAccountService",
            "ServiceUrls:Account",
            "ServiceUrls__Account",
            "EdgeSecurity:JwksUri",
            "EdgeSecurity:SnapshotUri",
            "EdgeSecurity:PermissionSyncUri",
            "JwksUri",
            "SnapshotUri",
            "PermissionSyncUri",
            "npon.edge.auth.invalidation",
            "NpOn.Messaging.RabbitMq",
            "NpOn.Security.Jwt",
            "NpOn.Security.Grpc",
            "NpOn.Security.EdgeSync",
            "NpOn.EdgeAuth.RabbitMq",
            "NpOn.Data.Redis"
        ];

        foreach (string file in EnumerateSourceFiles(trackerDir, ".cs", ".csproj", ".yaml", ".yml"))
        {
            string content = File.ReadAllText(file);
            foreach (string token in forbiddenTrackerTokens)
            {
                Assert.False(
                    content.Contains(token, StringComparison.OrdinalIgnoreCase),
                    $"TrackerService must remain statically stable with zero Account/EdgeAuth/RabbitMQ coupling (found '{token}' in '{file}').");
            }
        }
    }

    [Fact]
    public void AccountService_MustBeSagaLockFree_ZeroRedisDistributedLock_AndPureCodeFirstGrpc()
    {
        string v3Root = FindV3RepoRoot();
        string accountDir = Path.Combine(v3Root, "src", "Services", "Account");
        string[] forbiddenPatterns =
        [
            "TryAcquireDistributedLock",
            "RedisLockReleaser",
            "perm_catalog_lock:",
            "acc_perm_exc_lock:",
            "/internal/edge-auth-snapshot",
            "/internal/permission-catalog/sync"
        ];

        foreach (string file in EnumerateSourceFiles(accountDir, ".cs"))
        {
            string content = File.ReadAllText(file);
            foreach (string pattern in forbiddenPatterns)
            {
                Assert.False(
                    content.Contains(pattern, StringComparison.OrdinalIgnoreCase),
                    $"AccountService architectural violation (AGENTS.md §6 / Pure gRPC): forbidden pattern '{pattern}' found in '{file}'.");
            }
        }

        // Verify AccountPermissionService has zero unbounded static ConcurrentDictionary<string, SemaphoreSlim> fields.
        FieldInfo[] staticFields = typeof(AccountPermissionService)
            .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        foreach (FieldInfo field in staticFields)
        {
            Assert.False(
                field.FieldType.IsGenericType &&
                field.FieldType.GetGenericTypeDefinition() == typeof(System.Collections.Concurrent.ConcurrentDictionary<,>) &&
                field.FieldType.GetGenericArguments()[1] == typeof(SemaphoreSlim),
                $"AccountPermissionService field '{field.Name}' must use a bounded striped lock pool instead of an unbounded ConcurrentDictionary<string, SemaphoreSlim>.");
        }
    }

    [Fact]
    public void AccountAndTracker_ServicePruning_ZeroZeroMq_AndAccountZeroKafka()
    {
        string v3Root = FindV3RepoRoot();
        string accountDir = Path.Combine(v3Root, "src", "Services", "Account");
        string trackerDir = Path.Combine(v3Root, "src", "Services", "Tracker");

        foreach (string file in EnumerateSourceFiles(accountDir, ".cs", ".csproj"))
        {
            string content = File.ReadAllText(file);
            Assert.False(content.Contains("ZeroMq", StringComparison.OrdinalIgnoreCase),
                $"Account must have zero ZeroMq references: {file}");
            Assert.False(content.Contains("NpOn.Messaging.Kafka", StringComparison.OrdinalIgnoreCase),
                $"Account must have zero Kafka references: {file}");
        }

        foreach (string file in EnumerateSourceFiles(trackerDir, ".cs", ".csproj"))
        {
            string content = File.ReadAllText(file);
            Assert.False(content.Contains("ZeroMq", StringComparison.OrdinalIgnoreCase),
                $"Tracker must have zero ZeroMq references: {file}");
        }

        string tracker2WayDir = Path.Combine(trackerDir, "Service", "NpOn.Tracker2WayService");
        if (Directory.Exists(tracker2WayDir))
        {
            Assert.Empty(EnumerateSourceFiles(tracker2WayDir, ".cs", ".csproj"));
        }
    }

    [Fact]
    public void V3Codebase_MustHaveZeroLegacyTokens_Protos_OrMapperly()
    {
        string v3Root = FindV3RepoRoot();
        string v3Src = Path.Combine(v3Root, "src");
        Assert.False(Directory.Exists(Path.Combine(v3Root, "Protos")));
        Assert.False(Directory.Exists(Path.Combine(v3Src, "Protos")));

        string[] forbiddenTokens =
        [
            "QueryService", "IQueryService", "tblmaster", "fld_query_master",
            "HttpCommonProgram", "Riok.Mapperly", "NpOn.Account.Proto", "NpOn.General.Proto",
            "ApplicationConfigMode.Configs", "GetAppSettingConfig", "NpOn.Tracker2WayService",
            "NpOn.Sesion.Code", "Auth:Jwt:SigningKey"
        ];

        foreach (string file in EnumerateSourceFiles(v3Src, ".cs", ".csproj", ".props", ".targets", ".yaml", ".yml"))
        {
            string content = File.ReadAllText(file);
            foreach (string token in forbiddenTokens)
            {
                Assert.False(
                    Regex.IsMatch(content, $@"\b{Regex.Escape(token)}\b", RegexOptions.IgnoreCase),
                    $"Legacy V2 drift token '{token}' found in '{file}'.");
            }
        }
    }

    [Fact]
    public void PlatformAndV3_MustDeclareZeroLegacyPlatformNamespaces()
    {
        string v3Root = FindV3RepoRoot();
        string parent = Directory.GetParent(v3Root)?.FullName ?? v3Root;
        string[] srcDirs =
        [
            Path.Combine(v3Root, "src"),
            Path.Combine(parent, "NpOn.Platform", "src")
        ];

        var legacyDeclaredNamespaceRegex = new Regex(
            @"^\s*namespace\s+(Common\.Applications\.NpOn\.|Common\.Extensions\.NpOn\.CommonGrpcContract|Common\.Extensions\.NpOn\.ICommonDb\.DbResults\.Grpc)\b",
            RegexOptions.Multiline);
        var legacyPlatformUsingRegex = new Regex(
            @"^\s*using\s+(Common\.Applications\.NpOn\.|Common\.Extensions\.NpOn\.ICommonDb\.DbResults\.Grpc)\b",
            RegexOptions.Multiline);

        foreach (string srcDir in srcDirs.Where(Directory.Exists))
        {
            foreach (string csFile in EnumerateSourceFiles(srcDir, ".cs"))
            {
                string content = File.ReadAllText(csFile);
                Match declMatch = legacyDeclaredNamespaceRegex.Match(content);
                Assert.False(declMatch.Success, $"Legacy Platform namespace declaration '{declMatch.Value.Trim()}' found in '{csFile}'.");
                Match usingMatch = legacyPlatformUsingRegex.Match(content);
                Assert.False(usingMatch.Success, $"Legacy Platform namespace import '{usingMatch.Value.Trim()}' found in '{csFile}'.");
            }
        }

        Assembly[] assembliesToCheck =
        [
            typeof(CommonResponse).Assembly,
            typeof(HttpEdgeProgram).Assembly,
            typeof(ITokenRevocationCache).Assembly,
            typeof(GrpcPermissionAuthorizationInterceptor).Assembly,
            typeof(IEdgeAuthSnapshotClient).Assembly,
            typeof(SensitiveDataMasker).Assembly,
            typeof(SsoEdgeProgram).Assembly,
            typeof(AuthenticationService).Assembly,
            typeof(TrackerLogService).Assembly,
            typeof(AccountRModel).Assembly,
            typeof(AccountLoginQuery).Assembly,
            typeof(Account).Assembly,
            typeof(SystemLogRModel).Assembly,
            typeof(TrackerLogAddCommand).Assembly,
            typeof(SystemLog).Assembly,
            typeof(LocalQueryCatalogEntry).Assembly
        ];

        foreach (Assembly asm in assembliesToCheck.Distinct())
        {
            foreach (Type t in asm.GetTypes())
            {
                string ns = t.Namespace ?? string.Empty;
                Assert.False(
                    ns.StartsWith("Common.Applications.NpOn.", StringComparison.Ordinal) ||
                    ns.StartsWith("Common.Extensions.NpOn.CommonGrpcContract", StringComparison.Ordinal) ||
                    ns.StartsWith("Common.Extensions.NpOn.ICommonDb.DbResults.Grpc", StringComparison.Ordinal),
                    $"Type '{t.FullName}' in '{asm.GetName().Name}' declares legacy namespace '{ns}'.");
            }
        }
    }

    [Fact]
    public void AllRepos_MustEnforceCentralPackageManagement_ZeroVersionAttributesInCsproj()
    {
        string v3Root = FindV3RepoRoot();
        string parent = Directory.GetParent(v3Root)?.FullName ?? v3Root;
        string[] candidateRoots =
        [
            v3Root,
            Path.Combine(parent, "NpOn.Core"),
            Path.Combine(parent, "NpOn.Core.Infras"),
            Path.Combine(parent, "NpOn.Platform")
        ];

        var versionAttrRegex = new Regex(@"<PackageReference[^>]*\bVersion\s*=", RegexOptions.IgnoreCase);
        foreach (string root in candidateRoots.Where(Directory.Exists))
        {
            foreach (string csproj in EnumerateSourceFiles(root, ".csproj"))
            {
                string xml = File.ReadAllText(csproj);
                Assert.False(versionAttrRegex.IsMatch(xml), $"CPM violation in '{csproj}'.");
            }
        }
    }

    [Fact]
    public void DagBoundaries_PlatformZeroInfras_AndMessagingZeroData()
    {
        Assembly[] platformAssemblies =
        [
            typeof(CommonResponse).Assembly,
            typeof(HttpEdgeProgram).Assembly,
            typeof(ITokenRevocationCache).Assembly,
            typeof(GrpcPermissionAuthorizationInterceptor).Assembly,
            typeof(IEdgeAuthSnapshotClient).Assembly,
            typeof(SensitiveDataMasker).Assembly
        ];

        foreach (Assembly asm in platformAssemblies)
        {
            foreach (AssemblyName referenced in asm.GetReferencedAssemblies())
            {
                string name = referenced.Name ?? string.Empty;
                Assert.False(name.Equals("NpOn.Data", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("NpOn.Data.", StringComparison.OrdinalIgnoreCase),
                    $"NpOn.Platform ({asm.GetName().Name}) must not reference Data assembly {name}.");
                Assert.False(name.StartsWith("NpOn.Messaging.", StringComparison.OrdinalIgnoreCase) &&
                             !name.Equals("NpOn.Messaging.Abstractions", StringComparison.OrdinalIgnoreCase),
                    $"NpOn.Platform ({asm.GetName().Name}) must not reference Core.Infras provider {name}.");
                Assert.False(name.Equals("NpOn.Saga", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("NpOn.Saga.", StringComparison.OrdinalIgnoreCase),
                    $"NpOn.Platform ({asm.GetName().Name}) must not reference Saga assembly {name}.");
            }
        }

        string v3Root = FindV3RepoRoot();
        string parent = Directory.GetParent(v3Root)?.FullName ?? v3Root;

        string infrasMessagingDir = Path.Combine(parent, "NpOn.Core.Infras", "src", "Messaging");
        if (Directory.Exists(infrasMessagingDir))
        {
            foreach (string csproj in EnumerateSourceFiles(infrasMessagingDir, ".csproj"))
            {
                string xml = File.ReadAllText(csproj);
                Assert.DoesNotContain("NpOn.Data", xml, StringComparison.OrdinalIgnoreCase);
            }
        }

        string platformSrcDir = Path.Combine(parent, "NpOn.Platform", "src");
        if (Directory.Exists(platformSrcDir))
        {
            foreach (string csproj in EnumerateSourceFiles(platformSrcDir, ".csproj"))
            {
                string xml = File.ReadAllText(csproj);
                Assert.DoesNotContain("Microsoft.NET.Sdk.Web", xml, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("NpOn.Data.Postgres", xml, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("NpOn.Messaging.Kafka", xml, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("NpOn.Saga.Postgres", xml, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void AllContractAndDomainDtos_MustBePropertyBasedRecords()
    {
        Assembly[] targetAssemblies =
        [
            typeof(AccountRModel).Assembly,
            typeof(AccountSignupCommand).Assembly,
            typeof(Account).Assembly,
            typeof(SystemLogRModel).Assembly,
            typeof(TrackerLogAddCommand).Assembly,
            typeof(SystemLog).Assembly,
            typeof(SsoEdgeProgram).Assembly,
            typeof(CommonResponse).Assembly,
            typeof(IMessagingCommand).Assembly,
            typeof(SagaCommitResult).Assembly,
            typeof(LocalQueryCatalogEntry).Assembly
        ];

        string[] dtoNamespaceSuffixes =
        [
            ".Commands", ".Queries", ".Events", ".ReadModels",
            ".Domains", ".Requests", ".OutputModels"
        ];

        var inspected = new List<Type>();

        foreach (Assembly asm in targetAssemblies.Distinct())
        {
            foreach (Type type in asm.GetTypes())
            {
                if (!type.IsClass || type.IsEnum || type.IsInterface)
                    continue;

                // Exclude static classes (abstract + sealed) and compiler-generated closure types
                if (type.IsAbstract && type.IsSealed)
                    continue;
                if (type.Name.StartsWith("<", StringComparison.Ordinal) ||
                    type.Name.Contains("__", StringComparison.Ordinal))
                    continue;
                if (typeof(Exception).IsAssignableFrom(type) || typeof(Attribute).IsAssignableFrom(type))
                    continue;

                string ns = type.Namespace ?? string.Empty;
                bool hasContractAttr =
                    type.GetCustomAttribute<ProtoContractAttribute>() is not null ||
                    type.GetCustomAttribute<DataContractAttribute>() is not null;
                bool isDtoNamespace =
                    string.Equals(ns, "NpOn.Grpc.Contracts", StringComparison.Ordinal) ||
                    dtoNamespaceSuffixes.Any(s => ns.EndsWith(s, StringComparison.Ordinal));

                if (!hasContractAttr && !isDtoNamespace)
                    continue;

                inspected.Add(type);

                MethodInfo? cloneMethod = type.GetMethod(
                    "<Clone>$",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.True(
                    cloneMethod is not null,
                    $"DTO '{type.FullName}' in '{asm.GetName().Name}' must be a C# record (missing compiler-synthesized <Clone>$ method).");

                ConstructorInfo? parameterlessCtor = type.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);
                Assert.True(
                    parameterlessCtor is not null,
                    $"DTO '{type.FullName}' in '{asm.GetName().Name}' must expose a parameterless constructor for protobuf-net / Dynamic IL Emit.");
            }
        }

        Assert.True(inspected.Count >= 20, $"Expected at least 20 inspected contract/domain DTOs, found {inspected.Count}.");
    }

    [Fact]
    public void CodeFirstContracts_ReadModels_AndEnums_MeetV3Standards()
    {
        Assert.True(typeof(IAuthenticationService).IsAssignableFrom(typeof(AuthenticationService)));
        Assert.True(typeof(ITrackerLogService).IsAssignableFrom(typeof(TrackerLogService)));
        Assert.NotNull(typeof(IAuthenticationService).GetCustomAttribute<ServiceContractAttribute>());
        Assert.NotNull(typeof(ITrackerLogService).GetCustomAttribute<ServiceContractAttribute>());
        Assert.Contains("syntax = \"proto3\";", AutoGenerateGrpcProtoExtensions.GenerateStandaloneProtoSchema(typeof(IAuthenticationService)));

        Assert.True(typeof(NpOnBaseGrpcObject).IsAssignableFrom(typeof(AccountRModel)));
        Assert.True(typeof(NpOnBaseGrpcObject).IsAssignableFrom(typeof(AccountLoginRModel)));
        Assert.True(typeof(NpOnBaseGrpcObject).IsAssignableFrom(typeof(SystemLogRModel)));
        Assert.True(typeof(HttpEdgeProgram).IsAssignableFrom(typeof(SsoEdgeProgram)));

        Type[] enums =
        [
            typeof(EAuthentication), typeof(ELoginType), typeof(EAccountStatus),
            typeof(ETrackerSeverityBucket), typeof(ETrackerLogCategory), typeof(ETrackerQueryCode), typeof(EDb)
        ];
        foreach (Type enumType in enums)
        {
            foreach (FieldInfo field in enumType.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var display = field.GetCustomAttribute<DisplayAttribute>();
                Assert.NotNull(display);
                Assert.False(string.IsNullOrWhiteSpace(display!.Name));
            }
        }

        Assert.Equal(7, IndexerMode.CreateGuidV7().Version);
    }

    [Fact]
    public void ServiceDockerfiles_MustNotReferenceMissingPublishStage()
    {
        string v3Root = FindV3RepoRoot();
        string[] dockerfiles =
        [
            Path.Combine(v3Root, "src", "Gateways", "NpOn.SSO", "Dockerfile"),
            Path.Combine(v3Root, "src", "Services", "Account", "Service", "NpOn.AccountService", "Dockerfile"),
            Path.Combine(v3Root, "src", "Services", "Tracker", "Service", "NpOn.TrackerService", "Dockerfile")
        ];

        var stageDeclRegex = new Regex(@"^\s*FROM\s+\S+\s+AS\s+([^\s#]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        var copyFromRegex = new Regex(@"COPY\s+--from=([^\s]+)", RegexOptions.IgnoreCase);

        foreach (string dockerfile in dockerfiles)
        {
            Assert.True(File.Exists(dockerfile), $"Missing Dockerfile: {dockerfile}");
            string content = File.ReadAllText(dockerfile);

            var declaredStages = stageDeclRegex.Matches(content)
                .Select(m => m.Groups[1].Value.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains("build", declaredStages);

            if (!declaredStages.Contains("publish"))
            {
                Assert.DoesNotContain("COPY --from=publish", content, StringComparison.OrdinalIgnoreCase);
            }

            foreach (Match match in copyFromRegex.Matches(content))
            {
                string referencedStage = match.Groups[1].Value.Trim();
                Assert.True(
                    declaredStages.Contains(referencedStage),
                    $"Dockerfile '{dockerfile}' references COPY --from={referencedStage}, but no stage 'AS {referencedStage}' is declared.");
            }
        }
    }

    [Fact]
    public void EnvoyMeshAndEdgeGateway_MustEnforceHardenedV133ResilienceAndZeroTrackerAccountCoupling()
    {
        string v3Root = FindV3RepoRoot();
        string deployDir = Path.Combine(v3Root, "deploy");

        // 1. All Envoy images in Docker Compose & Kubernetes manifests must use v1.33+
        string[] envoyImageManifests =
        [
            Path.Combine(deployDir, "docker", "compose.envoy.yaml"),
            Path.Combine(deployDir, "kubernetes", "overlays", "envoy-mesh", "envoy-edge-gateway.yaml"),
            Path.Combine(deployDir, "kubernetes", "overlays", "envoy-mesh", "envoy-sidecar-patches.yaml")
        ];
        foreach (string manifestPath in envoyImageManifests)
        {
            Assert.True(File.Exists(manifestPath), $"Missing Envoy manifest: {manifestPath}");
            string yaml = File.ReadAllText(manifestPath);
            MatchCollection imageMatches = Regex.Matches(yaml, @"image:\s*(envoyproxy/envoy:[^\s#]+)");
            Assert.NotEmpty(imageMatches);
            foreach (Match m in imageMatches)
            {
                string imageTag = m.Groups[1].Value;
                Assert.Contains("v1.33", imageTag, StringComparison.Ordinal);
            }
        }

        // 2. Docker Envoy configs (edge, sso, account, tracker)
        string dockerEnvoyDir = Path.Combine(deployDir, "docker", "envoy");
        string edgeDockerPath = Path.Combine(dockerEnvoyDir, "envoy.edge.yaml");
        string ssoDockerPath = Path.Combine(dockerEnvoyDir, "envoy.sso.yaml");
        string accountDockerPath = Path.Combine(dockerEnvoyDir, "envoy.account.yaml");
        string trackerDockerPath = Path.Combine(dockerEnvoyDir, "envoy.tracker.yaml");

        foreach (string file in new[] { edgeDockerPath, ssoDockerPath, accountDockerPath, trackerDockerPath })
        {
            Assert.True(File.Exists(file), $"Missing Docker Envoy config: {file}");
            string yaml = File.ReadAllText(file);
            Assert.Contains("connect_timeout:", yaml, StringComparison.Ordinal);
            Assert.Contains("circuit_breakers:", yaml, StringComparison.Ordinal);
            Assert.Contains("port_value: 15021", yaml, StringComparison.Ordinal);
        }

        // Cross-service sidecars/edge must configure outlier_detection and STRICT_DNS
        foreach (string file in new[] { edgeDockerPath, ssoDockerPath, accountDockerPath })
        {
            string yaml = File.ReadAllText(file);
            Assert.Contains("outlier_detection:", yaml, StringComparison.Ordinal);
            Assert.Contains("type: STRICT_DNS", yaml, StringComparison.Ordinal);
        }

        // Edge gateway must configure /v1/ routes and local_reply_config
        string edgeDockerYaml = File.ReadAllText(edgeDockerPath);
        Assert.Contains("local_reply_config:", edgeDockerYaml, StringComparison.Ordinal);
        Assert.Contains("/v1/Account/", edgeDockerYaml, StringComparison.Ordinal);
        Assert.Contains("/v1/AccountGroup/", edgeDockerYaml, StringComparison.Ordinal);
        Assert.Contains("/v1/AccountInfo/", edgeDockerYaml, StringComparison.Ordinal);
        Assert.Contains("/v1/GatewayHealth/", edgeDockerYaml, StringComparison.Ordinal);
        Assert.Contains("/api/v1/", edgeDockerYaml, StringComparison.Ordinal);

        // TrackerService Docker Envoy config must have ZERO AccountService coupling
        string trackerDockerYaml = File.ReadAllText(trackerDockerPath);
        Assert.DoesNotContain("accountservice", trackerDockerYaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("account-service", trackerDockerYaml, StringComparison.OrdinalIgnoreCase);

        // 3. K8s Headless Services + Envoy Mesh ConfigMap + prod-envoy-mesh overlay
        string k8sMeshDir = Path.Combine(deployDir, "kubernetes", "overlays", "envoy-mesh");
        string headlessPath = Path.Combine(k8sMeshDir, "headless-services.yaml");
        Assert.True(File.Exists(headlessPath), $"Missing K8s headless services manifest: {headlessPath}");
        string headlessYaml = File.ReadAllText(headlessPath);
        Assert.Contains("clusterIP: None", headlessYaml, StringComparison.Ordinal);
        Assert.Contains("sso-controller-headless", headlessYaml, StringComparison.Ordinal);
        Assert.Contains("account-service-headless", headlessYaml, StringComparison.Ordinal);
        Assert.Contains("tracker-service-headless", headlessYaml, StringComparison.Ordinal);

        string prodMeshKustomize = Path.Combine(deployDir, "kubernetes", "overlays", "prod-envoy-mesh", "kustomization.yaml");
        Assert.True(File.Exists(prodMeshKustomize), $"Missing prod-envoy-mesh overlay: {prodMeshKustomize}");

        string configMapPath = Path.Combine(k8sMeshDir, "envoy-configmap.yaml");
        Assert.True(File.Exists(configMapPath), $"Missing K8s envoy-configmap.yaml: {configMapPath}");
        string configMapYaml = File.ReadAllText(configMapPath);

        Dictionary<string, string> k8sEnvoySections = SplitConfigMapDataSections(configMapYaml);
        foreach (string key in new[] { "envoy-edge.yaml", "envoy-sso.yaml", "envoy-account.yaml", "envoy-tracker.yaml" })
        {
            Assert.True(k8sEnvoySections.TryGetValue(key, out string? section), $"Missing '{key}' in envoy-configmap.yaml.");
            Assert.Contains("connect_timeout:", section!, StringComparison.Ordinal);
            Assert.Contains("circuit_breakers:", section!, StringComparison.Ordinal);
            Assert.Contains("port_value: 15021", section!, StringComparison.Ordinal);
        }

        string k8sEdge = k8sEnvoySections["envoy-edge.yaml"];
        Assert.Contains("local_reply_config:", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("outlier_detection:", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("type: STRICT_DNS", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("/v1/Account/", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("/v1/GatewayHealth/", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("/api/v1/", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("sso-controller-headless", k8sEdge, StringComparison.Ordinal);
        Assert.Contains("account-service-headless", k8sEdge, StringComparison.Ordinal);

        string k8sSso = k8sEnvoySections["envoy-sso.yaml"];
        Assert.Contains("outlier_detection:", k8sSso, StringComparison.Ordinal);
        Assert.Contains("account-service-headless", k8sSso, StringComparison.Ordinal);
        Assert.Contains("tracker-service-headless", k8sSso, StringComparison.Ordinal);

        string k8sAccount = k8sEnvoySections["envoy-account.yaml"];
        Assert.Contains("outlier_detection:", k8sAccount, StringComparison.Ordinal);
        Assert.Contains("tracker-service-headless", k8sAccount, StringComparison.Ordinal);

        // TrackerService K8s Envoy config must have ZERO AccountService cluster/coupling
        string k8sTracker = k8sEnvoySections["envoy-tracker.yaml"];
        Assert.DoesNotContain("accountservice", k8sTracker, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("account-service", k8sTracker, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> SplitConfigMapDataSections(string configMapYaml)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] lines = configMapYaml.Split(["\r\n", "\n"], StringSplitOptions.None);
        string? currentKey = null;
        var currentLines = new List<string>();

        foreach (string line in lines)
        {
            Match keyMatch = Regex.Match(line, @"^  ([a-zA-Z0-9_.-]+\.yaml):\s*\|\s*$");
            if (keyMatch.Success)
            {
                if (currentKey is not null)
                {
                    sections[currentKey] = string.Join('\n', currentLines);
                }

                currentKey = keyMatch.Groups[1].Value;
                currentLines.Clear();
                continue;
            }

            if (currentKey is not null)
            {
                currentLines.Add(line);
            }
        }

        if (currentKey is not null)
        {
            sections[currentKey] = string.Join('\n', currentLines);
        }

        return sections;
    }

    [Fact]
    public void V3ContractPackaging_MustPackOnlySharedContracts_NeverInternalDomainOrStorageAdapters()
    {
        string v3Root = FindV3RepoRoot();
        string parent = Directory.GetParent(v3Root)?.FullName ?? v3Root;

        // 1. All 4 repos' Directory.Build.targets must guard <IsPackable> so explicit <IsPackable>false</IsPackable> wins.
        string[] targetsFiles =
        [
            Path.Combine(parent, "NpOn.Core", "Directory.Build.targets"),
            Path.Combine(parent, "NpOn.Core.Infras", "Directory.Build.targets"),
            Path.Combine(parent, "NpOn.Platform", "Directory.Build.targets"),
            Path.Combine(v3Root, "Directory.Build.targets")
        ];
        foreach (string targetsPath in targetsFiles.Where(File.Exists))
        {
            string xml = File.ReadAllText(targetsPath);
            Assert.Contains("<IsPackable Condition=\"'$(IsPackable)' == ''\">true</IsPackable>", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("<IsPackable>true</IsPackable>", xml, StringComparison.Ordinal);
        }

        // 2. Internal domain, storage adapter, shared infra, and CLI tools must explicitly opt out of packing.
        string[] mustNotPack =
        [
            "src/Services/Account/Contract/NpOn.AccountServiceDomain/NpOn.AccountServiceDomain.csproj",
            "src/Services/Account/StorageAdapter/NpOn.AccountStorageAdapter/NpOn.AccountStorageAdapter.csproj",
            "src/Services/Tracker/Contract/NpOn.TrackerServiceDomain/NpOn.TrackerServiceDomain.csproj",
            "src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/NpOn.TrackerStorageAdapter.csproj",
            "src/Shared/NpOn.EdgeAuth.RabbitMq/NpOn.EdgeAuth.RabbitMq.csproj",
            "src/Shared/NpOn.LocalQueryCatalog/NpOn.LocalQueryCatalog.csproj",
            "tools/NpOn.ProtoExporter/NpOn.ProtoExporter.csproj"
        ];
        foreach (string relPath in mustNotPack)
        {
            string fullPath = Path.Combine(v3Root, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing expected project: {fullPath}");
            string xml = File.ReadAllText(fullPath);
            Assert.Contains("<IsPackable>false</IsPackable>", xml, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Exactly the 10 Shared Service Contract libraries (5 Account + 5 Tracker) are packable libraries in V3.
        string[] expectedPackableContracts =
        [
            "src/Services/Account/Contract/NpOn.AccountServiceCommand/NpOn.AccountServiceCommand.csproj",
            "src/Services/Account/Contract/NpOn.AccountServiceReadModel/NpOn.AccountServiceReadModel.csproj",
            "src/Services/Account/Definitions/NpOn.AccountEnum/NpOn.AccountEnum.csproj",
            "src/Services/Account/Definitions/NpOn.ShareAccountConstant/NpOn.ShareAccountConstant.csproj",
            "src/Services/Account/Service/NpOn.IAccountService/NpOn.IAccountService.csproj",
            "src/Services/Tracker/Contract/NpOn.TrackerServiceCommand/NpOn.TrackerServiceCommand.csproj",
            "src/Services/Tracker/Contract/NpOn.TrackerServiceReadModel/NpOn.TrackerServiceReadModel.csproj",
            "src/Services/Tracker/Definitions/NpOn.TrackerConstant/NpOn.TrackerConstant.csproj",
            "src/Services/Tracker/Definitions/NpOn.TrackerEnum/NpOn.TrackerEnum.csproj",
            "src/Services/Tracker/Service/NpOn.ITrackerService/NpOn.ITrackerService.csproj"
        ];

        var actualPackable = new List<string>();
        foreach (string csproj in EnumerateSourceFiles(v3Root, ".csproj"))
        {
            string xml = File.ReadAllText(csproj);
            if (xml.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Regex.IsMatch(xml, @"<OutputType>\s*Exe\s*</OutputType>", RegexOptions.IgnoreCase))
                continue;
            if (Regex.IsMatch(xml, @"<IsPackable>\s*false\s*</IsPackable>", RegexOptions.IgnoreCase))
                continue;
            string rel = Path.GetRelativePath(v3Root, csproj).Replace('\\', '/');
            actualPackable.Add(rel);
        }

        actualPackable.Sort(StringComparer.Ordinal);
        string[] sortedExpected = expectedPackableContracts.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(sortedExpected, actualPackable);
    }
}
