using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Metadata;
using SqlToAi.Security;

namespace SqlToAi.Database;

#pragma warning disable CA1848 // Use the LoggerMessage delegates

public sealed class SchemaService : ISchemaService
{
    private readonly IDatabaseConnectionFactory _connectionFactory;
    private readonly IAccessLevelProvider _accessLevelProvider;
    private readonly IDatabaseAccessCatalog _catalog;
    private readonly SqlToAiOptions _options;
    private readonly DatabaseTargetResolver _targets;
    private readonly ILogger<SchemaService> _logger;
    private readonly TableSchemaRenderer _tableSchemaRenderer;

    public SchemaService(
        IDatabaseConnectionFactory connectionFactory,
        IAccessLevelProvider accessLevelProvider,
        IDatabaseAccessCatalog catalog,
        IMetadataProvider metadataProvider,
        IAnonymizationPolicyResolver policyResolver,
        IOptions<SqlToAiOptions> options,
        ILogger<SchemaService> logger)
    {
        _connectionFactory = connectionFactory;
        _accessLevelProvider = accessLevelProvider;
        _catalog = catalog;
        _options = options.Value;
        _targets = new DatabaseTargetResolver(_options);
        _logger = logger;
        _tableSchemaRenderer = new TableSchemaRenderer(metadataProvider, policyResolver);
    }

    public async Task<Result<VerifiedSchemaTarget>> VerifyTargetAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var accessResult = await _accessLevelProvider.GetTargetAccessAsync(target, cancellationToken);
        if (accessResult.IsFailure)
        {
            return accessResult.Error;
        }

        if (accessResult.Value.Level == AccessLevel.None)
        {
            return AccessDenied.Error(target);
        }

