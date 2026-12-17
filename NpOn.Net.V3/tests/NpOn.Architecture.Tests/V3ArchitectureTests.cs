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
    }

    [Fact]
    public void TrackerService_MustHaveZeroAccountServiceCoupling()
    {
        string v3Root = FindV3RepoRoot();
        string trackerDir = Path.Combine(v3Root, "src", "Services", "Tracker");
        foreach (string file in EnumerateSourceFiles(trackerDir, ".cs", ".csproj", ".yaml", ".yml"))
        {
            string content = File.ReadAllText(file);
            Assert.False(
                content.Contains("NpOn.IAccountService", StringComparison.OrdinalIgnoreCase),
                $"Tracker must not reference NpOn.IAccountService: {file}");
            Assert.False(
                content.Contains("ServiceUrls:Account", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("ServiceUrls__Account", StringComparison.OrdinalIgnoreCase),
                $"Tracker must not configure ServiceUrls Account coupling: {file}");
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
            typeof(SensitiveDataMasker).Assembly
        ];

        foreach (Assembly asm in platformAssemblies)
        {
            foreach (AssemblyName referenced in asm.GetReferencedAssemblies())
            {
                string name = referenced.Name ?? string.Empty;
                Assert.False(name.StartsWith("NpOn.Data.", StringComparison.OrdinalIgnoreCase) &&
                             !name.Equals("NpOn.Data.Abstractions", StringComparison.OrdinalIgnoreCase),
                    $"NpOn.Platform ({asm.GetName().Name}) must not reference Core.Infras provider {name}.");
                Assert.False(name.StartsWith("NpOn.Messaging.", StringComparison.OrdinalIgnoreCase) &&
                             !name.Equals("NpOn.Messaging.Abstractions", StringComparison.OrdinalIgnoreCase),
                    $"NpOn.Platform ({asm.GetName().Name}) must not reference Core.Infras provider {name}.");
                Assert.False(name.StartsWith("NpOn.Saga.", StringComparison.OrdinalIgnoreCase),
                    $"NpOn.Platform ({asm.GetName().Name}) must not reference Core.Infras adapter {name}.");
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
}
