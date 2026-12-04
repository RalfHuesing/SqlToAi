using System.Data.Common;
using SqlToAi.Domain;

namespace SqlToAi.Database;

// A level without a configured login is an error; no other login is ever substituted.
public interface IDatabaseConnectionFactory
{
    DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true);

    Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level);
}
