using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;

namespace Common.Extensions.NpOn.ICommonDb.DbResults;

/// <summary>
/// Dynamic IL Emit mapper converting flat row buffers directly into typed objects without per-row reflection.
/// </summary>
public static class DynamicObjectMapper
{
    // L1 zero-alloc per-T reference cache keyed by columnNames object identity
    private static class RefCache<T> where T : class, new()
    {
        public sealed class MruEntry(IReadOnlyList<string> columns, Func<NpOnWrapperResult, int, T> mapper)
        {
            public readonly WeakReference<IReadOnlyList<string>> ColumnsRef = new(columns);
            public readonly Func<NpOnWrapperResult, int, T> Mapper = mapper;
        }

        public static MruEntry? LastEntry;
        public static readonly ConditionalWeakTable<IReadOnlyList<string>, Func<NpOnWrapperResult, int, T>> Table = new();
    }

    // L2 structural cache keyed by length-prefixed collision-free schema signature
    private static readonly ConcurrentDictionary<(Type TargetType, string Signature), Delegate> MapperCache = new();

    public static Func<NpOnWrapperResult, int, T> GetOrCreateRowMapper<T>(IReadOnlyList<string> columnNames)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(columnNames);

        var last = Volatile.Read(ref RefCache<T>.LastEntry);
        if (last != null && last.ColumnsRef.TryGetTarget(out var lastColumns) && ReferenceEquals(lastColumns, columnNames))
        {
            return last.Mapper;
        }

        return GetOrCreateRowMapperSlow<T>(columnNames);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Func<NpOnWrapperResult, int, T> GetOrCreateRowMapperSlow<T>(IReadOnlyList<string> columnNames)
        where T : class, new()
    {
        if (RefCache<T>.Table.TryGetValue(columnNames, out var cached))
        {
            Volatile.Write(ref RefCache<T>.LastEntry, new RefCache<T>.MruEntry(columnNames, cached));
            return cached;
        }

        string signature = BuildSignature(columnNames);
        var mapper = (Func<NpOnWrapperResult, int, T>)MapperCache.GetOrAdd(
            (typeof(T), signature),
            static (_, cols) => CompileMapper<T>(cols),
            columnNames);

        RefCache<T>.Table.AddOrUpdate(columnNames, mapper);
        Volatile.Write(ref RefCache<T>.LastEntry, new RefCache<T>.MruEntry(columnNames, mapper));
        return mapper;
    }

    private static string BuildSignature(IReadOnlyList<string> columnNames)
    {
        var sb = new StringBuilder(columnNames.Count * 16);
        for (int i = 0; i < columnNames.Count; i++)
        {
            string col = columnNames[i] ?? string.Empty;
            sb.Append(col.Length).Append(':').Append(col).Append('|');
        }
        return sb.ToString();
    }

    public static int CachedMapperCount => MapperCache.Count;

    private static Func<NpOnWrapperResult, int, T> CompileMapper<T>(IReadOnlyList<string> columnNames)
        where T : class, new()
    {
        Type targetType = typeof(T);
        ConstructorInfo ctor = targetType.GetConstructor(Type.EmptyTypes)
            ?? throw new InvalidOperationException($"{targetType.FullName} must have a parameterless constructor.");

        MethodInfo getValueMethod = typeof(NpOnWrapperResult).GetMethod(
            nameof(NpOnWrapperResult.GetFlatValue),
            [typeof(int), typeof(int)])!;
        MethodInfo getTypeFromHandleMethod = typeof(Type).GetMethod(
            nameof(Type.GetTypeFromHandle),
            [typeof(RuntimeTypeHandle)])!;
        MethodInfo convertDbValueMethod = typeof(NpOnTypeConverter).GetMethod(
            nameof(NpOnTypeConverter.ConvertDbValue))!;

        var method = new DynamicMethod(
            $"NpOn_Map_{targetType.Name}_{Guid.NewGuid():N}",
            targetType,
            [typeof(NpOnWrapperResult), typeof(int)],
            targetType.Module,
            skipVisibility: true);

        ILGenerator il = method.GetILGenerator();
        LocalBuilder instanceLocal = il.DeclareLocal(targetType);

        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stloc, instanceLocal);

        var props = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyInfo p in targetType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.CanWrite && p.GetSetMethod(nonPublic: true) != null)
            {
                props.TryAdd(p.Name, p);
            }
        }

        for (int col = 0; col < columnNames.Count; col++)
        {
            string normalized = columnNames[col].Replace("_", string.Empty, StringComparison.Ordinal);
            if (!props.TryGetValue(columnNames[col], out PropertyInfo? prop) &&
                !props.TryGetValue(normalized, out prop))
            {
                continue;
            }

            MethodInfo? setter = prop.GetSetMethod(nonPublic: true);
            if (setter is null) continue;

            Label skipNull = il.DefineLabel();
            LocalBuilder valLocal = il.DeclareLocal(typeof(object));

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, col);
            il.Emit(OpCodes.Call, getValueMethod);
            il.Emit(OpCodes.Stloc, valLocal);

            il.Emit(OpCodes.Ldloc, valLocal);
            il.Emit(OpCodes.Brfalse, skipNull);

            il.Emit(OpCodes.Ldloc, valLocal);
            il.Emit(OpCodes.Isinst, typeof(DBNull));
            il.Emit(OpCodes.Brtrue, skipNull);

            il.Emit(OpCodes.Ldloc, instanceLocal);

            Type propType = prop.PropertyType;
            Type targetMemberType = Nullable.GetUnderlyingType(propType) ?? propType;

            if (targetMemberType == typeof(string))
            {
                Label convertStr = il.DefineLabel();
                Label setProp = il.DefineLabel();

                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Isinst, typeof(string));
                il.Emit(OpCodes.Brfalse_S, convertStr);

                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Castclass, typeof(string));
                il.Emit(OpCodes.Br_S, setProp);

                il.MarkLabel(convertStr);
                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Call, typeof(Convert).GetMethod(nameof(Convert.ToString), [typeof(object)])!);

                il.MarkLabel(setProp);
            }
            else if (targetMemberType.IsValueType && !targetMemberType.IsEnum)
            {
                Label convertFallback = il.DefineLabel();
                Label setProp = il.DefineLabel();

                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Isinst, targetMemberType);
                il.Emit(OpCodes.Brfalse_S, convertFallback);

                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Unbox_Any, propType);
                il.Emit(OpCodes.Br_S, setProp);

                il.MarkLabel(convertFallback);
                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Ldtoken, targetMemberType);
                il.Emit(OpCodes.Call, getTypeFromHandleMethod);
                il.Emit(OpCodes.Call, convertDbValueMethod);
                il.Emit(OpCodes.Unbox_Any, propType);

                il.MarkLabel(setProp);
            }
            else
            {
                il.Emit(OpCodes.Ldloc, valLocal);
                il.Emit(OpCodes.Ldtoken, targetMemberType);
                il.Emit(OpCodes.Call, getTypeFromHandleMethod);
                il.Emit(OpCodes.Call, convertDbValueMethod);
                il.Emit(propType.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, propType);
            }

            il.Emit(OpCodes.Callvirt, setter);

            il.MarkLabel(skipNull);
        }

        il.Emit(OpCodes.Ldloc, instanceLocal);
        il.Emit(OpCodes.Ret);

        return method.CreateDelegate<Func<NpOnWrapperResult, int, T>>();
    }
}
