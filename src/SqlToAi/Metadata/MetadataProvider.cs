using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
#pragma warning disable CA1848 // Use the LoggerMessage delegates

namespace SqlToAi.Metadata;

public sealed class MetadataProvider : IMetadataProvider
{
    private readonly IDatabaseConnectionFactory _connectionFactory;
    private readonly SqlToAiOptions _options;
    private readonly ILogger<MetadataProvider> _logger;
    private DatabaseTargetResolver? _targets;

    private const string NativeTableQuery = """
        SELECT CAST(value AS NVARCHAR(MAX)) AS Description
        FROM sys.extended_properties
        WHERE class = 1
          AND major_id = OBJECT_ID(@TableName)
          AND minor_id = 0
          AND name = 'MS_Description'
        """;

    private const string NativeColumnQuery = """
        SELECT
            c.name AS ColumnName,
            CAST(ep.value AS NVARCHAR(MAX)) AS Description
        FROM sys.extended_properties ep
        INNER JOIN sys.columns c ON ep.major_id = c.object_id AND ep.minor_id = c.column_id
        WHERE ep.class = 1
          AND ep.major_id = OBJECT_ID(@TableName)
          AND ep.name = 'MS_Description'
        """;

    public MetadataProvider(
        IDatabaseConnectionFactory connectionFactory,
        IOptions<SqlToAiOptions> options,
        ILogger<MetadataProvider> logger)
    {
        _connectionFactory = connectionFactory;
        _options = options.Value;
        _logger = logger;
    }

    public Task<string?> GetTableDescriptionAsync(DatabaseTargetContext target, AccessLevel loginLevel, SchemaObjectIdentity identity, CancellationToken cancellationToken = default)
        => GetTableDescriptionCoreAsync(target, loginLevel, identity.QualifiedName, identity.ObjectName, cancellationToken);

    public Task<string?> GetTableDescriptionAsync(DatabaseTargetContext target, AccessLevel loginLevel, string tableName, CancellationToken cancellationToken = default)
        => GetTableDescriptionCoreAsync(target, loginLevel, tableName, null, cancellationToken);

    private async Task<string?> GetTableDescriptionCoreAsync(DatabaseTargetContext target, AccessLevel loginLevel, string tableName, string? resolvedName, CancellationToken cancellationToken)
    {
        if (!TryGetOwnerOptions(target.ServerAlias, out NamedServerOptions? ownerServer, out MetadataProviderOptions? metadata))
        {
            // Unknown owner or absent provider settings: keep native descriptions.
            return null;
        }

        if (!metadata.Enabled || string.IsNullOrWhiteSpace(tableName))
        {
            return null;
        }

        string settingsPath = $"SqlToAi:Servers:{target.ServerAlias}:MetadataProvider";
        (string sql, string queryTableName) = BuildTableQuery(metadata, tableName, resolvedName);

        try
        {
            await using var connection = CreateOwnerConnection(target, loginLevel, ownerServer, metadata);
            await connection.OpenAsync(cancellationToken);

            string? description = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
                connection, sql,
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(queryTableName, DbType.String) },
                commandTimeout: metadata.CommandTimeoutSeconds);

            return description;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string failureType = SqlToAiErrorMapper.GetSafeConnectionFailureCategory(ex);
            _logger.LogError("MetadataProvider {FailureType} at {SettingsPath} while retrieving a table description.", failureType, settingsPath);
            return null;
        }
    }

    public Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsAsync(DatabaseTargetContext target, AccessLevel loginLevel, SchemaObjectIdentity identity, CancellationToken cancellationToken = default)
        => GetColumnDescriptionsCoreAsync(target, loginLevel, identity.QualifiedName, identity.ObjectName, cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsAsync(DatabaseTargetContext target, AccessLevel loginLevel, string tableName, CancellationToken cancellationToken = default)
        => GetColumnDescriptionsCoreAsync(target, loginLevel, tableName, null, cancellationToken);

    private async Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsCoreAsync(DatabaseTargetContext target, AccessLevel loginLevel, string tableName, string? resolvedName, CancellationToken cancellationToken)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!TryGetOwnerOptions(target.ServerAlias, out NamedServerOptions? ownerServer, out MetadataProviderOptions? metadata))
        {
            // Unknown owner or absent provider settings: keep native descriptions.
            return dict;
        }

        if (!metadata.Enabled || string.IsNullOrWhiteSpace(tableName))
        {
            return dict;
        }

        string settingsPath = $"SqlToAi:Servers:{target.ServerAlias}:MetadataProvider";
        (string sql, string queryTableName) = BuildColumnQuery(metadata, tableName, resolvedName);

        try
        {
            await using var connection = CreateOwnerConnection(target, loginLevel, ownerServer, metadata);
            await connection.OpenAsync(cancellationToken);

            var rows = await DatabaseCommandExecutor.QueryAsync<(string? ColumnName, string? Description)>(
                connection, sql,
                static row => (row.GetStringOrNull("ColumnName"), row.GetStringOrNull("Description")), cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(queryTableName, DbType.String) },
                commandTimeout: metadata.CommandTimeoutSeconds);

            foreach (var row in rows)
            {
                if (!string.IsNullOrWhiteSpace(row.ColumnName) && row.Description is not null)
                {
                    dict[row.ColumnName] = row.Description;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string failureType = SqlToAiErrorMapper.GetSafeConnectionFailureCategory(ex);
            _logger.LogError("MetadataProvider {FailureType} at {SettingsPath} while retrieving column descriptions.", failureType, settingsPath);
        }

        return dict;
    }

    private static (string Sql, string QueryTableName) BuildTableQuery(MetadataProviderOptions metadata, string tableName, string? resolvedName)
    {
        if (!string.IsNullOrWhiteSpace(metadata.TableMetadataQuery))
        {
            return (metadata.TableMetadataQuery, resolvedName ?? tableName[(tableName.LastIndexOf('.') + 1)..]);
        }

        return (NativeTableQuery, tableName);
    }

    private static (string Sql, string QueryTableName) BuildColumnQuery(MetadataProviderOptions metadata, string tableName, string? resolvedName)
    {
        if (!string.IsNullOrWhiteSpace(metadata.ColumnMetadataQuery))
        {
            return (metadata.ColumnMetadataQuery, resolvedName ?? tableName[(tableName.LastIndexOf('.') + 1)..]);
        }

        return (NativeColumnQuery, tableName);
    }

    private bool TryGetOwnerOptions(string serverAlias, out NamedServerOptions ownerServer, out MetadataProviderOptions metadata)
    {
        ownerServer = new NamedServerOptions();
        metadata = new MetadataProviderOptions();
        if (DatabaseTargetParser.IsValidAlias(serverAlias)
            && Targets().TryGetServerOptions(serverAlias, out NamedServerOptions? resolved)
            && resolved is not null)
        {
            ownerServer = resolved;
            metadata = resolved.MetadataProvider;
            return true;
        }

        return false;
    }

    private DatabaseTargetResolver Targets() => _targets ??= new DatabaseTargetResolver(_options);

    private DbConnection CreateOwnerConnection(DatabaseTargetContext target, AccessLevel loginLevel, NamedServerOptions ownerServer, MetadataProviderOptions metadata)
        => SecondaryConnectionBuilder.CreateForOwner(
            target, loginLevel, ownerServer, metadata, SecondaryConnectionBuilder.MetadataApplicationName, _connectionFactory);
}
