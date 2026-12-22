using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;

namespace NpOn.Data.Neo4j.Cypher;

public class Neo4JCommand : NpOnDbCommand
{
    private Neo4JCommand(string? commandText)
        : base(EDb.Neo4J, commandText)
    {
    }

    public static Neo4JCommand Create(string? commandText)
    {
        return new Neo4JCommand(commandText);
    }
}
