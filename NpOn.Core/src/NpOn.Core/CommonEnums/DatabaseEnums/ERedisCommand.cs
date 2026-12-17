using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

public enum ERedisCommand
{
    [Display(Name = "Get")] Get,
    [Display(Name = "Set")] Set,
    [Display(Name = "Delete")] Delete,
    [Display(Name = "GetMany")] GetMany,
    [Display(Name = "SetMany")] SetMany,
    [Display(Name = "DeleteMany")] DeleteMany,
    [Display(Name = "Publish")] Publish,
    [Display(Name = "Subscribe")] Subscribe,
    [Display(Name = "Unsubscribe")] Unsubscribe,
    [Display(Name = "Customize")] Customize,
    [Display(Name = "SetAdd")] SetAdd,
    [Display(Name = "SetRemove")] SetRemove,
    [Display(Name = "SetMembers")] SetMembers,
    [Display(Name = "HashSet")] HashSet,
    [Display(Name = "HashGetAll")] HashGetAll,
    [Display(Name = "HashGetMany")] HashGetMany,
    [Display(Name = "RefHashGetAll")] RefHashGetAll,
    [Display(Name = "SetHashGetAll")] SetHashGetAll,
    [Display(Name = "Batch")] Batch,
    [Display(Name = "HashGet")] HashGet,
    [Display(Name = "HashDelete")] HashDelete,
    [Display(Name = "SortedSetAdd")] SortedSetAdd,
    [Display(Name = "SortedSetRemove")] SortedSetRemove,
    [Display(Name = "SortedSetRangeByScore")] SortedSetRangeByScore,
    [Display(Name = "SortedSetRemoveRangeByScore")] SortedSetRemoveRangeByScore,
    [Display(Name = "StringIncrement")] StringIncrement,
}