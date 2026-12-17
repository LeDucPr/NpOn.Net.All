using System.ComponentModel.DataAnnotations;

namespace MicroServices.Account.Definitions.NpOn.AccountEnum;

public enum ETokenStatus
{
    [Display(Name = "Inactive")] Inactive = 0,
    [Display(Name = "Active")] Active = 1
}
