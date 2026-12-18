using System.ComponentModel.DataAnnotations;

namespace Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

/// <summary>
/// Redis command discriminator retained in <c>NpOn.Core</c> for 3.0.x SemVer source and binary compatibility.
/// </summary>
/// <remarks>
/// <strong>v4 Migration Notice:</strong> Provider-specific Redis commands (set, hash, sorted-set, atomic counter,
/// pub/sub, and composite batch primitives) are scheduled to migrate into <c>NpOn.Data.Redis</c> in v4.0 so
/// <c>NpOn.Core</c> remains provider-agnostic and stops accumulating database-specific enums.
/// Do not add new Redis-only members here in 3.x; define new provider-specific options and enums inside <c>NpOn.Data.Redis</c>.
/// </remarks>
public enum ERedisCommand
{
    /// <summary>Retrieves a single string value (<c>GET</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Get")] Get,

    /// <summary>Sets a single string value (<c>SET</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Set")] Set,

    /// <summary>Deletes a single key (<c>DEL</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Delete")] Delete,

    /// <summary>Retrieves multiple string values (<c>MGET</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "GetMany")] GetMany,

    /// <summary>Sets multiple string values in a batch. Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SetMany")] SetMany,

    /// <summary>Deletes multiple keys (<c>DEL</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "DeleteMany")] DeleteMany,

    /// <summary>Publishes a Redis Pub/Sub message (<c>PUBLISH</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Publish")] Publish,

    /// <summary>Subscribes to a Redis Pub/Sub channel (<c>SUBSCRIBE</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Subscribe")] Subscribe,

    /// <summary>Unsubscribes from a Redis Pub/Sub channel (<c>UNSUBSCRIBE</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Unsubscribe")] Unsubscribe,

    /// <summary>Executes a custom Redis command descriptor. Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Customize")] Customize,

    /// <summary>Provider-specific Redis Set command (<c>SADD</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SetAdd")] SetAdd,

    /// <summary>Provider-specific Redis Set command (<c>SREM</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SetRemove")] SetRemove,

    /// <summary>Provider-specific Redis Set command (<c>SMEMBERS</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SetMembers")] SetMembers,

    /// <summary>Provider-specific Redis Hash command (<c>HSET</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "HashSet")] HashSet,

    /// <summary>Provider-specific Redis Hash command (<c>HGETALL</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "HashGetAll")] HashGetAll,

    /// <summary>Provider-specific multi-key Redis Hash lookup. Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "HashGetMany")] HashGetMany,

    /// <summary>Provider-specific indirect Redis reference-to-hash lookup. Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "RefHashGetAll")] RefHashGetAll,

    /// <summary>Provider-specific Redis set-to-hash paged lookup. Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SetHashGetAll")] SetHashGetAll,

    /// <summary>Provider-specific Redis pipelined batch command. Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "Batch")] Batch,

    /// <summary>Provider-specific Redis Hash command (<c>HGET</c>/<c>HMGET</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "HashGet")] HashGet,

    /// <summary>Provider-specific Redis Hash command (<c>HDEL</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "HashDelete")] HashDelete,

    /// <summary>Provider-specific Redis Sorted Set command (<c>ZADD</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SortedSetAdd")] SortedSetAdd,

    /// <summary>Provider-specific Redis Sorted Set command (<c>ZREM</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SortedSetRemove")] SortedSetRemove,

    /// <summary>Provider-specific Redis Sorted Set command (<c>ZRANGEBYSCORE</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SortedSetRangeByScore")] SortedSetRangeByScore,

    /// <summary>Provider-specific Redis Sorted Set command (<c>ZREMRANGEBYSCORE</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "SortedSetRemoveRangeByScore")] SortedSetRemoveRangeByScore,

    /// <summary>Provider-specific Redis atomic counter command (<c>INCRBY</c>). Scheduled for v4 migration to <c>NpOn.Data.Redis</c>.</summary>
    [Display(Name = "StringIncrement")] StringIncrement,
}
