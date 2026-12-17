using System.Collections;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml;

namespace Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;

public static class NpOnTypeConverter
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static object? ConvertDbValue(object? dbVal, Type targetType)
    {
        if (dbVal == null || dbVal is DBNull)
        {
            return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
        }

        var underlyingType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        var srcType = dbVal.GetType();

        // Exact type match or assignable
        if (underlyingType.IsAssignableFrom(srcType))
        {
            return dbVal;
        }

        // Enum handling
        if (underlyingType.IsEnum)
        {
            if (dbVal is string enumStr)
                return Enum.Parse(underlyingType, enumStr, ignoreCase: true);

            var underlyingEnumType = Enum.GetUnderlyingType(underlyingType);
            var convertedNumber = Convert.ChangeType(dbVal, underlyingEnumType);
            return Enum.ToObject(underlyingType, convertedNumber);
        }

        // Guid
        if (underlyingType == typeof(Guid))
        {
            if (dbVal is string s) return Guid.Parse(s);
            if (dbVal is byte[] b && b.Length == 16) return new Guid(b);
        }

        // IPAddress (inet)
        if (underlyingType == typeof(IPAddress))
        {
            if (dbVal is IPAddress ip) return ip;
            if (dbVal is string ipStr) return IPAddress.Parse(ipStr);
            if (dbVal is byte[] ipBytes) return new IPAddress(ipBytes);
        }

        // BigInteger (varint)
        if (underlyingType == typeof(BigInteger))
        {
            if (dbVal is BigInteger bi) return bi;
            if (dbVal is byte[] biBytes) return new BigInteger(biBytes);
            if (dbVal is string biStr && BigInteger.TryParse(biStr, out var parsedBi)) return parsedBi;
            return new BigInteger(Convert.ToInt64(dbVal));
        }

        // String target
        if (underlyingType == typeof(string))
        {
            if (dbVal is ITuple tupleVal)
                return FormatTupleString(tupleVal);

            return dbVal.ToString();
        }

        // Date and Time types
        if (underlyingType == typeof(DateTime))
        {
            if (dbVal is DateTimeOffset dto) return dto.DateTime;
            if (dbVal is DateOnly dOnly) return dOnly.ToDateTime(TimeOnly.MinValue);
            return Convert.ToDateTime(dbVal);
        }

        if (underlyingType == typeof(DateTimeOffset))
        {
            if (dbVal is DateTime dt) return new DateTimeOffset(dt);
            if (dbVal is string s) return DateTimeOffset.Parse(s);
        }

        if (underlyingType == typeof(DateOnly))
        {
            if (dbVal is DateTime dt) return DateOnly.FromDateTime(dt);
            if (dbVal is string s) return DateOnly.Parse(s);
        }

        if (underlyingType == typeof(TimeOnly))
        {
            if (dbVal is TimeSpan ts) return TimeOnly.FromTimeSpan(ts);
            if (dbVal is string s) return TimeOnly.Parse(s);
        }

        if (underlyingType == typeof(TimeSpan))
        {
            if (dbVal is TimeSpan ts) return ts;
            if (dbVal is long ticks) return TimeSpan.FromTicks(ticks);
            if (dbVal is int intTicks) return TimeSpan.FromTicks(intTicks);
            if (dbVal is TimeOnly to) return to.ToTimeSpan();
            if (dbVal is string s)
            {
                if (string.IsNullOrWhiteSpace(s))
                    return TimeSpan.Zero;
                if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var parsedTs))
                    return parsedTs;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedTicks))
                    return TimeSpan.FromTicks(parsedTicks);
                if (TryParseIsoOrCqlDuration(s, out var parsedDuration))
                    return parsedDuration;

                return TimeSpan.Parse(s, CultureInfo.InvariantCulture);
            }
        }

        // ITuple / Tuple<...> / ValueTuple<...> mapping
        if (typeof(ITuple).IsAssignableFrom(underlyingType))
        {
            if (TryConvertTuple(dbVal, underlyingType, out var convertedTuple))
                return convertedTuple;
        }

        // Array mapping (T[])
        if (underlyingType.IsArray)
        {
            var elemType = underlyingType.GetElementType()!;
            if (dbVal is Array srcArray)
            {
                var newArr = Array.CreateInstance(elemType, srcArray.Length);
                for (int i = 0; i < srcArray.Length; i++)
                {
                    newArr.SetValue(ConvertDbValue(srcArray.GetValue(i), elemType), i);
                }
                return newArr;
            }

            if (dbVal is string jsonArrStr)
            {
                return JsonSerializer.Deserialize(jsonArrStr, underlyingType, DefaultJsonOptions);
            }
        }

        // Generic List / Collection mapping (List<T>, IList<T>, IReadOnlyList<T>)
        if (underlyingType.IsGenericType &&
            (underlyingType.GetGenericTypeDefinition() == typeof(List<>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(IList<>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
        {
            var elemType = underlyingType.GetGenericArguments()[0];
            var listType = typeof(List<>).MakeGenericType(elemType);
            var list = (IList)Activator.CreateInstance(listType)!;

            if (dbVal is IEnumerable srcEnum && dbVal is not string)
            {
                foreach (var item in srcEnum)
                {
                    list.Add(ConvertDbValue(item, elemType));
                }
                return list;
            }

            if (dbVal is string jsonListStr)
            {
                return JsonSerializer.Deserialize(jsonListStr, listType, DefaultJsonOptions);
            }
        }

        // Generic Set mapping (ISet<T>, HashSet<T>, IReadOnlySet<T>)
        if (underlyingType.IsGenericType &&
            (underlyingType.GetGenericTypeDefinition() == typeof(ISet<>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(HashSet<>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(IReadOnlySet<>)))
        {
            var elemType = underlyingType.GetGenericArguments()[0];
            var setType = typeof(HashSet<>).MakeGenericType(elemType);
            var set = Activator.CreateInstance(setType)!;
            var addMethod = setType.GetMethod("Add", [elemType]);

            if (dbVal is IEnumerable srcEnum && dbVal is not string)
            {
                foreach (var item in srcEnum)
                {
                    addMethod?.Invoke(set, [ConvertDbValue(item, elemType)]);
                }
                return set;
            }

            if (dbVal is string jsonSetStr)
            {
                return JsonSerializer.Deserialize(jsonSetStr, setType, DefaultJsonOptions);
            }
        }

        // Generic Dictionary mapping (Dictionary<K,V>, IDictionary<K,V>, IReadOnlyDictionary<K,V>)
        if (underlyingType.IsGenericType &&
            (underlyingType.GetGenericTypeDefinition() == typeof(Dictionary<,>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(IDictionary<,>) ||
             underlyingType.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
        {
            var keyType = underlyingType.GetGenericArguments()[0];
            var valType = underlyingType.GetGenericArguments()[1];
            var dictType = typeof(Dictionary<,>).MakeGenericType(keyType, valType);
            var dict = (IDictionary)Activator.CreateInstance(dictType)!;

            if (dbVal is IDictionary srcDict)
            {
                foreach (DictionaryEntry entry in srcDict)
                {
                    var convertedKey = ConvertDbValue(entry.Key, keyType)!;
                    var convertedVal = ConvertDbValue(entry.Value, valType);
                    dict.Add(convertedKey, convertedVal);
                }
                return dict;
            }

            if (dbVal is string jsonDictStr)
            {
                return JsonSerializer.Deserialize(jsonDictStr, dictType, DefaultJsonOptions);
            }
        }

        // JSON / JSONB -> Complex Object / Record / Class
        if (underlyingType.IsClass && underlyingType != typeof(string))
        {
            if (dbVal is string jsonStr)
            {
                return JsonSerializer.Deserialize(jsonStr, underlyingType, DefaultJsonOptions);
            }

            if (dbVal is JsonDocument jsonDoc)
            {
                return jsonDoc.Deserialize(underlyingType, DefaultJsonOptions);
            }

            if (dbVal is JsonElement jsonElem)
            {
                return jsonElem.Deserialize(underlyingType, DefaultJsonOptions);
            }
        }

        // Primitive conversions
        try
        {
            return Convert.ChangeType(dbVal, underlyingType);
        }
        catch
        {
            return dbVal;
        }
    }

    private static string FormatTupleString(ITuple tuple)
    {
        if (tuple.Length == 0)
            return "()";

        string[] parts = new string[tuple.Length];
        for (int i = 0; i < tuple.Length; i++)
        {
            object? item = tuple[i];
            parts[i] = item is ITuple nested ? FormatTupleString(nested) : item?.ToString() ?? string.Empty;
        }

        return $"({string.Join(", ", parts)})";
    }

    private static bool TryConvertTuple(object dbVal, Type targetTupleType, out object? result)
    {
        result = null;
        if (!TryExtractTupleElements(dbVal, out object?[]? sourceElements))
            return false;

        if (targetTupleType == typeof(ITuple))
        {
            result = CreateUntypedTuple(sourceElements!);
            return true;
        }

        if (!targetTupleType.IsGenericType)
            return false;

        result = ConstructTypedTuple(targetTupleType, sourceElements!, 0);
        return true;
    }

    private static bool TryExtractTupleElements(object dbVal, out object?[]? elements)
    {
        if (dbVal is ITuple tuple)
        {
            elements = new object?[tuple.Length];
            for (int i = 0; i < tuple.Length; i++)
                elements[i] = tuple[i];
            return true;
        }

        if (dbVal is IList list)
        {
            elements = new object?[list.Count];
            for (int i = 0; i < list.Count; i++)
                elements[i] = list[i];
            return true;
        }

        if (dbVal is IEnumerable enumerable && dbVal is not string)
        {
            var items = new List<object?>();
            foreach (object? item in enumerable)
                items.Add(item);
            elements = items.ToArray();
            return true;
        }

        if (dbVal is JsonElement jsonElem && jsonElem.ValueKind == JsonValueKind.Array)
        {
            int len = jsonElem.GetArrayLength();
            elements = new object?[len];
            for (int i = 0; i < len; i++)
                elements[i] = jsonElem[i];
            return true;
        }

        if (dbVal is string str)
        {
            string trimmed = str.Trim();
            if (trimmed.StartsWith('['))
            {
                JsonElement[]? arr = JsonSerializer.Deserialize<JsonElement[]>(trimmed, DefaultJsonOptions);
                if (arr is not null)
                {
                    elements = new object?[arr.Length];
                    for (int i = 0; i < arr.Length; i++)
                        elements[i] = arr[i];
                    return true;
                }
            }

            if (trimmed.StartsWith('(') && trimmed.EndsWith(')'))
            {
                string inner = trimmed[1..^1];
                elements = string.IsNullOrWhiteSpace(inner)
                    ? []
                    : SplitTopLevelTupleText(inner);
                return true;
            }
        }

        elements = null;
        return false;
    }

    private static object?[] SplitTopLevelTupleText(string inner)
    {
        var parts = new List<object?>();
        int depth = 0;
        int start = 0;

        for (int i = 0; i < inner.Length; i++)
        {
            char ch = inner[i];
            if (ch is '(' or '[' or '{')
                depth++;
            else if (ch is ')' or ']' or '}')
                depth--;
            else if (ch == ',' && depth == 0)
            {
                parts.Add(inner[start..i].Trim());
                start = i + 1;
            }
        }

        parts.Add(inner[start..].Trim());
        return parts.ToArray();
    }

    private static object ConstructTypedTuple(Type tupleType, object?[] sourceElements, int offset)
    {
        Type[] genArgs = tupleType.GetGenericArguments();
        object?[] ctorArgs = new object?[genArgs.Length];

        for (int i = 0; i < genArgs.Length; i++)
        {
            Type argType = genArgs[i];
            if (i == 7 && genArgs.Length == 8 && typeof(ITuple).IsAssignableFrom(argType))
            {
                ctorArgs[i] = ConstructTypedTuple(argType, sourceElements, offset + i);
            }
            else
            {
                int srcIdx = offset + i;
                object? rawVal = srcIdx < sourceElements.Length ? sourceElements[srcIdx] : null;
                if (rawVal is JsonElement je)
                    rawVal = ExtractJsonElementValue(je);
                ctorArgs[i] = ConvertDbValue(rawVal, argType);
            }
        }

        var ctor = tupleType.GetConstructor(genArgs)
            ?? throw new InvalidOperationException($"No matching tuple constructor found for {tupleType.FullName}.");
        return ctor.Invoke(ctorArgs);
    }

    private static object? ExtractJsonElementValue(JsonElement je) => je.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => je.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when je.TryGetInt64(out long l) => l,
        JsonValueKind.Number => je.GetDouble(),
        _ => je
    };

    private static ITuple CreateUntypedTuple(object?[] elements) => elements.Length switch
    {
        0 => ValueTuple.Create(),
        1 => new Tuple<object?>(elements[0]),
        2 => Tuple.Create(elements[0], elements[1]),
        3 => Tuple.Create(elements[0], elements[1], elements[2]),
        4 => Tuple.Create(elements[0], elements[1], elements[2], elements[3]),
        5 => Tuple.Create(elements[0], elements[1], elements[2], elements[3], elements[4]),
        6 => Tuple.Create(elements[0], elements[1], elements[2], elements[3], elements[4], elements[5]),
        7 => Tuple.Create(elements[0], elements[1], elements[2], elements[3], elements[4], elements[5], elements[6]),
        _ => (ITuple)typeof(Tuple).GetMethods()
            .First(m => m.Name == nameof(Tuple.Create) && m.GetParameters().Length == 8)
            .MakeGenericMethod(
                typeof(object), typeof(object), typeof(object), typeof(object),
                typeof(object), typeof(object), typeof(object),
                CreateUntypedTuple(elements[7..]).GetType())
            .Invoke(null, [
                elements[0], elements[1], elements[2], elements[3],
                elements[4], elements[5], elements[6], CreateUntypedTuple(elements[7..])
            ])!
    };

    private static bool TryParseIsoOrCqlDuration(string input, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        ReadOnlySpan<char> span = input.AsSpan().Trim();
        if (span.IsEmpty)
            return false;

        if (span[0] == 'P' || (span.Length >= 2 && span[0] == '-' && span[1] == 'P'))
        {
            try
            {
                result = XmlConvert.ToTimeSpan(span.ToString());
                return true;
            }
            catch
            {
                return false;
            }
        }

        bool negative = false;
        int pos = 0;
        if (span[0] == '-')
        {
            negative = true;
            pos = 1;
        }
        else if (span[0] == '+')
        {
            pos = 1;
        }

        if (pos >= span.Length || !char.IsAsciiDigit(span[pos]))
            return false;

        long totalTicks = 0;
        bool matchedAny = false;

        while (pos < span.Length)
        {
            int numStart = pos;
            while (pos < span.Length && char.IsAsciiDigit(span[pos]))
                pos++;

            if (pos == numStart || pos >= span.Length)
                return false;

            if (!long.TryParse(span[numStart..pos], NumberStyles.Integer, CultureInfo.InvariantCulture, out long amount))
                return false;

            int unitStart = pos;
            while (pos < span.Length && char.IsLetter(span[pos]))
                pos++;

            ReadOnlySpan<char> unit = span[unitStart..pos];
            if (unit.Equals("w", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * 7 * TimeSpan.TicksPerDay);
            else if (unit.Equals("d", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * TimeSpan.TicksPerDay);
            else if (unit.Equals("h", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * TimeSpan.TicksPerHour);
            else if (unit.Equals("m", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * TimeSpan.TicksPerMinute);
            else if (unit.Equals("s", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * TimeSpan.TicksPerSecond);
            else if (unit.Equals("ms", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * TimeSpan.TicksPerMillisecond);
            else if (unit.Equals("us", StringComparison.OrdinalIgnoreCase) || unit.Equals("µs", StringComparison.Ordinal))
                totalTicks = checked(totalTicks + amount * 10);
            else if (unit.Equals("ns", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount / 100);
            else if (unit.Equals("mo", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * 30 * TimeSpan.TicksPerDay);
            else if (unit.Equals("y", StringComparison.OrdinalIgnoreCase))
                totalTicks = checked(totalTicks + amount * 365 * TimeSpan.TicksPerDay);
            else
                return false;

            matchedAny = true;
        }

        if (!matchedAny)
            return false;

        result = TimeSpan.FromTicks(negative ? -totalTicks : totalTicks);
        return true;
    }
}
