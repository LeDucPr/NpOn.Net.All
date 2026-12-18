using System.Collections;
using System.Reflection;
using System.Runtime.Serialization;
using System.ServiceModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Controllers.NpOn.SSO.InterfaceGrpcControllers;
using Controllers.NpOn.SSO.Requests;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceDomain.Domains;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceReadModel.ReadModels;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using NpOn.Grpc.Contracts;
using ProtoBuf;

namespace NpOn.Architecture.Tests;

/// <summary>
/// Automated Code-First gRPC Expand-and-Contract immutability guard.
/// Verifies that all <c>[ServiceContract]</c> operations and all <c>[DataContract]</c>/<c>[ProtoContract]</c>
/// field orders and wire categories match <c>Contracts/grpc-contract-snapshot.json</c> with zero breaking mutations.
/// </summary>
public sealed class GrpcExpandAndContractGuardTests
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static Assembly[] GetContractAssemblies() =>
    [
        typeof(IAuthenticationService).Assembly,      // NpOn.IAccountService
        typeof(ITrackerLogService).Assembly,          // NpOn.ITrackerService
        typeof(IAccountGrpcController).Assembly,      // NpOn.SSO (gateway gRPC contract + DataContract DTOs)
        typeof(AccountLoginQuery).Assembly,           // NpOn.AccountServiceCommand
        typeof(Account).Assembly,                     // NpOn.AccountServiceDomain
        typeof(AccountLoginRModel).Assembly,          // NpOn.AccountServiceReadModel
        typeof(TrackerLogAddCommand).Assembly,        // NpOn.TrackerServiceCommand
        typeof(SystemLog).Assembly,                   // NpOn.TrackerServiceDomain
        typeof(SystemLogRModel).Assembly,             // NpOn.TrackerServiceReadModel
        typeof(CommonResponse).Assembly               // NpOn.Grpc
    ];

    private static string GetSnapshotPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NpOn.Net.V3.slnx")))
            {
                return Path.Combine(
                    dir.FullName,
                    "tests",
                    "NpOn.Architecture.Tests",
                    "Contracts",
                    "grpc-contract-snapshot.json");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate NpOn.Net.V3.slnx root directory.");
    }

    [Fact]
    public void SnapshotFile_MatchesCurrentCodeFirstContracts_WithZeroBreakingDrift()
    {
        string snapshotPath = GetSnapshotPath();
        Assert.True(
            File.Exists(snapshotPath),
            $"Missing Code-First gRPC baseline snapshot at '{snapshotPath}'.");

        string json = File.ReadAllText(snapshotPath);
        GrpcContractSnapshot? baseline = JsonSerializer.Deserialize<GrpcContractSnapshot>(json, SnapshotJsonOptions);
        Assert.NotNull(baseline);

        GrpcContractSnapshot current = CaptureCurrentContractSnapshot(GetContractAssemblies());

        // Sanity: verify critical contracts are actually present in both baseline and current snapshot
        Assert.Contains(current.ServiceOperations, o => o.ServiceName.EndsWith("IAuthenticationService", StringComparison.Ordinal) && o.OperationName == "Login");
        Assert.Contains(current.ServiceOperations, o => o.ServiceName.EndsWith("ITrackerLogService", StringComparison.Ordinal) && o.OperationName == "PushLogs");
        Assert.Contains(current.Contracts, c => c.TypeName == typeof(AccountLoginQuery).FullName);
        Assert.Contains(current.Contracts, c => c.TypeName == typeof(AccountLoginRModel).FullName);
        Assert.Contains(current.Contracts, c => c.TypeName == typeof(TrackerLogAddCommand).FullName);
        Assert.Contains(current.Contracts, c => c.TypeName == typeof(AccountLoginRequest).FullName);
        Assert.Contains(current.Contracts, c => c.TypeName == typeof(CommonResponse).FullName);

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline!, current);
        Assert.True(
            violations.Count == 0,
            "Code-First gRPC Expand-and-Contract violations detected:" +
            Environment.NewLine +
            string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Guard_WhenSnapshottedFieldOrderIsRenumbered_RejectsWithClearError()
    {
        GrpcContractSnapshot baseline = CreateSyntheticBaseline();
        GrpcContractSnapshot mutated = CloneSnapshot(baseline);

        ContractDtoSnapshot dto = mutated.Contracts[0];
        dto.Members[0] = dto.Members[0] with { Order = 99 };

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline, mutated);
        Assert.Contains(violations, static v => v.Contains("RENUMBERED ORDER", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_WhenSnapshottedFieldWireTypeChanges_RejectsWithClearError()
    {
        GrpcContractSnapshot baseline = CreateSyntheticBaseline();
        GrpcContractSnapshot mutated = CloneSnapshot(baseline);

        ContractDtoSnapshot dto = mutated.Contracts[0];
        dto.Members[1] = dto.Members[1] with { WireCategory = GrpcWireCategory.LengthDelimited };

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline, mutated);
        Assert.Contains(violations, static v => v.Contains("WIRE TYPE MISMATCH", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_WhenDeletedOrderIsReusedForNewField_RejectsWithClearError()
    {
        GrpcContractSnapshot baseline = CreateSyntheticBaseline();
        GrpcContractSnapshot mutated = CloneSnapshot(baseline);

        ContractDtoSnapshot dto = mutated.Contracts[0];
        // Delete Order=1 ("AccountKey") and reuse Order=1 for a different member ("TenantCode")
        dto.Members[0] = dto.Members[0] with { MemberName = "TenantCode" };

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline, mutated);
        Assert.Contains(violations, static v => v.Contains("REUSED DELETED ORDER", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_WhenSnapshottedOperationIsDeleted_RejectsWithClearError()
    {
        GrpcContractSnapshot baseline = CreateSyntheticBaseline();
        GrpcContractSnapshot mutated = CloneSnapshot(baseline);

        mutated.ServiceOperations.RemoveAt(0);

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline, mutated);
        Assert.Contains(violations, static v => v.Contains("DELETED/RENAMED OPERATION", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_WhenDuplicateOrNonPositiveOrderAdded_RejectsWithClearError()
    {
        GrpcContractSnapshot baseline = CreateSyntheticBaseline();
        GrpcContractSnapshot mutated = CloneSnapshot(baseline);

        ContractDtoSnapshot dto = mutated.Contracts[0];
        dto.Members.Add(new ContractMemberSnapshot(Order: 0, MemberName: "InvalidZeroOrder", WireCategory: GrpcWireCategory.Varint));
        dto.Members.Add(new ContractMemberSnapshot(Order: 1, MemberName: "DuplicateOrder", WireCategory: GrpcWireCategory.LengthDelimited));

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline, mutated);
        Assert.Contains(violations, static v => v.Contains("positive Order > 0", StringComparison.Ordinal));
        Assert.Contains(violations, static v => v.Contains("Duplicate Order=1", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_WhenValidAdditiveFieldAndParallelV2OperationAdded_Passes()
    {
        GrpcContractSnapshot baseline = CreateSyntheticBaseline();
        GrpcContractSnapshot evolved = CloneSnapshot(baseline);

        // Step 1 (Expand): add new additive Order=3 field and new parallel ExecuteV2 operation
        evolved.Contracts[0].Members.Add(
            new ContractMemberSnapshot(Order: 3, MemberName: "RegionCode", WireCategory: GrpcWireCategory.LengthDelimited));
        evolved.ServiceOperations.Add(
            new ServiceOperationSnapshot(
                ServiceName: "NpOn.Test.SampleService",
                OperationName: "ExecuteV2",
                RequestTypeName: "NpOn.Test.SampleRequest",
                ResponseTypeName: "NpOn.Test.SampleResponse"));

        IReadOnlyList<string> violations = ValidateAgainstSnapshot(baseline, evolved);
        Assert.Empty(violations);
    }

    // =========================================================================
    // Snapshot Capture & Validation Engine
    // =========================================================================

    public static GrpcContractSnapshot CaptureCurrentContractSnapshot(params Assembly[] assemblies)
    {
        var serviceOperations = new List<ServiceOperationSnapshot>();
        var seenOperations = new HashSet<string>(StringComparer.Ordinal);
        var contracts = new List<ContractDtoSnapshot>();
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);
        var structuralErrors = new List<string>();

        foreach (Assembly assembly in assemblies.Distinct())
        {
            foreach (Type type in GetLoadableTypes(assembly))
            {
                if (!type.IsPublic && !type.IsNestedPublic)
                    continue;

                if (type.IsInterface && type.GetCustomAttribute<ServiceContractAttribute>(inherit: false) is { } serviceAttr)
                {
                    string serviceName = !string.IsNullOrWhiteSpace(serviceAttr.Name)
                        ? serviceAttr.Name.Trim()
                        : type.FullName ?? type.Name;

                    foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        OperationContractAttribute? opAttr = method.GetCustomAttribute<OperationContractAttribute>(inherit: false);
                        if (opAttr is null)
                            continue;

                        string operationName = !string.IsNullOrWhiteSpace(opAttr.Name)
                            ? opAttr.Name.Trim()
                            : StripAsyncSuffix(method.Name);

                        string opKey = $"{serviceName}/{operationName}";
                        if (!seenOperations.Add(opKey))
                            continue;

                        string requestType = method.GetParameters() is { Length: > 0 } parameters
                            ? string.Join(", ", parameters.Select(static p => FormatTypeName(p.ParameterType)))
                            : "void";
                        string responseType = FormatTypeName(method.ReturnType);

                        serviceOperations.Add(new ServiceOperationSnapshot(
                            serviceName,
                            operationName,
                            requestType,
                            responseType));
                    }

                    continue;
                }

                if ((type.IsClass || type.IsValueType) &&
                    (type.GetCustomAttribute<DataContractAttribute>(inherit: false) is not null ||
                     type.GetCustomAttribute<ProtoContractAttribute>(inherit: false) is not null))
                {
                    string typeName = type.FullName ?? type.Name;
                    if (!seenTypes.Add(typeName))
                        continue;

                    List<ContractMemberSnapshot> members = ExtractDeclaredMembers(type, structuralErrors);
                    contracts.Add(new ContractDtoSnapshot(typeName, members));
                }
            }
        }

        serviceOperations.Sort(static (a, b) =>
        {
            int c = StringComparer.Ordinal.Compare(a.ServiceName, b.ServiceName);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.OperationName, b.OperationName);
        });

        contracts.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.TypeName, b.TypeName));

        return new GrpcContractSnapshot(serviceOperations, contracts, structuralErrors);
    }

    public static IReadOnlyList<string> ValidateAgainstSnapshot(
        GrpcContractSnapshot baseline,
        GrpcContractSnapshot current)
    {
        var violations = new List<string>(current.StructuralErrors);

        // 1. Validate additive discipline on ALL current DTOs (positive unique Order > 0)
        foreach (ContractDtoSnapshot dto in current.Contracts)
        {
            var seenOrders = new HashSet<int>();
            foreach (ContractMemberSnapshot member in dto.Members)
            {
                if (member.Order <= 0)
                {
                    violations.Add(
                        $"[BREAKING: INVALID ORDER] '{dto.TypeName}.{member.MemberName}' has Order={member.Order}. Additive discipline requires positive Order > 0.");
                }

                if (!seenOrders.Add(member.Order))
                {
                    violations.Add(
                        $"[BREAKING: DUPLICATE ORDER] '{dto.TypeName}' defines Duplicate Order={member.Order} (including '{member.MemberName}').");
                }
            }
        }

        // 2. Validate [ServiceContract] operations: no silent deletion or rename
        var currentOps = current.ServiceOperations.ToDictionary(
            static o => $"{o.ServiceName}/{o.OperationName}",
            StringComparer.Ordinal);

        foreach (ServiceOperationSnapshot baseOp in baseline.ServiceOperations)
        {
            string key = $"{baseOp.ServiceName}/{baseOp.OperationName}";
            if (!currentOps.TryGetValue(key, out ServiceOperationSnapshot? curOp))
            {
                violations.Add(
                    $"[BREAKING: DELETED/RENAMED OPERATION] Snapshotted RPC '{baseOp.ServiceName}.{baseOp.OperationName}' is missing. Use 3-step Expand-and-Contract (deprecate + verify 0 traffic before removal).");
                continue;
            }

            if (!string.Equals(baseOp.RequestTypeName, curOp.RequestTypeName, StringComparison.Ordinal) ||
                !string.Equals(baseOp.ResponseTypeName, curOp.ResponseTypeName, StringComparison.Ordinal))
            {
                violations.Add(
                    $"[BREAKING: CHANGED RPC SIGNATURE] '{baseOp.ServiceName}.{baseOp.OperationName}' changed from ({baseOp.RequestTypeName}) -> {baseOp.ResponseTypeName} to ({curOp.RequestTypeName}) -> {curOp.ResponseTypeName}. Add a parallel v2 operation instead.");
            }
        }

        // 3. Validate [DataContract]/[ProtoContract] member Order & WireCategory immutability
        var currentDtos = current.Contracts.ToDictionary(static c => c.TypeName, StringComparer.Ordinal);
        foreach (ContractDtoSnapshot baseDto in baseline.Contracts)
        {
            if (!currentDtos.TryGetValue(baseDto.TypeName, out ContractDtoSnapshot? curDto))
            {
                violations.Add(
                    $"[BREAKING: DELETED/RENAMED CONTRACT DTO] Snapshotted contract type '{baseDto.TypeName}' no longer exists.");
                continue;
            }

            var byOrder = new Dictionary<int, ContractMemberSnapshot>();
            var byName = new Dictionary<string, ContractMemberSnapshot>(StringComparer.Ordinal);
            foreach (ContractMemberSnapshot curMember in curDto.Members)
            {
                byOrder.TryAdd(curMember.Order, curMember);
                byName.TryAdd(curMember.MemberName, curMember);
            }

            foreach (ContractMemberSnapshot baseMember in baseDto.Members)
            {
                if (!byOrder.TryGetValue(baseMember.Order, out ContractMemberSnapshot? curAtOrder))
                {
                    if (byName.TryGetValue(baseMember.MemberName, out ContractMemberSnapshot? movedMember))
                    {
                        violations.Add(
                            $"[BREAKING: RENUMBERED ORDER] '{baseDto.TypeName}.{baseMember.MemberName}' moved from Order={baseMember.Order} to Order={movedMember.Order}.");
                    }
                    else
                    {
                        violations.Add(
                            $"[BREAKING: DELETED FIELD] '{baseDto.TypeName}.{baseMember.MemberName}' (Order={baseMember.Order}, Wire={baseMember.WireCategory}) was deleted.");
                    }

                    continue;
                }

                if (!string.Equals(curAtOrder.MemberName, baseMember.MemberName, StringComparison.Ordinal))
                {
                    violations.Add(
                        $"[BREAKING: REUSED DELETED ORDER] '{baseDto.TypeName}' Order={baseMember.Order} was '{baseMember.MemberName}' and cannot be reused for '{curAtOrder.MemberName}'.");
                    continue;
                }

                if (curAtOrder.WireCategory != baseMember.WireCategory)
                {
                    violations.Add(
                        $"[BREAKING: WIRE TYPE MISMATCH] '{baseDto.TypeName}.{baseMember.MemberName}' (Order={baseMember.Order}) changed WireCategory from '{baseMember.WireCategory}' to '{curAtOrder.WireCategory}'.");
                }
            }
        }

        return violations;
    }

    private static List<ContractMemberSnapshot> ExtractDeclaredMembers(Type type, List<string> structuralErrors)
    {
        var members = new List<ContractMemberSnapshot>();
        const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance;

        foreach (MemberInfo member in type.GetMembers(flags))
        {
            Type? memberType = member switch
            {
                PropertyInfo p => p.PropertyType,
                FieldInfo f => f.FieldType,
                _ => null
            };
            if (memberType is null)
                continue;

            DataMemberAttribute? dataMember = member.GetCustomAttribute<DataMemberAttribute>(inherit: false);
            ProtoMemberAttribute? protoMember = member.GetCustomAttribute<ProtoMemberAttribute>(inherit: false);

            if (dataMember is null && protoMember is null)
                continue;

            int order;
            if (dataMember is not null && protoMember is not null)
            {
                if (dataMember.Order != protoMember.Tag)
                {
                    structuralErrors.Add(
                        $"[BREAKING: ATTRIBUTE ORDER MISMATCH] '{type.FullName}.{member.Name}' has DataMember(Order={dataMember.Order}) != ProtoMember({protoMember.Tag}).");
                }

                order = protoMember.Tag;
            }
            else if (dataMember is not null)
            {
                order = dataMember.Order;
            }
            else
            {
                order = protoMember!.Tag;
            }

            GrpcWireCategory wireCategory = ClassifyWireCategory(memberType, protoMember?.DataFormat ?? DataFormat.Default);
            members.Add(new ContractMemberSnapshot(order, member.Name, wireCategory));
        }

        members.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        return members;
    }

    private static GrpcWireCategory ClassifyWireCategory(Type rawType, DataFormat dataFormat)
    {
        Type type = Nullable.GetUnderlyingType(rawType) ?? rawType;

        if (type == typeof(string) ||
            type == typeof(byte[]) ||
            type == typeof(ReadOnlyMemory<byte>) ||
            type == typeof(Memory<byte>) ||
            type == typeof(Uri))
        {
            return GrpcWireCategory.LengthDelimited;
        }

        if (IsDictionaryType(type))
            return GrpcWireCategory.Map;

        if (IsRepeatedType(type))
            return GrpcWireCategory.Repeated;

        if (type == typeof(float))
            return GrpcWireCategory.Fixed32;

        if (type == typeof(double))
            return GrpcWireCategory.Fixed64;

        if (dataFormat == DataFormat.FixedSize)
        {
            if (type == typeof(int) || type == typeof(uint))
                return GrpcWireCategory.Fixed32;
            if (type == typeof(long) || type == typeof(ulong))
                return GrpcWireCategory.Fixed64;
        }

        if (type.IsEnum ||
            type == typeof(bool) ||
            type == typeof(byte) ||
            type == typeof(sbyte) ||
            type == typeof(short) ||
            type == typeof(ushort) ||
            type == typeof(int) ||
            type == typeof(uint) ||
            type == typeof(long) ||
            type == typeof(ulong) ||
            type == typeof(char))
        {
            return GrpcWireCategory.Varint;
        }

        if (type == typeof(Guid) ||
            type == typeof(DateTime) ||
            type == typeof(DateTimeOffset) ||
            type == typeof(TimeSpan) ||
            type == typeof(decimal) ||
            type == typeof(DateOnly) ||
            type == typeof(TimeOnly))
        {
            return GrpcWireCategory.LengthDelimited;
        }

        return GrpcWireCategory.Message;
    }

    private static bool IsDictionaryType(Type type)
    {
        if (typeof(IDictionary).IsAssignableFrom(type))
            return true;

        if (type.IsInterface && type.IsGenericType)
        {
            Type genericDef = type.GetGenericTypeDefinition();
            if (genericDef == typeof(IDictionary<,>) || genericDef == typeof(IReadOnlyDictionary<,>))
                return true;
        }

        foreach (Type iface in type.GetInterfaces())
        {
            if (!iface.IsGenericType)
                continue;
            Type genericDef = iface.GetGenericTypeDefinition();
            if (genericDef == typeof(IDictionary<,>) || genericDef == typeof(IReadOnlyDictionary<,>))
                return true;
        }

        return false;
    }

    private static bool IsRepeatedType(Type type)
    {
        if (type.IsArray)
            return true;

        if (type.IsInterface && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return true;

        return type.GetInterfaces().Any(static i =>
            i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
    }

    private static string StripAsyncSuffix(string methodName) =>
        methodName.EndsWith("Async", StringComparison.Ordinal) && methodName.Length > 5
            ? methodName[..^5]
            : methodName;

    private static string FormatTypeName(Type type)
    {
        if (!type.IsGenericType)
            return type.FullName ?? type.Name;

        string genericName = (type.GetGenericTypeDefinition().FullName ?? type.Name).Split('`')[0];
        string args = string.Join(", ", type.GetGenericArguments().Select(FormatTypeName));
        return $"{genericName}<{args}>";
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(static t => t is not null)!;
        }
    }

    private static GrpcContractSnapshot CreateSyntheticBaseline() => new(
        [
            new ServiceOperationSnapshot(
                "NpOn.Test.SampleService",
                "ExecuteV1",
                "NpOn.Test.SampleRequest",
                "NpOn.Test.SampleResponse")
        ],
        [
            new ContractDtoSnapshot(
                "NpOn.Test.SampleRequest",
                [
                    new ContractMemberSnapshot(1, "AccountKey", GrpcWireCategory.LengthDelimited),
                    new ContractMemberSnapshot(2, "TierLevel", GrpcWireCategory.Varint)
                ])
        ],
        []);

    private static GrpcContractSnapshot CloneSnapshot(GrpcContractSnapshot src) => new(
        [.. src.ServiceOperations],
        src.Contracts.Select(static c => new ContractDtoSnapshot(c.TypeName, [.. c.Members])).ToList(),
        [.. src.StructuralErrors]);

    public enum GrpcWireCategory
    {
        Varint,
        Fixed64,
        Fixed32,
        LengthDelimited,
        Message,
        Repeated,
        Map
    }

    public sealed record ContractMemberSnapshot(
        int Order,
        string MemberName,
        GrpcWireCategory WireCategory);

    public sealed record ContractDtoSnapshot(
        string TypeName,
        List<ContractMemberSnapshot> Members);

    public sealed record ServiceOperationSnapshot(
        string ServiceName,
        string OperationName,
        string RequestTypeName,
        string ResponseTypeName);

    public sealed record GrpcContractSnapshot(
        List<ServiceOperationSnapshot> ServiceOperations,
        List<ContractDtoSnapshot> Contracts,
        List<string> StructuralErrors);
}
