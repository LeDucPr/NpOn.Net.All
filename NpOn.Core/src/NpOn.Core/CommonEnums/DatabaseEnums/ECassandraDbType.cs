using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

public enum ECassandraDbType
{
    [Display(Name = "Unknown")] Unknown = 40,
    [Display(Name = "Bigint")] Bigint = 1,
    [Display(Name = "Boolean")] Boolean = 2,
    [Display(Name = "Blob")] Blob = 4,      // Maps to Bytea
    [Display(Name = "Ascii")] Ascii = 6,     // Maps to Char
    [Display(Name = "Date")] Date = 7,
    [Display(Name = "Double")] Double = 8,
    [Display(Name = "Int")] Int = 9,       // Maps to Integer
    [Display(Name = "Decimal")] Decimal = 13,  // Maps to Numeric
    [Display(Name = "Float")] Float = 17,    // Maps to Real
    [Display(Name = "SmallInt")] SmallInt = 18,
    [Display(Name = "Text")] Text = 19,
    [Display(Name = "Time")] Time = 20,
    [Display(Name = "Timestamp")] Timestamp = 21,
    [Display(Name = "Varchar")] Varchar = 22,
    [Display(Name = "Inet")] Inet = 24,
    [Display(Name = "Uuid")] Uuid = 27,
    [Display(Name = "Duration")] Duration = 30, // Maps to Interval
    [Display(Name = "Counter")] Counter = 100, // Custom (no PG equivalent for Counter)
    [Display(Name = "Varint")] Varint = 101,  // Custom (no direct PG equivalent)
    [Display(Name = "Timeuuid")] Timeuuid = 102,// Custom (no direct PG equivalent)
    [Display(Name = "TinyInt")] TinyInt = 103, // Custom (PG doesn't have tinyint natively mapped this way)
    [Display(Name = "Udt")] Udt = 104,
    [Display(Name = "Tuple")] Tuple = 105,
    [Display(Name = "List")] List = -2147483648, // Array flag
    [Display(Name = "Set")] Set = 1073741824,   // Range flag / Set flag
    [Display(Name = "Map")] Map = 536870912     // Multirange flag / Map flag
}
