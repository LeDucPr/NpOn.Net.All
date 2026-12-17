using System.Data;
using System.Diagnostics;
using System.Globalization;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Blocks;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Newtonsoft.Json;
using Xunit.Abstractions;

namespace NpOn.Core.Tests;

public enum ETestAccountStatus
{
    Unactive = 0,
    Active = 1
}

[Flags]
public enum ETestPermission
{
    None = 0,
    Read = 1,
    Administrator = 1 << 10
}

public abstract record TestBaseReadModelRecord : BaseCtrl
{
    public override Dictionary<string, string>? FieldMap { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public long TotalRow { get; set; }
    public string ProtectedAuditTag { get; protected set; } = "default-tag";

    protected override void FieldMapper()
    {
        FieldMap ??= new();
    }
}

public sealed record TestAccountRecord : TestBaseReadModelRecord
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string? FullName { get; set; }
    public string? PhoneNumber { get; set; }
    public ETestPermission? Permission { get; set; }
    public string? Email { get; set; }
    public ETestAccountStatus Status { get; set; }

    protected override void FieldMapper()
    {
        FieldMap ??= new();
        FieldMap.Add(nameof(Id), "id");
        FieldMap.Add(nameof(UserName), "username");
        FieldMap.Add(nameof(Password), "password");
        FieldMap.Add(nameof(FullName), "full_name");
        FieldMap.Add(nameof(Email), "email");
        FieldMap.Add(nameof(PhoneNumber), "phone_number");
        FieldMap.Add(nameof(Permission), "permission");
        FieldMap.Add(nameof(Status), "status");
        FieldMap.Add(nameof(CreatedAt), "created_at");
        FieldMap.Add(nameof(UpdatedAt), "updated_at");
        FieldMap.Add(nameof(TotalRow), "total_row");
    }
}

public class MockRowWrapper : INpOnRowWrapper
{
    private readonly Dictionary<string, INpOnCell> _cells;

    public MockRowWrapper(Dictionary<string, INpOnCell> cells)
    {
        _cells = cells;
    }

    public IReadOnlyDictionary<string, INpOnCell> GetRowWrapper() => _cells;
}

public class MockVectorTableWrapper : INpOnTableWrapper, INpOnWrapperResult
{
    public IReadOnlyList<NpOnDataPage>? Pages { get; }
    public IReadOnlyDictionary<string, int>? NameToIndexMap { get; }
    public IReadOnlyDictionary<int, INpOnRowWrapper?> RowWrappers => new Dictionary<int, INpOnRowWrapper?>();
    public INpOnCollectionWrapper CollectionWrappers => throw new NotImplementedException();
    public bool Status { get; set; } = true;
    public long QueryTimeMilliseconds { get; set; } = 1;

    public MockVectorTableWrapper(
        IReadOnlyList<NpOnDataPage> pages,
        IReadOnlyDictionary<string, int> nameToIndexMap)
    {
        Pages = pages;
        NameToIndexMap = nameToIndexMap;
    }

    public void Dispose() { }
    public void SetSuccess() => Status = true;
    public INpOnWrapperResult SetFail(EDbError error) { Status = false; return this; }
    public INpOnWrapperResult SetFail(string errorString) { Status = false; return this; }
    public INpOnWrapperResult SetFail(Exception ex) { Status = false; return this; }
}

public class MockTableWrapper : INpOnSuperTableWrapper
{
    private readonly List<INpOnRowWrapper> _rows;
    public bool Status { get; set; } = true;
    public long QueryTimeMilliseconds { get; set; } = 1;

    public MockTableWrapper(List<INpOnRowWrapper> rows)
    {
        _rows = rows;
    }

    public IReadOnlyDictionary<int, INpOnRowWrapper?> RowWrappers =>
        _rows.Select((r, i) => new KeyValuePair<int, INpOnRowWrapper?>(i, r))
             .ToDictionary(k => k.Key, v => v.Value);

    public INpOnCollectionWrapper CollectionWrappers => throw new NotImplementedException();

