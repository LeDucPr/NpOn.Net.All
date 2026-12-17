using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums;

public enum EControlFlow
{
    [Display(Name = "Break")]
    Break = 1,

    [Display(Name = "Continue")]
    Continue = 2,
}
