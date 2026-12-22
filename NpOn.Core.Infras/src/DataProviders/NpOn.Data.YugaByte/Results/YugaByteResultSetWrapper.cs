using Npgsql;
using NpOn.Data.Postgres.Results;

namespace NpOn.Data.YugaByte.Results;

public class YugaByteResultSetWrapper : PostgresResultSetWrapper
{
    public YugaByteResultSetWrapper() : base()
    {
    }

    public YugaByteResultSetWrapper(NpgsqlDataReader? reader) : base(reader)
    {
    }
}
