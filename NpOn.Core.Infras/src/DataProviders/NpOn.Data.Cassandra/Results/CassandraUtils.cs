using System.Data;
using System.Net;
using System.Numerics;
using System.Runtime.CompilerServices;
using Cassandra;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

namespace Common.Infrastructures.NpOn.CassandraExtCm.Results;

public static class CassandraUtils
{
    private static readonly Dictionary<Type, DbType> TypeMap = new()
    {
        { typeof(string), DbType.String },
        { typeof(char), DbType.StringFixedLength },
        { typeof(int), DbType.Int32 },
        { typeof(long), DbType.Int64 }, // CQL bigint / counter
        { typeof(short), DbType.Int16 }, // CQL smallint
        { typeof(sbyte), DbType.SByte }, // CQL tinyint (8-bit signed)
        { typeof(byte), DbType.Byte },
        { typeof(decimal), DbType.Decimal },
        { typeof(double), DbType.Double },
        { typeof(float), DbType.Single },
        { typeof(DateTime), DbType.DateTime },
        { typeof(DateTimeOffset), DbType.DateTimeOffset }, // CQL timestamp
        { typeof(TimeSpan), DbType.Time },
        { typeof(Guid), DbType.Guid }, // CQL uuid / timeuuid
        { typeof(bool), DbType.Boolean },
        { typeof(byte[]), DbType.Binary }, // CQL blob
        { typeof(BigInteger), DbType.VarNumeric }, // CQL varint
        { typeof(IPAddress), DbType.String }, // CQL inet
        { typeof(LocalDate), DbType.Date }, // CQL date
        { typeof(LocalTime), DbType.Time }, // CQL time
        { typeof(uint), DbType.UInt32 },
        { typeof(ulong), DbType.UInt64 },
        { typeof(ushort), DbType.UInt16 },
        { typeof(TimeUuid), DbType.Guid }, // CQL timeuuid
        { typeof(Duration), DbType.Time }, // CQL duration -> normalized to TimeSpan
        { typeof(ITuple), DbType.Object } // CQL tuple<...>
    };

    private static readonly Dictionary<ColumnTypeCode, DbType> ColumnTypeCodeMap = new()
    {
        { ColumnTypeCode.Ascii, DbType.AnsiString },
        { ColumnTypeCode.Bigint, DbType.Int64 },
        { ColumnTypeCode.Blob, DbType.Binary },
        { ColumnTypeCode.Boolean, DbType.Boolean },
        { ColumnTypeCode.Counter, DbType.Int64 },
        { ColumnTypeCode.Decimal, DbType.Decimal },
        { ColumnTypeCode.Double, DbType.Double },
        { ColumnTypeCode.Float, DbType.Single },
        { ColumnTypeCode.Int, DbType.Int32 },
        { ColumnTypeCode.Text, DbType.String },
        { ColumnTypeCode.Timestamp, DbType.DateTimeOffset },
        { ColumnTypeCode.Uuid, DbType.Guid },
        { ColumnTypeCode.Varchar, DbType.String },
        { ColumnTypeCode.Varint, DbType.VarNumeric },
        { ColumnTypeCode.Timeuuid, DbType.Guid },
        { ColumnTypeCode.Inet, DbType.String },
        { ColumnTypeCode.Date, DbType.Date },
        { ColumnTypeCode.Time, DbType.Time },
        { ColumnTypeCode.SmallInt, DbType.Int16 },
        { ColumnTypeCode.TinyInt, DbType.SByte },
        { ColumnTypeCode.Duration, DbType.Time },
        { ColumnTypeCode.List, DbType.Object },
        { ColumnTypeCode.Map, DbType.Object },
        { ColumnTypeCode.Set, DbType.Object },
        { ColumnTypeCode.Tuple, DbType.Object }
    };

    public static object? NormalizeCassandraValue(this object? value)
    {
        if (value == null || value == DBNull.Value) return null;

        return value switch
        {
            LocalDate ld => new DateTime(ld.Year, ld.Month, ld.Day),
            LocalTime lt => new TimeSpan(lt.TotalNanoseconds / 100),
            TimeUuid tu => (Guid)tu,
            Duration d => NormalizeDuration(d),
            ITuple tuple => NormalizeTuple(tuple),
            _ => value
        };
    }

    private static TimeSpan NormalizeDuration(Duration d)
    {
        if (d.Months == 0 && d.Days == 0)
            return TimeSpan.FromTicks(d.Nanoseconds / 100);

        long totalDays = d.Days + (d.Months != 0 ? d.Months * 30L : 0L);
        return TimeSpan.FromDays(totalDays) + TimeSpan.FromTicks(d.Nanoseconds / 100);
    }

    private static object NormalizeTuple(ITuple tuple)
    {
        int len = tuple.Length;
        if (len == 0)
            return tuple;

