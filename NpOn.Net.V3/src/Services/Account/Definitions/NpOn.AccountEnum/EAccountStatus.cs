using System.ComponentModel.DataAnnotations;

namespace MicroServices.Account.Definitions.NpOn.AccountEnum;

public enum EAccountStatus
{
    [Display(Name = "Deleted")] Deleted = 0,
    [Display(Name = "Active")] Active = 1,
    [Display(Name = "Inactive")] Unactive = 2,
    [Display(Name = "Locked")] Locked = 3
}

public enum EAccountInfoStatus
{
    [Display(Name = "Deleted")] Deleted = 0,
    [Display(Name = "Active")] Active = 1,
    [Display(Name = "Inactive")] Unactive = 2
}

public enum EAccountGender
{
    [Display(Name = "Unknown")] Unknown = 0,
    [Display(Name = "Male")] Male = 1,
    [Display(Name = "Female")] Female = 2
}
