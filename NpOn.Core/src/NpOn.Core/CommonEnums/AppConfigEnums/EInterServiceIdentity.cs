using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums.AppConfigEnums;

public enum EInterServiceIdentity
{
    [Display(Name = "SSO")]
    Sso = 1,

    [Display(Name = "AccountService")]
    AccountService = 2,

    [Display(Name = "TrackerService")]
    TrackerService = 5
}
