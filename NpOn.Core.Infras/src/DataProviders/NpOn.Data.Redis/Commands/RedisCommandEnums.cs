using System.ComponentModel.DataAnnotations;
using StackExchange.Redis;

namespace Common.Infrastructures.NpOn.RedisExtCm.Commands;

/// <summary>
/// Controls how key expiration is applied atomically inside Redis mutation Lua scripts.
/// </summary>
public enum ERedisExpiryMode
{
    /// <summary>
    /// Always applies or refreshes the TTL on every mutation (sliding window, <c>PEXPIRE</c>).
    /// </summary>
    [Display(Name = "Always")]
    Always = 0,

    /// <summary>
    /// Applies the TTL only when the key currently has no expiration (<c>PTTL == -1</c>, fixed window).
    /// </summary>
    [Display(Name = "WhenNoExpiry")]
    WhenNoExpiry = 1
}

/// <summary>
/// Provider-neutral bound exclusion option for Redis sorted-set score range operations.
/// </summary>
public enum ERedisScoreExclude
{
    /// <summary>Both start and stop bounds are inclusive.</summary>
    [Display(Name = "None")]
    None = 0,

    /// <summary>Start bound is exclusive; stop bound is inclusive.</summary>
    [Display(Name = "Start")]
    Start = 1,

    /// <summary>Start bound is inclusive; stop bound is exclusive.</summary>
    [Display(Name = "Stop")]
    Stop = 2,

    /// <summary>Both start and stop bounds are exclusive.</summary>
    [Display(Name = "Both")]
    Both = 3
}

/// <summary>
/// Provider-neutral sort direction for Redis sorted-set range operations.
/// </summary>
public enum ERedisSortOrder
{
    /// <summary>Lowest score to highest score.</summary>
    [Display(Name = "Ascending")]
    Ascending = 0,

    /// <summary>Highest score to lowest score.</summary>
    [Display(Name = "Descending")]
    Descending = 1
}

internal static class RedisCommandEnumExtensions
{
    public static Exclude ToStackExchangeExclude(this ERedisScoreExclude exclude) => exclude switch
    {
        ERedisScoreExclude.Start => Exclude.Start,
        ERedisScoreExclude.Stop => Exclude.Stop,
        ERedisScoreExclude.Both => Exclude.Both,
        _ => Exclude.None
    };

    public static Order ToStackExchangeOrder(this ERedisSortOrder order) => order switch
    {
        ERedisSortOrder.Descending => Order.Descending,
        _ => Order.Ascending
    };
}
