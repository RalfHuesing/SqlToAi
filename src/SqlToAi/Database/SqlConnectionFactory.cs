using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Domain;

namespace SqlToAi.Database;

public sealed class SqlConnectionFactory : IDatabaseConnectionFactory
{
    private readonly SqlToAiOptions _options;
    private readonly DatabaseTargetResolver _targets;

    public SqlConnectionFactory(IOptions<SqlToAiOptions> options)
    {
        _options = options.Value;
        _targets = new DatabaseTargetResolver(_options);
    }

    public DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        return CreateNamedConnection(target.ServerAlias, target.DatabaseName, level, pooling);
    }

    public Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level)
    {
        var resolved = _targets.ResolveServerAlias(serverAlias);
        if (resolved.IsFailure)
        {
            return resolved.Error;
        }

        try
        {
            return CreateNamedConnection(resolved.Value, databaseName: null, level, pooling: true);
        }
        catch (InvalidOperationException ex)
        {
            return SqlToAiError.InfrastructureError(ex.Message);
        }
    }

    private DbConnection CreateNamedConnection(string serverAlias, string? databaseName, AccessLevel level, bool pooling)
    {
        if (!_targets.TryGetServerOptions(serverAlias, out var server) || server is null)
        {
            throw new InvalidOperationException($"Server alias '{serverAlias}' is not configured in SqlToAi:Servers.");
        }

        string settingsPath = $"SqlToAi:Servers:{serverAlias}";
        if (string.IsNullOrWhiteSpace(server.Server))
        {
            throw new InvalidOperationException($"Configure '{settingsPath}:Server'.");
        }

        EffectiveLogin? login = level == AccessLevel.None ? null : LevelLogins.Resolve(_options, serverAlias, server, level);
        if (login is null)
        {
            throw new InvalidOperationException(
                $"No login is configured for access level {level} on '{settingsPath}'. Configure {LevelLogins.DescribeLoginSettings(serverAlias, level)}.");
        }

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server.Server,
            ApplicationName = "SqlToAi",
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = server.TrustServerCertificate,
            ConnectTimeout = server.ConnectTimeoutSeconds,
            IntegratedSecurity = login.Login.IntegratedSecurity,
            Pooling = pooling
        };
        if (!login.Login.IntegratedSecurity)
        {
            if (string.IsNullOrWhiteSpace(login.Login.UserId) || string.IsNullOrWhiteSpace(login.Login.Password))
            {
                throw new InvalidOperationException($"Configure '{login.SettingsPath}:UserId' and '{login.SettingsPath}:Password' when IntegratedSecurity is false.");
            }
            builder.UserID = login.Login.UserId;
            builder.Password = login.Login.Password;
        }

        if (databaseName is not null)
        {
            builder.InitialCatalog = databaseName;
        }

        return new SqlConnection(builder.ConnectionString);
    }
}
