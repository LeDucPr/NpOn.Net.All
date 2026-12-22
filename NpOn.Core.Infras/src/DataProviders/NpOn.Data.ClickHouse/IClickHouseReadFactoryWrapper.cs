using Common.Extensions.NpOn.BaseDbFactory.ReadReplicas;

namespace NpOn.Data.ClickHouse;

/// <summary>
/// Compile-time read-only ClickHouse factory contract backed by configured Read Replica HTTP endpoints.
/// </summary>
public interface IClickHouseReadFactoryWrapper : IDbReadFactoryWrapper
{
}
