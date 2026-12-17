using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

public enum ENeo4jDbType
{
    [Display(Name = "Unknown")] Unknown = 0,
    [Display(Name = "String")] String = 1,
    [Display(Name = "Integer")] Integer = 2,
    [Display(Name = "Boolean")] Boolean = 3,
    [Display(Name = "Float")] Float = 4,
    [Display(Name = "Bytes")] Bytes = 5,
    [Display(Name = "List")] List = 6,
    [Display(Name = "Map")] Map = 7,
    [Display(Name = "Node")] Node = 8,
    [Display(Name = "Relationship")] Relationship = 9,
    [Display(Name = "Path")] Path = 10,
    [Display(Name = "Point")] Point = 11,
    [Display(Name = "Date")] Date = 12,
    [Display(Name = "Time")] Time = 13,
    [Display(Name = "LocalTime")] LocalTime = 14,
    [Display(Name = "DateTime")] DateTime = 15,
    [Display(Name = "LocalDateTime")] LocalDateTime = 16,
    [Display(Name = "Duration")] Duration = 17
}
