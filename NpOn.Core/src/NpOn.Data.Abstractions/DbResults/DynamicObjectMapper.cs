using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;

namespace Common.Extensions.NpOn.ICommonDb.DbResults;

/// <summary>
/// Dynamic IL Emit mapper converting flat row buffers directly into typed objects without per-row reflection.
/// </summary>
public static class DynamicObjectMapper
{
    private static readonly ConcurrentDictionary<(Type TargetType, string Signature), Delegate> MapperCache = new();

    public static Func<NpOnWrapperResult, int, T> GetOrCreateRowMapper<T>(IReadOnlyList<string> columnNames)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(columnNames);
        string signature = string.Join('|', columnNames);
        return (Func<NpOnWrapperResult, int, T>)MapperCache.GetOrAdd(
            (typeof(T), signature),
            _ => CompileMapper<T>(columnNames));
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

        Dictionary<string, PropertyInfo> props = targetType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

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
