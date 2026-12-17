using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

public enum EClickHouseDbType
{
    [Display(Name = "Unknown")] Unknown = 0,
    [Display(Name = "Int8")] Int8 = 1,
    [Display(Name = "Int16")] Int16 = 2,
    [Display(Name = "Int32")] Int32 = 3,
    [Display(Name = "Int64")] Int64 = 4,
    [Display(Name = "UInt8")] UInt8 = 5,
    [Display(Name = "UInt16")] UInt16 = 6,
    [Display(Name = "UInt32")] UInt32 = 7,
    [Display(Name = "UInt64")] UInt64 = 8,
    [Display(Name = "Float32")] Float32 = 9,
    [Display(Name = "Float64")] Float64 = 10,
    [Display(Name = "Decimal")] Decimal = 11,
    [Display(Name = "String")] String = 12,
    [Display(Name = "FixedString")] FixedString = 13,
    [Display(Name = "Date")] Date = 14,
    [Display(Name = "Date32")] Date32 = 15,
    [Display(Name = "DateTime")] DateTime = 16,
    [Display(Name = "DateTime64")] DateTime64 = 17,
    [Display(Name = "UUID")] UUID = 18,
    [Display(Name = "IPv4")] IPv4 = 19,
    [Display(Name = "IPv6")] IPv6 = 20,
    [Display(Name = "Bool")] Bool = 21,
    [Display(Name = "Enum8")] Enum8 = 22,
    [Display(Name = "Enum16")] Enum16 = 23,
    [Display(Name = "Array")] Array = 24,
    [Display(Name = "Tuple")] Tuple = 25,
    [Display(Name = "Map")] Map = 26,
    [Display(Name = "Object")] Object = 27
}