        object?[]? normalized = null;
        for (int i = 0; i < len; i++)
        {
            object? originalItem = tuple[i];
            object? normalizedItem = NormalizeCassandraValue(originalItem);
            if (normalized != null)
            {
                normalized[i] = normalizedItem;
            }
            else if (!Equals(originalItem, normalizedItem))
            {
                normalized = new object?[len];
                for (int j = 0; j < i; j++)
                    normalized[j] = tuple[j];
                normalized[i] = normalizedItem;
            }
        }

        if (normalized == null)
            return tuple;

        Type sourceType = tuple.GetType();
        if (sourceType.IsGenericType && len <= 7)
        {
            Type[] origArgs = sourceType.GetGenericArguments();
            Type[] targetArgs = new Type[len];
            for (int i = 0; i < len; i++)
            {
                targetArgs[i] = normalized[i]?.GetType() ?? origArgs[i];
            }

            bool isValueTuple = sourceType.FullName?.StartsWith("System.ValueTuple", StringComparison.Ordinal) == true;
            Type? genericDef = (isValueTuple, len) switch
            {
                (true, 1) => typeof(ValueTuple<>),
                (true, 2) => typeof(ValueTuple<,>),
                (true, 3) => typeof(ValueTuple<,,>),
                (true, 4) => typeof(ValueTuple<,,,>),
                (true, 5) => typeof(ValueTuple<,,,,>),
                (true, 6) => typeof(ValueTuple<,,,,,>),
                (true, 7) => typeof(ValueTuple<,,,,,,>),
                (false, 1) => typeof(Tuple<>),
                (false, 2) => typeof(Tuple<,>),
                (false, 3) => typeof(Tuple<,,>),
                (false, 4) => typeof(Tuple<,,,>),
                (false, 5) => typeof(Tuple<,,,,>),
                (false, 6) => typeof(Tuple<,,,,,>),
                (false, 7) => typeof(Tuple<,,,,,,>),
                _ => null
            };

            if (genericDef != null)
            {
                return Activator.CreateInstance(genericDef.MakeGenericType(targetArgs), normalized)!;
            }
        }

        return normalized;
    }

    public static string GetCqlTypeName(this CqlColumn column) => column.TypeCode.ToString().ToLowerInvariant();

    public static DbType GetDbType(ColumnTypeCode typeCode) =>
        ColumnTypeCodeMap.GetValueOrDefault(typeCode, DbType.Object);

    public static DbType GetDbType(Type type)
    {
        var underlyingType = Nullable.GetUnderlyingType(type) ?? type;
        if (underlyingType.IsEnum)
            underlyingType = Enum.GetUnderlyingType(underlyingType);
        if (typeof(ITuple).IsAssignableFrom(underlyingType))
            return DbType.Object;
        return TypeMap.GetValueOrDefault(underlyingType, DbType.Object);
    }

    public static ECassandraDbType GetECassandraDbType(Type type)
    {
        var underlyingType = Nullable.GetUnderlyingType(type) ?? type;
        if (underlyingType.IsEnum)
            underlyingType = Enum.GetUnderlyingType(underlyingType);

        if (underlyingType == typeof(string)) return ECassandraDbType.Text;
        if (underlyingType == typeof(int)) return ECassandraDbType.Int;
        if (underlyingType == typeof(long)) return ECassandraDbType.Bigint;
        if (underlyingType == typeof(short)) return ECassandraDbType.SmallInt;
        if (underlyingType == typeof(sbyte)) return ECassandraDbType.TinyInt;
        if (underlyingType == typeof(bool)) return ECassandraDbType.Boolean;
        if (underlyingType == typeof(decimal)) return ECassandraDbType.Decimal;
        if (underlyingType == typeof(double)) return ECassandraDbType.Double;
        if (underlyingType == typeof(float)) return ECassandraDbType.Float;
        if (underlyingType == typeof(Guid)) return ECassandraDbType.Uuid;
        if (underlyingType == typeof(DateTime)) return ECassandraDbType.Timestamp;
        if (underlyingType == typeof(DateTimeOffset)) return ECassandraDbType.Timestamp;
        if (underlyingType == typeof(LocalDate)) return ECassandraDbType.Date;
        if (underlyingType == typeof(LocalTime)) return ECassandraDbType.Time;
        if (underlyingType == typeof(TimeSpan)) return ECassandraDbType.Time;
        if (underlyingType == typeof(IPAddress)) return ECassandraDbType.Inet;
        if (underlyingType == typeof(BigInteger)) return ECassandraDbType.Varint;
        if (underlyingType == typeof(TimeUuid)) return ECassandraDbType.Timeuuid;
        if (underlyingType == typeof(Duration)) return ECassandraDbType.Duration;

        if (underlyingType.IsArray)
        {
            if (underlyingType == typeof(byte[])) return ECassandraDbType.Blob;
            return ECassandraDbType.List;
        }

        if (underlyingType.IsGenericType)
        {
            var genDef = underlyingType.GetGenericTypeDefinition();
            if (genDef == typeof(List<>) || genDef == typeof(IList<>) || genDef == typeof(IEnumerable<>))
                return ECassandraDbType.List;
            if (genDef == typeof(Dictionary<,>) || genDef == typeof(IDictionary<,>))
                return ECassandraDbType.Map;
            if (genDef == typeof(HashSet<>) || genDef == typeof(ISet<>))
                return ECassandraDbType.Set;
            if (typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(underlyingType))
                return ECassandraDbType.Tuple;
        }

        return ECassandraDbType.Unknown;
    }