    public void Dispose() { }
    public void SetSuccess() => Status = true;
    public INpOnWrapperResult SetFail(EDbError error) { Status = false; return this; }
    public INpOnWrapperResult SetFail(string errorString) { Status = false; return this; }
    public INpOnWrapperResult SetFail(Exception ex) { Status = false; return this; }
}

[Collection("DriverGcBenchmarks")]
public class ILEmitZeroAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void JsonModeWithCache_DynamicSerializer_ShouldSerializeCorrectly()
    {
        var testObj = new TestAccountRecord
        {
            Id = Guid.NewGuid(),
            UserName = "test_user",
            Password = "hashed_password",
            FullName = "Test User Fullname",
            Email = "test@npon.vn",
            PhoneNumber = "0987654321",
            Status = ETestAccountStatus.Active,
            Permission = ETestPermission.Administrator
        };

        var jsonWithNulls = JsonModeWithCache.ToJsonAsNull(testObj);
        var jsonWithoutNulls = JsonModeWithCache.ToJson(testObj);

        Assert.NotNull(jsonWithNulls);
        Assert.Contains("test_user", jsonWithNulls);
        Assert.Contains("test@npon.vn", jsonWithNulls);

        Assert.NotNull(jsonWithoutNulls);
        Assert.Contains("test_user", jsonWithoutNulls);
    }

    [Fact]
    public void DynamicObjectMapper_ILEmit_ShouldMapRowWrapperToObjectWithoutReflection()
    {
        var expectedId = Guid.NewGuid();
        var cells = new Dictionary<string, INpOnCell>
        {
            ["id"] = new NpOnCell<Guid>(expectedId, DbType.Guid, "uuid", true),
            ["username"] = new NpOnCell<string>("leduc", DbType.String, "varchar"),
            ["password"] = new NpOnCell<string>("secret_pass", DbType.String, "varchar"),
            ["full_name"] = new NpOnCell<string>("Le Duc", DbType.String, "varchar"),
            ["email"] = new NpOnCell<string>("leduc@example.com", DbType.String, "varchar"),
            ["phone_number"] = new NpOnCell<string>("0912345678", DbType.String, "varchar"),
            ["status"] = new NpOnCell<int>((int)ETestAccountStatus.Active, DbType.Int32, "int4"),
            ["permission"] = new NpOnCell<int>((int)ETestPermission.Administrator, DbType.Int32, "int4")
        };

        var row = new MockRowWrapper(cells);
        var table = new MockTableWrapper([row]);

        var results = table.ToList<TestAccountRecord>();

        Assert.NotNull(results);
        Assert.Single(results!);

        var model = results![0];
        Assert.Equal(expectedId, model.Id);
        Assert.Equal("leduc", model.UserName);
        Assert.Equal("secret_pass", model.Password);
        Assert.Equal("Le Duc", model.FullName);
        Assert.Equal("leduc@example.com", model.Email);
        Assert.Equal("0912345678", model.PhoneNumber);
        Assert.Equal(ETestAccountStatus.Active, model.Status);
        Assert.Equal(ETestPermission.Administrator, model.Permission);
    }

    [Fact]
    public void DynamicObjectMapper_ILEmit_NullValues_ShouldBeHandledSafely()
    {
        var expectedId = Guid.NewGuid();
        var cells = new Dictionary<string, INpOnCell>
        {
            ["id"] = new NpOnCell<Guid>(expectedId, DbType.Guid, "uuid", true),
            ["username"] = new NpOnCell<string>("null_test", DbType.String, "varchar"),
            ["password"] = new NpOnCell<string>("pass123", DbType.String, "varchar"),
            ["full_name"] = new NpOnCell<string>(null, DbType.String, "varchar"),
            ["email"] = new NpOnCell<string>(null, DbType.String, "varchar"),
            ["status"] = new NpOnCell<int>((int)ETestAccountStatus.Unactive, DbType.Int32, "int4")
        };

        var row = new MockRowWrapper(cells);
        var table = new MockTableWrapper([row]);

        var results = table.ToList<TestAccountRecord>();

        Assert.NotNull(results);
        Assert.Single(results!);
        var model = results![0];
        Assert.Equal("null_test", model.UserName);
        Assert.Null(model.FullName);
        Assert.Null(model.Email);
        Assert.Equal(ETestAccountStatus.Unactive, model.Status);
    }

    [Fact]
    public void DynamicObjectMapper_VectorizedPages_ShouldMapWithZeroBoxing()
    {
        var expectedId = Guid.NewGuid();
        var idBlock = new GuidBlock(1);
        idBlock.Buffer[0] = expectedId;

        var userBlock = new StringBlock(1);
        userBlock.Buffer[0] = "vector_user";

        var passBlock = new StringBlock(1);
        passBlock.Buffer[0] = "vector_pass";

        var statusBlock = new Int32Block(1);
        statusBlock.Buffer[0] = (int)ETestAccountStatus.Active;

        var nameMap = new Dictionary<string, int>
        {
            ["id"] = 0,
            ["username"] = 1,
            ["password"] = 2,
            ["status"] = 3
        };

        var page = new NpOnDataPage(
            1, [idBlock, userBlock, passBlock, statusBlock], nameMap);

        var table = new MockVectorTableWrapper([page], nameMap);

        var results = table.ToList<TestAccountRecord>();

        Assert.NotNull(results);
        Assert.Single(results!);
        var model = results![0];
        Assert.Equal(expectedId, model.Id);
        Assert.Equal("vector_user", model.UserName);
        Assert.Equal("vector_pass", model.Password);
        Assert.Equal(ETestAccountStatus.Active, model.Status);

        page.Dispose();
    }

    public class BaseJsonInheritanceModel
    {
        public string BaseName { get; set; } = string.Empty;
        public string HiddenSecret { get; set; } = string.Empty;
        public virtual int Version { get; set; }
    }

    public class DerivedJsonInheritanceModel : BaseJsonInheritanceModel
    {
        public string DerivedTag { get; set; } = string.Empty;

        [JsonIgnore]
        public new string HiddenSecret { get; set; } = string.Empty;

        public override int Version { get; set; }
        public string ProtectedSetterProp { get; protected set; } = "initial";
        public int this[int index] => index;
    }

    [Fact]
    public void JsonModeWithCache_InheritedProperties_ProtectedSet_And_JsonIgnore_ShouldRoundTripSafely()
    {
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var account = new TestAccountRecord
        {
            Id = Guid.NewGuid(),
            UserName = "inherited_user",
            Password = "pw",
            FullName = "Inherited FullName",
            Email = "inh@npon.vn",
            Status = ETestAccountStatus.Active,
            Permission = ETestPermission.Administrator,
            CreatedAt = now,
            UpdatedAt = now,
            TotalRow = 42
        };

        string accountJson = JsonModeWithCache.ToJson(account);
        Assert.Contains("\"CreatedAt\"", accountJson);
        Assert.Contains("\"UpdatedAt\"", accountJson);
        Assert.Contains("\"TotalRow\":42", accountJson);
        Assert.Contains("\"UserName\":\"inherited_user\"", accountJson);

        var roundTrippedAccount = JsonModeWithCache.FromJson<TestAccountRecord>(accountJson);
        Assert.NotNull(roundTrippedAccount);
        Assert.Equal(account.Id, roundTrippedAccount!.Id);
        Assert.Equal("inherited_user", roundTrippedAccount.UserName);
        Assert.Equal(42, roundTrippedAccount.TotalRow);
        Assert.Equal(now, roundTrippedAccount.CreatedAt);
        Assert.Equal("default-tag", roundTrippedAccount.ProtectedAuditTag);

        var derived = new DerivedJsonInheritanceModel
        {
            BaseName = "base-ok",
            HiddenSecret = "should-not-serialize",
            Version = 7,
            DerivedTag = "derived-ok"
        };

        string derivedJson = JsonModeWithCache.ToJsonAsNull(derived)!;
        Assert.Contains("\"BaseName\":\"base-ok\"", derivedJson);
        Assert.Contains("\"DerivedTag\":\"derived-ok\"", derivedJson);
        Assert.Contains("\"Version\":7", derivedJson);
        Assert.DoesNotContain("HiddenSecret", derivedJson);

        Assert.True(JsonModeWithCache.TryFromJson<DerivedJsonInheritanceModel>(derivedJson, out var parsedDerived));
        Assert.NotNull(parsedDerived);
        Assert.Equal("base-ok", parsedDerived!.BaseName);
        Assert.Equal("derived-ok", parsedDerived.DerivedTag);
        Assert.Equal(7, parsedDerived.Version);
        Assert.Equal(string.Empty, parsedDerived.HiddenSecret);
        Assert.Equal("initial", parsedDerived.ProtectedSetterProp);
    }

    public interface IStructProp
    {
        int Id { get; set; }
    }

    public struct PlainStruct : IStructProp
    {
        public int Id { get; set; }
        public int A { get; set; }
        public string? B { get; set; }
        public bool Flag { get; set; }
        public int? NullableInt { get; set; }
    }

    public struct CtorStruct : IStructProp
    {
        public CtorStruct()
        {
            Id = 1;
            A = 10;
            B = "init";
            Flag = true;
            NullableInt = 99;
        }

        public int Id { get; set; }
        public int A { get; set; }
        public string? B { get; set; }
        public bool Flag { get; set; }
        public int? NullableInt { get; set; }
    }

    public class GrandParentJsonIgnoreModel
    {
        [JsonIgnore]
        public virtual string BaseIgnoredVirtual { get; set; } = "secret-virtual";

        [JsonIgnore]
        public string ShadowedBaseSecret { get; set; } = "shadowed-base";

        public string NormalProp { get; set; } = "normal";
    }

    public class ChildJsonIgnoreOverrideModel : GrandParentJsonIgnoreModel
    {
        public override string BaseIgnoredVirtual { get; set; } = "override-secret";
        public new string ShadowedBaseSecret { get; set; } = "visible-new";
    }

    public class NullValueTypeHandlingModel
    {
        public int IntProp { get; set; } = 42;
        public bool BoolProp { get; set; } = true;
        public Guid GuidProp { get; set; } = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public ETestAccountStatus EnumProp { get; set; } = ETestAccountStatus.Active;
        public int? NullableInt { get; set; } = 77;
        public string? StringProp { get; set; } = "non-null";
    }

    [Fact]
    public void JsonModeWithCache_Structs_Plain_Ctor_Interface_And_10kGen2Zero_ShouldRoundTripCleanly()
    {
        var plain = new PlainStruct { Id = 7, A = 55, B = "plain", Flag = true, NullableInt = 12 };
        string plainJson = JsonModeWithCache.ToJson(plain);
        Assert.Contains("\"Id\":7", plainJson);
        Assert.Contains("\"A\":55", plainJson);
        Assert.Contains("\"B\":\"plain\"", plainJson);

        string plainJsonNulls = JsonModeWithCache.ToJsonAsNull(new PlainStruct { Id = 3, A = 9, B = null })!;
        Assert.Contains("\"B\":null", plainJsonNulls);

        var parsedPlain = JsonModeWithCache.FromJson<PlainStruct>(plainJson);
        Assert.Equal(7, parsedPlain.Id);
        Assert.Equal(55, parsedPlain.A);
        Assert.Equal("plain", parsedPlain.B);
        Assert.True(parsedPlain.Flag);
        Assert.Equal(12, parsedPlain.NullableInt);

        var ctorStruct = new CtorStruct { Id = 8, A = 77, B = "ctor-struct", Flag = false, NullableInt = 21 };
        string ctorJson = JsonModeWithCache.ToJson(ctorStruct);
        Assert.Contains("\"Id\":8", ctorJson);
        Assert.Contains("\"A\":77", ctorJson);
        Assert.Contains("\"B\":\"ctor-struct\"", ctorJson);

        var parsedCtor = JsonModeWithCache.FromJson<CtorStruct>(ctorJson);
        Assert.Equal(8, parsedCtor.Id);
        Assert.Equal(77, parsedCtor.A);
        Assert.Equal("ctor-struct", parsedCtor.B);
        Assert.False(parsedCtor.Flag);
        Assert.Equal(21, parsedCtor.NullableInt);

        var partialCtor = JsonModeWithCache.FromJson<CtorStruct>("{\"A\":123}");
        Assert.Equal(1, partialCtor.Id);
        Assert.Equal(123, partialCtor.A);
        Assert.Equal("init", partialCtor.B);
        Assert.True(partialCtor.Flag);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int gen2Before = GC.CollectionCount(2);
        for (int i = 0; i < 10_000; i++)
        {
            var pJson = JsonModeWithCache.ToJson(plain);
            var pObj = JsonModeWithCache.FromJson<PlainStruct>(pJson);
            var cJson = JsonModeWithCache.ToJson(ctorStruct);
            var cObj = JsonModeWithCache.FromJson<CtorStruct>(cJson);
            if (pObj.A != 55 || cObj.A != 77)
                throw new InvalidOperationException("Struct round-trip mismatch");
        }
        int gen2Delta = GC.CollectionCount(2) - gen2Before;
        Assert.Equal(0, gen2Delta);
    }

    [Fact]
    public void JsonModeWithCache_VirtualOverrideJsonIgnore_Vs_NewShadow_ShouldMatchNewtonsoftBehavior()
    {
        var model = new ChildJsonIgnoreOverrideModel
        {
            BaseIgnoredVirtual = "must-stay-hidden",
            ShadowedBaseSecret = "must-be-serialized",
            NormalProp = "ok"
        };

        string newtonsoftJson = JsonConvert.SerializeObject(model);
        string cachedJson = JsonModeWithCache.ToJson(model);
        string cachedJsonWithNulls = JsonModeWithCache.ToJsonAsNull(model)!;

        Assert.DoesNotContain("BaseIgnoredVirtual", newtonsoftJson);
        Assert.DoesNotContain("BaseIgnoredVirtual", cachedJson);
        Assert.DoesNotContain("BaseIgnoredVirtual", cachedJsonWithNulls);

        Assert.Contains("\"ShadowedBaseSecret\":\"must-be-serialized\"", newtonsoftJson);
        Assert.Contains("\"ShadowedBaseSecret\":\"must-be-serialized\"", cachedJson);
        Assert.Contains("\"ShadowedBaseSecret\":\"must-be-serialized\"", cachedJsonWithNulls);
        Assert.Contains("\"NormalProp\":\"ok\"", cachedJson);

        var deserialized = JsonModeWithCache.FromJson<ChildJsonIgnoreOverrideModel>(
            "{\"BaseIgnoredVirtual\":\"injected\",\"ShadowedBaseSecret\":\"updated\",\"NormalProp\":\"n2\"}");
        Assert.NotNull(deserialized);
        Assert.Equal("override-secret", deserialized!.BaseIgnoredVirtual);
        Assert.Equal("updated", deserialized.ShadowedBaseSecret);
        Assert.Equal("n2", deserialized.NormalProp);
    }

    [Fact]
    public void JsonModeWithCache_ExplicitJsonNullForNonNullableValueTypes_ShouldNotThrowAndPreserveDefaults()
    {
        const string jsonWithNulls =
            "{\"IntProp\":null,\"BoolProp\":null,\"GuidProp\":null,\"EnumProp\":null,\"NullableInt\":null,\"StringProp\":null}";

        var classModel = JsonModeWithCache.FromJson<NullValueTypeHandlingModel>(jsonWithNulls);
        Assert.NotNull(classModel);
        Assert.Equal(42, classModel!.IntProp);
        Assert.True(classModel.BoolProp);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), classModel.GuidProp);
        Assert.Equal(ETestAccountStatus.Active, classModel.EnumProp);
        Assert.Null(classModel.NullableInt);
        Assert.Null(classModel.StringProp);

        const string structNullJson =
            "{\"Id\":null,\"A\":null,\"B\":null,\"Flag\":null,\"NullableInt\":null}";

        var plain = JsonModeWithCache.FromJson<PlainStruct>(structNullJson);
        Assert.Equal(0, plain.Id);
        Assert.Equal(0, plain.A);
        Assert.False(plain.Flag);
        Assert.Null(plain.B);
        Assert.Null(plain.NullableInt);

        var ctor = JsonModeWithCache.FromJson<CtorStruct>(structNullJson);
        Assert.Equal(1, ctor.Id);
        Assert.Equal(10, ctor.A);
        Assert.True(ctor.Flag);
        Assert.Null(ctor.B);
        Assert.Null(ctor.NullableInt);
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void DynamicObjectMapper_ILEmit_10000Iterations_ToListTestAccountRecord_ShouldExceed10kOpsAndZeroGen2Leak()
    {
        const int iterations = 10_000;
        var expectedId = Guid.CreateVersion7();
        var cells = new Dictionary<string, INpOnCell>
        {
            ["id"] = new NpOnCell<Guid>(expectedId, DbType.Guid, "uuid", true),
            ["username"] = new NpOnCell<string>("bench_user", DbType.String, "varchar"),
            ["password"] = new NpOnCell<string>("bench_pass", DbType.String, "varchar"),
            ["full_name"] = new NpOnCell<string>("Bench User", DbType.String, "varchar"),
            ["email"] = new NpOnCell<string>("bench@npon.vn", DbType.String, "varchar"),
            ["phone_number"] = new NpOnCell<string>("0901234567", DbType.String, "varchar"),
            ["status"] = new NpOnCell<int>((int)ETestAccountStatus.Active, DbType.Int32, "int4"),
            ["permission"] = new NpOnCell<int>((int)ETestPermission.Administrator, DbType.Int32, "int4")
        };

        var row = new MockRowWrapper(cells);
        var table = new MockTableWrapper([row]);

        for (int i = 0; i < 200; i++)
        {
            var w = table.ToList<TestAccountRecord>();
            if (w == null || w.Count != 1) throw new InvalidOperationException("Warmup failed");
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            var mapped = table.ToList<TestAccountRecord>();
            if (mapped == null || mapped.Count != 1 || mapped[0]!.Id != expectedId)
                throw new InvalidOperationException("DynamicObjectMapper IL Emit mismatch during 10k benchmark");
        }
        sw.Stop();

        long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        int gen0Delta = GC.CollectionCount(0) - gen0Before;
        int gen1Delta = GC.CollectionCount(1) - gen1Before;
        int gen2Delta = GC.CollectionCount(2) - gen2Before;
        double opsPerSec = iterations / Math.Max(0.0001, sw.Elapsed.TotalSeconds);

        string benchLine = string.Create(
            CultureInfo.InvariantCulture,
            $"[BENCH] Suite=DynamicObjectMapper_ToList_TestAccountRecord Iterations={iterations} OpsPerSec={opsPerSec:F0} Gen0={gen0Delta} Gen1={gen1Delta} Gen2={gen2Delta} ExactAllocBytes={allocDelta}");
        output.WriteLine(benchLine);

        Assert.Equal(0, gen2Delta);
        Assert.True(opsPerSec > 10_000, $"Expected > 10,000 ops/sec, got {opsPerSec:F0}");
    }

    public sealed record PageCoercionTestModel
    {
        public int? Count { get; set; }
        public long? WideId { get; set; }
        public Guid RefGuid { get; set; }
        public ETestAccountStatus StatusFromString { get; set; }
        public ETestAccountStatus? NullableStatusFromInt { get; set; }
        public DateTime? CreatedFromString { get; set; }
        public JsonPayloadDto? Payload { get; set; }
        public int? MaskedNullInt { get; set; }
    }

    public sealed record JsonPayloadDto
    {
        public string Key { get; set; } = string.Empty;
        public int Value { get; set; }
    }

    public sealed record StringEnumTestModel
    {
        public ETestAccountStatus Status { get; set; }
        public ETestAccountStatus? OptionalStatus { get; set; }
    }

    [Fact]
    public void ILEmit_PageAndRowMappers_ShouldCoerceNullableNumericWidths_StringEnums_AndNullMasks()
    {
        var countBlock = new Int64Block(2);
        countBlock.Buffer[0] = 42L;
        countBlock.Buffer[1] = 99L;

        var wideBlock = new Int32Block(2, hasNulls: true);
        wideBlock.Buffer[0] = 77;
        wideBlock.NullMask![1] = true;

        var expectedGuid = Guid.NewGuid();
        var guidStrBlock = new StringBlock(2);
        guidStrBlock.Buffer[0] = expectedGuid.ToString();
        guidStrBlock.Buffer[1] = expectedGuid.ToString();

        var statusStrBlock = new StringBlock(2);
        statusStrBlock.Buffer[0] = "Active";
        statusStrBlock.Buffer[1] = "Unactive";

        var intEnumBlock = new Int64Block(2, hasNulls: true);
        intEnumBlock.Buffer[0] = (long)ETestAccountStatus.Active;
        intEnumBlock.NullMask![1] = true;

        var dateStrBlock = new StringBlock(2);
        dateStrBlock.Buffer[0] = "2026-12-08T10:20:30Z";
        dateStrBlock.Buffer[1] = null;

        var jsonBlock = new StringBlock(2);
        jsonBlock.Buffer[0] = "{\"Key\":\"k1\",\"Value\":123}";
        jsonBlock.Buffer[1] = null;

        var nullMaskedBlock = new Int64Block(2, hasNulls: true);
        nullMaskedBlock.NullMask![0] = true;
        nullMaskedBlock.Buffer[1] = 55L;

        var nameMap = new Dictionary<string, int>
        {
            ["Count"] = 0,
            ["WideId"] = 1,
            ["RefGuid"] = 2,
            ["StatusFromString"] = 3,
            ["NullableStatusFromInt"] = 4,
            ["CreatedFromString"] = 5,
            ["Payload"] = 6,
            ["MaskedNullInt"] = 7
        };

        using var page = new NpOnDataPage(
            2,
            [countBlock, wideBlock, guidStrBlock, statusStrBlock, intEnumBlock, dateStrBlock, jsonBlock, nullMaskedBlock],
            nameMap);
        var vecTable = new MockVectorTableWrapper([page], nameMap);

        var coerced = vecTable.ToList<PageCoercionTestModel>();
        Assert.NotNull(coerced);
        Assert.Equal(2, coerced!.Count);

        Assert.Equal(42, coerced[0].Count);
        Assert.Equal(77L, coerced[0].WideId);
        Assert.Equal(expectedGuid, coerced[0].RefGuid);
        Assert.Equal(ETestAccountStatus.Active, coerced[0].StatusFromString);
        Assert.Equal(ETestAccountStatus.Active, coerced[0].NullableStatusFromInt);
        Assert.NotNull(coerced[0].CreatedFromString);
        Assert.NotNull(coerced[0].Payload);
        Assert.Equal("k1", coerced[0].Payload!.Key);
        Assert.Equal(123, coerced[0].Payload!.Value);
        Assert.Null(coerced[0].MaskedNullInt);

        Assert.Equal(99, coerced[1].Count);
        Assert.Null(coerced[1].WideId);
        Assert.Equal(ETestAccountStatus.Unactive, coerced[1].StatusFromString);
        Assert.Null(coerced[1].NullableStatusFromInt);
        Assert.Null(coerced[1].CreatedFromString);
        Assert.Null(coerced[1].Payload);
        Assert.Equal(55, coerced[1].MaskedNullInt);

        var rowTable = new MockTableWrapper([
            new MockRowWrapper(new Dictionary<string, INpOnCell>
            {
                ["Status"] = new NpOnCell<string>("Active", DbType.String, "varchar"),
                ["OptionalStatus"] = new NpOnCell<string>("Unactive", DbType.String, "varchar")
            })
        ]);
        var mappedRow = rowTable.ToList<StringEnumTestModel>();
        Assert.NotNull(mappedRow);
        Assert.Single(mappedRow!);
        Assert.Equal(ETestAccountStatus.Active, mappedRow![0].Status);
        Assert.Equal(ETestAccountStatus.Unactive, mappedRow[0].OptionalStatus);
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void PageObjectMapper_ILEmit_10000Iterations_ExactMatch_ShouldAchieveZeroGen2AndExceed10kOps()
    {
        const int iterations = 10_000;
        var expectedId = Guid.NewGuid();
        var idBlock = new GuidBlock(1);
        idBlock.Buffer[0] = expectedId;
        var userBlock = new StringBlock(1);
        userBlock.Buffer[0] = "page_bench";
        var passBlock = new StringBlock(1);
        passBlock.Buffer[0] = "pw";
        var statusBlock = new Int32Block(1);
        statusBlock.Buffer[0] = (int)ETestAccountStatus.Active;

        var nameMap = new Dictionary<string, int>
        {
            ["id"] = 0, ["username"] = 1, ["password"] = 2, ["status"] = 3
        };
        using var page = new NpOnDataPage(
            1, [idBlock, userBlock, passBlock, statusBlock], nameMap);
        var table = new MockVectorTableWrapper([page], nameMap);

        for (int i = 0; i < 200; i++)
            _ = table.ToList<TestAccountRecord>();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            var res = table.ToList<TestAccountRecord>();
            if (res == null || res.Count != 1 || res[0].Id != expectedId)
                throw new InvalidOperationException("PageObjectMapper mismatch");
        }
        sw.Stop();
        long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        int gen0Delta = GC.CollectionCount(0) - gen0Before;
        int gen1Delta = GC.CollectionCount(1) - gen1Before;
        int gen2Delta = GC.CollectionCount(2) - gen2Before;
        double opsPerSec = iterations / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[BENCH] Suite=PageObjectMapper_ToList_TestAccountRecord Iterations={iterations} OpsPerSec={opsPerSec:F0} Gen0={gen0Delta} Gen1={gen1Delta} Gen2={gen2Delta} ExactAllocBytes={allocDelta}"));

        Assert.Equal(0, gen2Delta);
        Assert.True(opsPerSec > 10_000, $"Expected > 10,000 ops/sec, got {opsPerSec:F0}");
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void VectorPage_ToList_100kSingleRowIterations_ShouldProduceZeroGen2Gc()
    {
        const int iterations = 100_000;
        var expectedId = Guid.NewGuid();
        var idBlock = new GuidBlock(1);
        idBlock.Buffer[0] = expectedId;
        var userBlock = new StringBlock(1);
        userBlock.Buffer[0] = "p5_100k_user";
        var passBlock = new StringBlock(1);
        passBlock.Buffer[0] = "pw";
        var statusBlock = new Int32Block(1);
        statusBlock.Buffer[0] = (int)ETestAccountStatus.Active;

        var nameMap = new Dictionary<string, int>
        {
            ["id"] = 0, ["username"] = 1, ["password"] = 2, ["status"] = 3
        };
        using var page = new NpOnDataPage(
            1, [idBlock, userBlock, passBlock, statusBlock], nameMap);
        var table = new MockVectorTableWrapper([page], nameMap);

        for (int i = 0; i < 500; i++)
            _ = table.ToList<TestAccountRecord>();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int gen2Before = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            var res = table.ToList<TestAccountRecord>();
            if (res == null || res.Count != 1 || res[0].Id != expectedId)
                throw new InvalidOperationException("VectorPage 100k mismatch");
        }
        sw.Stop();

        int gen2Delta = GC.CollectionCount(2) - gen2Before;
        double opsPerSec = iterations / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
        output.WriteLine($"VectorPage_ToList_100k: {opsPerSec:F0} ops/s, Gen2={gen2Delta}");

        Assert.Equal(0, gen2Delta);
        Assert.True(opsPerSec > 10_000, $"Expected > 10,000 ops/sec, got {opsPerSec:F0}");
    }
}