        return new VerifiedSchemaTarget(target, accessResult.Value);
    }

    private async Task<Result<VerifiedSchemaTarget>> ResolveAndVerifyTargetAsync(string databaseName, CancellationToken cancellationToken)
    {
        var resolved = _targets.Resolve(databaseName);
        return resolved.IsFailure ? resolved.Error : await VerifyTargetAsync(resolved.Value, cancellationToken);
    }

    private async Task<Result<T>> WithVerifiedTargetAsync<T>(
        string databaseName, Func<VerifiedSchemaTarget, Task<Result<T>>> operation, CancellationToken cancellationToken)
    {
        var verified = await ResolveAndVerifyTargetAsync(databaseName, cancellationToken);
        return verified.IsFailure ? Result<T>.Failure(verified.Error) : await operation(verified.Value);
    }

    public Result<IReadOnlyList<string>> ListServers()
    {
        return Result<IReadOnlyList<string>>.Success(_targets.ConfiguredServerAliases);
    }

    public async Task<Result<DatabaseListing>> ListDatabasesAsync(string server, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return Result<DatabaseListing>.Failure(SqlToAiError.InvalidParameters("server must not be empty."));
        }

        var serverResult = _targets.ResolveServerAlias(server);
        if (serverResult.IsFailure)
        {
            return Result<DatabaseListing>.Failure(serverResult.Error);
        }
        string canonicalServer = serverResult.Value;

        var databases = await _catalog.ListDatabasesAsync(canonicalServer, cancellationToken);
        if (databases.IsFailure)
        {
            return Result<DatabaseListing>.Failure(databases.Error);
        }

        IReadOnlyList<string> qualified = databases.Value.Names
            .Select(db => $"{canonicalServer}/{db}")
            .OrderBy(db => db, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new DatabaseListing(qualified, databases.Value.Note);
    }

    public async Task<Result<DatabaseListing>> SearchDatabasesAsync(string server, string searchTerm, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return Result<DatabaseListing>.Failure(SqlToAiError.InvalidParameters("search_term must not be empty."));
        }

        var dbsResult = await ListDatabasesAsync(server, cancellationToken);
        if (dbsResult.IsFailure)
        {
            return dbsResult.Error;
        }

        IReadOnlyList<string> filtered = dbsResult.Value.Names
            .Where(qualified =>
            {
                var parsed = DatabaseTargetParser.Parse(qualified);
                string rawDb = parsed.IsSuccess ? parsed.Value.DatabaseName : qualified;
                return rawDb.Contains(searchTerm, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        return new DatabaseListing(filtered, dbsResult.Value.Note);
    }

    public async Task<Result<string>> SearchObjectsAsync(string databaseName, string searchTerm, int? maxResults = null, string? objectType = null, CancellationToken cancellationToken = default)
    {
        if (maxResults is <= 0)
        {
            return SqlToAiError.InvalidParameters("max_results must be greater than zero.");
        }

        var targetCheck = await ResolveAndVerifyTargetAsync(databaseName, cancellationToken);
        if (targetCheck.IsFailure)
        {
            return targetCheck.Error;
        }
        var target = targetCheck.Value.Target;
        var loginLevel = targetCheck.Value.Access.LoginLevel;

        int limit = maxResults ?? 100;
        try
        {
            await using var connection = _connectionFactory.CreateTargetConnection(target, loginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, loginLevel, cancellationToken);

            var rows = await SchemaObjectDiscovery.QueryAsync(connection, $"%{searchTerm}%", objectType, limit, false, cancellationToken);

            var renderedRows = new List<string[]>();
            foreach (var r in rows)
            {
                renderedRows.Add([r.SchemaName, r.ObjectName, r.TypeDescription]);
            }

            if (renderedRows.Count == 0)
            {
                return $"No objects found matching '{searchTerm}' in database '{target.QualifiedName}'.";
            }

            string table = MarkdownTableRenderer.Render(["Schema", "Name", "Type"], renderedRows);
            return renderedRows.Count >= limit
                ? $"{table}\n*Result limit of {limit} reached; more matches may exist. Narrow the search term or raise max_results.*"
                : table;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search objects in database {DatabaseName}.", target.QualifiedName);
            return ex is PrimaryConnectionException ? SqlToAiErrorMapper.MapException(ex) : SqlToAiError.QueryError(ex.Message);
        }
    }

    public Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(string databaseName, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportObjectsAsync(verified, cancellationToken), cancellationToken);

    public async Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(VerifiedSchemaTarget verified, CancellationToken cancellationToken = default)
    {
        DatabaseTargetContext target = verified.Target;
        try
        {
            await using var connection = _connectionFactory.CreateTargetConnection(target, verified.Access.LoginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, verified.Access.LoginLevel, cancellationToken);
            var rows = await SchemaObjectDiscovery.QueryAsync(connection, "%", null, null, true, cancellationToken);
            return rows.Select(row => row.ToSchemaObject()).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to discover export objects in database {DatabaseName}.", target.QualifiedName);
            return ex is PrimaryConnectionException ? SqlToAiErrorMapper.MapException(ex) : SqlToAiError.QueryError(ex.Message);
        }
    }

    public Task<Result<string>> GetExportTriggerDefinitionAsync(string databaseName, SchemaObject trigger, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportTriggerDefinitionAsync(verified, trigger, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportTriggerDefinitionAsync(VerifiedSchemaTarget verified, SchemaObject trigger, CancellationToken cancellationToken = default)
        => ExecuteDetailQueryAsync(verified, trigger.Identity.DisplayName, "export trigger definition",
            (connection, _, ct) => DetailSchemaRenderer.GetExportTriggerDefinitionAsync(connection, trigger, ct), cancellationToken);

    public async Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(string databaseName, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default)
    {
        var resolved = _targets.Resolve(databaseName);
        if (resolved.IsFailure) return resolved.Error;
        if (objectNames.Count == 0) return EmptyExportSelection();
        var verified = await VerifyTargetAsync(resolved.Value, cancellationToken);
        return verified.IsFailure ? verified.Error : await GetSelectedExportObjectsAsync(verified.Value, objectNames, cancellationToken);
    }

    private static SqlToAiError EmptyExportSelection() => SqlToAiError.InvalidParameters("At least one non-empty object name is required.");

    public async Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(
        VerifiedSchemaTarget verified, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default)
    {
        if (objectNames.Count == 0)
            return EmptyExportSelection();
        var selection = await ResolveObjectsAsync(verified, objectNames, forExport: true, cancellationToken);
        if (selection.IsFailure) return selection.Error;
        var objects = new List<SchemaObject>();
        var ids = new HashSet<int>();
        foreach (var entry in selection.Value)
        {
            if (entry.Object.IsFailure) return entry.Object.Error;
            if (ids.Add(entry.Object.Value.Identity.ObjectId)) objects.Add(entry.Object.Value);
        }
        return Result<IReadOnlyList<SchemaObject>>.Success(objects);
    }

    internal Task<Result<IReadOnlyList<SchemaObjectSelectionEntry>>> ResolveObjectsAsync(
        string databaseName, IReadOnlyList<string> names, bool forExport, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => ResolveObjectsAsync(verified, names, forExport, cancellationToken), cancellationToken);

    private async Task<Result<IReadOnlyList<SchemaObjectSelectionEntry>>> ResolveObjectsAsync(
        VerifiedSchemaTarget verified, IReadOnlyList<string> names, bool forExport, CancellationToken cancellationToken)
    {
        DatabaseTargetContext target = verified.Target;
        try
        {
            await using var connection = _connectionFactory.CreateTargetConnection(target, verified.Access.LoginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, verified.Access.LoginLevel, cancellationToken);
            return Result<IReadOnlyList<SchemaObjectSelectionEntry>>.Success(
                await SchemaObjectSelection.ResolveAsync(connection, names, forExport, cancellationToken));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve selected objects in database {DatabaseName}.", target.QualifiedName);
            return ex is PrimaryConnectionException ? SqlToAiErrorMapper.MapException(ex) : SqlToAiError.QueryError(ex.Message);
        }
    }

    public async Task<Result<string>> GetSchemaAsync(string databaseName, string objectName, CancellationToken cancellationToken = default)
        => await GetSchemaCoreAsync(databaseName, objectName, null, cancellationToken);

    public async Task<Result<SchemaBatchResponse>> GetSchemaBatchAsync(
        string databaseName, JsonElement objectName = default, JsonElement objectNames = default, CancellationToken cancellationToken = default)
    {
        var normalized = SchemaObjectSelection.Normalize(objectName, objectNames);
        if (normalized.IsFailure) return normalized.Error;
        var preflight = SchemaBatchComposer.ValidateRequest(normalized.Value, _options.SchemaBatch);
        if (preflight.IsFailure) return preflight.Error;
        var targetCheck = await ResolveAndVerifyTargetAsync(databaseName, cancellationToken);
        if (targetCheck.IsFailure) return targetCheck.Error;
        var target = targetCheck.Value.Target;
        var access = targetCheck.Value.Access;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var connection = _connectionFactory.CreateTargetConnection(target, access.LoginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, access.LoginLevel, cancellationToken);
            var selected = await SchemaObjectSelection.ResolveAsync(connection, normalized.Value, false, cancellationToken);
            return await SchemaBatchComposer.ComposeAsync(selected, _options.SchemaBatch.MaxResponseBytes,
                async (item, ct) =>
                {
                    try
                    {
                        string type = item.Identity.Kind switch { SchemaObjectKind.Table => "U", SchemaObjectKind.View => "V", _ => "P" };
                        return Result<string>.Success(await RenderPrimarySchemaAsync(connection, target, access, item.Identity.QualifiedName, type, null, ct, item.Identity));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex is not PrimaryConnectionException)
                    {
                        _logger.LogError(ex, "Failed to retrieve batch schema for {ObjectName} in database {DatabaseName}.", item.Identity.DisplayName, target.QualifiedName);
                        return SqlToAiError.QueryError(ex.Message);
                    }
                }, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve schema batch in database {DatabaseName}.", target.QualifiedName);
            return ex is PrimaryConnectionException ? SqlToAiErrorMapper.MapException(ex) : SqlToAiError.QueryError(ex.Message);
        }
    }

    public Task<Result<string>> GetExportSchemaAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportSchemaAsync(verified, context, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportSchemaAsync(VerifiedSchemaTarget verified, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => GetSchemaCoreAsync(verified, context.Source.QualifiedName, context, cancellationToken);

    private Task<Result<string>> GetSchemaCoreAsync(string databaseName, string objectName, SchemaRenderingContext? context, CancellationToken cancellationToken)
        => WithVerifiedTargetAsync(databaseName, verified => GetSchemaCoreAsync(verified, objectName, context, cancellationToken), cancellationToken);

    private async Task<Result<string>> GetSchemaCoreAsync(VerifiedSchemaTarget verified, string objectName, SchemaRenderingContext? context, CancellationToken cancellationToken)
    {
        DatabaseTargetContext target = verified.Target;
        try
        {
            await using var connection = _connectionFactory.CreateTargetConnection(target, verified.Access.LoginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, verified.Access.LoginLevel, cancellationToken);

            var typeCode = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
                connection, "SELECT RTRIM(type) FROM sys.objects WHERE object_id = OBJECT_ID(@ObjectName)",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["ObjectName"] = new SqlParameterValue(objectName, DbType.String) });

            if (string.IsNullOrEmpty(typeCode))
            {
                return SqlToAiError.ObjectNotFound(objectName);
            }

            return await RenderPrimarySchemaAsync(connection, target, verified.Access, objectName, typeCode, context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve schema for {ObjectName} in database {DatabaseName}.", objectName, target.QualifiedName);
            return ex is PrimaryConnectionException ? SqlToAiErrorMapper.MapException(ex) : SqlToAiError.QueryError(ex.Message);
        }
    }

    private async Task<string> RenderPrimarySchemaAsync(DbConnection connection, DatabaseTargetContext target, TargetAccess access, string objectName,
        string typeCode, SchemaRenderingContext? context, CancellationToken cancellationToken, SchemaObjectIdentity? interactiveIdentity = null)
    {
        if (typeCode == "U")
            return await _tableSchemaRenderer.GetTableSchemaMarkdownAsync(connection, target, access, objectName, cancellationToken, context, interactiveIdentity);
        if (typeCode == "V")
        {
            string table = await _tableSchemaRenderer.GetTableSchemaMarkdownAsync(connection, target, access, objectName, cancellationToken, context, interactiveIdentity);
            return table + await TableSchemaRenderer.GetViewDefinitionMarkdownAsync(connection, objectName, cancellationToken);
        }
        return await TableSchemaRenderer.GetRoutineSchemaMarkdownAsync(connection, objectName, cancellationToken, context);
    }

    public Task<Result<string>> GetSchemaForeignKeysAsync(string databaseName, string tableName, CancellationToken cancellationToken = default) =>
        ExecuteDetailQueryAsync(databaseName, tableName, "foreign keys",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetSchemaForeignKeysAsync(connection, tableName, selectedTarget.QualifiedName, ct),
            cancellationToken);

    public Task<Result<string>> GetSchemaIndexesAsync(string databaseName, string tableName, CancellationToken cancellationToken = default) =>
        ExecuteDetailQueryAsync(databaseName, tableName, "indexes",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetSchemaIndexesAsync(connection, tableName, selectedTarget.QualifiedName, ct),
            cancellationToken);

    public Task<Result<string>> GetExportSchemaForeignKeysAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportSchemaForeignKeysAsync(verified, context, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportSchemaForeignKeysAsync(VerifiedSchemaTarget verified, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => ExecuteDetailQueryAsync(verified, context.Source.DisplayName, "foreign keys",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetSchemaForeignKeysAsync(connection, context.Source.QualifiedName, selectedTarget.QualifiedName, ct, context), cancellationToken);

    public Task<Result<string>> GetExportObjectReferencesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportObjectReferencesAsync(verified, context, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportObjectReferencesAsync(VerifiedSchemaTarget verified, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => ExecuteDetailQueryAsync(verified, context.Source.DisplayName, "referencing entities",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetObjectReferencesAsync(connection, context.Source.QualifiedName, selectedTarget.QualifiedName, ct, context), cancellationToken);

    public Task<Result<string>> GetExportSchemaIndexesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportSchemaIndexesAsync(verified, context, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportSchemaIndexesAsync(VerifiedSchemaTarget verified, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => ExecuteDetailQueryAsync(verified, context.Source.DisplayName, "indexes",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetSchemaIndexesAsync(connection, context.Source.QualifiedName, selectedTarget.QualifiedName, ct, context), cancellationToken);

    public Task<Result<string>> GetExportSchemaConstraintsAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportSchemaConstraintsAsync(verified, context, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportSchemaConstraintsAsync(VerifiedSchemaTarget verified, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => ExecuteDetailQueryAsync(verified, context.Source.DisplayName, "constraints",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetSchemaConstraintsAsync(connection, context.Source.QualifiedName, selectedTarget.QualifiedName, ct, context), cancellationToken);

    public Task<Result<string>> GetExportRoutineParametersAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => WithVerifiedTargetAsync(databaseName, verified => GetExportRoutineParametersAsync(verified, context, cancellationToken), cancellationToken);

    public Task<Result<string>> GetExportRoutineParametersAsync(VerifiedSchemaTarget verified, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => ExecuteDetailQueryAsync(verified, context.Source.DisplayName, "routine parameters",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetRoutineParametersAsync(connection, context.Source.QualifiedName, selectedTarget.QualifiedName, ct, context), cancellationToken);

    public Task<Result<string>> GetSchemaConstraintsAsync(string databaseName, string tableName, CancellationToken cancellationToken = default) =>
        ExecuteDetailQueryAsync(databaseName, tableName, "constraints",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetSchemaConstraintsAsync(connection, tableName, selectedTarget.QualifiedName, ct),
            cancellationToken);

    public Task<Result<string>> GetTriggerDefinitionAsync(string databaseName, string tableName, string triggerName, CancellationToken cancellationToken = default) =>
        ExecuteDetailQueryAsync(databaseName, triggerName, "trigger DDL",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetTriggerDefinitionAsync(connection, tableName, triggerName, selectedTarget.QualifiedName, ct),
            cancellationToken);

    public Task<Result<string>> GetObjectReferencesAsync(string databaseName, string objectName, CancellationToken cancellationToken = default) =>
        ExecuteDetailQueryAsync(databaseName, objectName, "referencing entities",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetObjectReferencesAsync(connection, objectName, selectedTarget.QualifiedName, ct),
            cancellationToken);

    public Task<Result<string>> GetRoutineParametersAsync(string databaseName, string routineName, CancellationToken cancellationToken = default) =>
        ExecuteDetailQueryAsync(databaseName, routineName, "routine parameters",
            (connection, selectedTarget, ct) => DetailSchemaRenderer.GetRoutineParametersAsync(connection, routineName, selectedTarget.QualifiedName, ct),
            cancellationToken);

    private Task<Result<string>> ExecuteDetailQueryAsync(
        string databaseName, string objectName, string operationName,
        Func<DbConnection, DatabaseTargetContext, CancellationToken, Task<Result<string>>> query,
        CancellationToken cancellationToken)
        => WithVerifiedTargetAsync(databaseName, verified => ExecuteDetailQueryAsync(verified, objectName, operationName, query, cancellationToken), cancellationToken);

    private async Task<Result<string>> ExecuteDetailQueryAsync(
        VerifiedSchemaTarget verified,
        string objectName,
        string operationName,
        Func<DbConnection, DatabaseTargetContext, CancellationToken, Task<Result<string>>> query,
        CancellationToken cancellationToken)
    {
        DatabaseTargetContext target = verified.Target;
        try
        {
            await using var connection = _connectionFactory.CreateTargetConnection(target, verified.Access.LoginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, verified.Access.LoginLevel, cancellationToken);
            return await query(connection, target, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve {Operation} for {ObjectName} in database {DatabaseName}.", operationName, objectName, target.QualifiedName);
            return ex is PrimaryConnectionException ? SqlToAiErrorMapper.MapException(ex) : SqlToAiError.QueryError(ex.Message);
        }
    }
}