    public static (object? Value, ECassandraDbType? DbType) NormalizeForCassandra(object? raw)
    {
        if (raw == null || raw == DBNull.Value) return (null, null);

        var type = raw.GetType();
        var underlyingType = Nullable.GetUnderlyingType(type) ?? type;
        if (underlyingType.IsEnum)
        {
            underlyingType = Enum.GetUnderlyingType(underlyingType);
            raw = Convert.ChangeType(raw, underlyingType);
        }

        var dbType = GetECassandraDbType(underlyingType);
        
        // Convert unsupported types to string or appropriate types before sending down to Cassandra wrapper
        if (raw is char c) raw = c.ToString();
        else if (raw is uint u) raw = (long)u;
        else if (raw is ulong ul) raw = (long)ul;
        else if (raw is ushort us) raw = (int)us;
        else if (raw is byte b) raw = (sbyte)b;
        
        return (raw, dbType != ECassandraDbType.Unknown ? dbType : null);
    }

    public static object? ConvertToCassandraParameterValue(object? value, ECassandraDbType targetDbType)
    {
        if (value == null || value == DBNull.Value)
            return null;

        if (value.GetType().IsEnum)
            return Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), System.Globalization.CultureInfo.InvariantCulture);

        if (targetDbType == ECassandraDbType.Unknown)
            return value;

        if (targetDbType.HasFlag(ECassandraDbType.List) || targetDbType.HasFlag(ECassandraDbType.Set))
        {
            if (value is string jsonArr && jsonArr.TrimStart().StartsWith('['))
            {
                try
                {
                    ECassandraDbType elemType = targetDbType & ~(ECassandraDbType.List | ECassandraDbType.Set);
                    if (elemType is ECassandraDbType.Uuid or ECassandraDbType.Timeuuid)
                        return System.Text.Json.JsonSerializer.Deserialize<Guid[]>(jsonArr);
                    if (elemType == ECassandraDbType.Int)
                        return System.Text.Json.JsonSerializer.Deserialize<int[]>(jsonArr);
                    if (elemType is ECassandraDbType.Bigint or ECassandraDbType.Counter)
                        return System.Text.Json.JsonSerializer.Deserialize<long[]>(jsonArr);
                    return System.Text.Json.JsonSerializer.Deserialize<string[]>(jsonArr);
                }
                catch
                {
                    return value;
                }
            }
            return value;
        }

        if (value is DateTime dt)
        {
            if (targetDbType == ECassandraDbType.Date)
                return new LocalDate(dt.Year, dt.Month, dt.Day);
            if (targetDbType == ECassandraDbType.Timestamp)
                return new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime());
            return value;
        }

        if (value is DateOnly dOnly && targetDbType == ECassandraDbType.Date)
            return new LocalDate(dOnly.Year, dOnly.Month, dOnly.Day);

        if (value is TimeOnly tOnly && targetDbType == ECassandraDbType.Time)
            return new LocalTime(tOnly.Hour, tOnly.Minute, tOnly.Second, (int)(tOnly.Ticks % TimeSpan.TicksPerSecond * 100));

        if (value is TimeSpan ts && targetDbType == ECassandraDbType.Time)
        {
            long timeOfDayTicks = ts.Ticks % TimeSpan.TicksPerDay;
            if (timeOfDayTicks < 0) timeOfDayTicks += TimeSpan.TicksPerDay;
            var tod = TimeSpan.FromTicks(timeOfDayTicks);
            return new LocalTime(tod.Hours, tod.Minutes, tod.Seconds, (int)(tod.Ticks % TimeSpan.TicksPerSecond * 100));
        }

        if (value is not string str)
            return value;

        try
        {
            return targetDbType switch
            {
                ECassandraDbType.Uuid => Guid.Parse(str),
                ECassandraDbType.Timeuuid => (TimeUuid)Guid.Parse(str),
                ECassandraDbType.Int => int.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.Bigint or ECassandraDbType.Counter => long.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.SmallInt => short.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.TinyInt => sbyte.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.Boolean => bool.Parse(str),
                ECassandraDbType.Decimal => decimal.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.Double => double.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.Float => float.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.Timestamp => DateTimeOffset.Parse(str, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
                ECassandraDbType.Date => LocalDate.Parse(str),
                ECassandraDbType.Time => LocalTime.Parse(str),
                ECassandraDbType.Duration => Duration.Parse(str),
                ECassandraDbType.Inet => IPAddress.Parse(str),
                ECassandraDbType.Varint => BigInteger.Parse(str, System.Globalization.CultureInfo.InvariantCulture),
                ECassandraDbType.Blob => Convert.FromBase64String(str),
                _ => str
            };
        }
        catch
        {
            return value;
        }
    }
}