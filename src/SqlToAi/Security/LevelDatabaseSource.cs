using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Security;

internal sealed record LevelDatabases(IReadOnlyCollection<string> Names, bool IsSysAdmin);

internal interface ILevelDatabaseSource
{
    Task<LevelDatabases> LoadAsync(string serverAlias, AccessLevel level, CancellationToken cancellationToken);
}

internal sealed class SqlLevelDatabaseSource(IDatabaseConnectionFactory connectionFactory, IOptions<SqlToAiOptions> options) : ILevelDatabaseSource
{
    internal const string DiscoverySql =
        "SELECT name, CAST(IS_SRVROLEMEMBER('sysadmin') AS int) AS IsSysAdmin FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1";

    public async Task<LevelDatabases> LoadAsync(string serverAlias, AccessLevel level, CancellationToken cancellationToken)
    {
        Result<System.Data.Common.DbConnection> created = connectionFactory.CreateCatalogConnection(serverAlias, level);
        if (created.IsFailure)
        {
            throw new PrimaryConnectionException(created.Error, isTlsFailure: false);
        }

        await using var connection = created.Value;
        await PrimaryConnection.OpenCatalogAsync(connection, serverAlias, level, cancellationToken).ConfigureAwait(false);
        var rows = await DatabaseCommandExecutor.QueryAsync(
            connection,
            DiscoverySql,
            static row => (Name: row.GetString(0), IsSysAdmin: row.GetInt32(1) == 1),
            cancellationToken,
            commandTimeout: options.Value.QueryExecution.CommandTimeoutSeconds).ConfigureAwait(false);

        var list = rows.ToList();
        return new LevelDatabases([.. list.Select(row => row.Name)], list.Any(row => row.IsSysAdmin));
    }
}
