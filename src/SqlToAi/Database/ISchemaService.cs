using System.Text.Json;
using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Database;

// Access verified once for a target. The export operations take it so that a whole export runs at one level and one login.
public sealed record VerifiedSchemaTarget(DatabaseTargetContext Target, TargetAccess Access);

/// <summary>
/// Service for querying SQL Server database lists, objects, and schemas, rendering them as Markdown for AI consumption.
/// </summary>
public interface ISchemaService
{
    /// <summary>
    /// Lists all configured named server aliases available for database routing.
    /// </summary>
    /// <returns>A list of canonical server aliases.</returns>
    Result<IReadOnlyList<string>> ListServers();

    Task<Result<DatabaseListing>> ListDatabasesAsync(string server, CancellationToken cancellationToken = default);

    Task<Result<DatabaseListing>> SearchDatabasesAsync(string server, string searchTerm, CancellationToken cancellationToken = default);

    Task<Result<VerifiedSchemaTarget>> VerifyTargetAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches for objects (tables, views, procedures, triggers, functions) in the target database.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="searchTerm">The term to search for in object names.</param>
    /// <param name="maxResults">Optional maximum results limit.</param>
    /// <param name="objectType">Optional filter on SQL Server type_desc (e.g. 'USER_TABLE', 'VIEW', 'SQL_STORED_PROCEDURE'). Supports LIKE wildcards.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown string listing the matched objects.</returns>
    Task<Result<string>> SearchObjectsAsync(string databaseName, string searchTerm, int? maxResults = null, string? objectType = null, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(string databaseName, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(
        string databaseName, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportTriggerDefinitionAsync(string databaseName, SchemaObject trigger, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the primary schema for a table, view, stored procedure, or function.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="objectName">The object name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown representation of the object's schema.</returns>
    Task<Result<string>> GetSchemaAsync(string databaseName, string objectName, CancellationToken cancellationToken = default);

    Task<Result<SchemaBatchResponse>> GetSchemaBatchAsync(
        string databaseName, JsonElement objectName = default, JsonElement objectNames = default, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaForeignKeysAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportObjectReferencesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaIndexesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaConstraintsAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportRoutineParametersAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves outgoing and incoming foreign keys for a table.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown table listing the foreign keys.</returns>
    Task<Result<string>> GetSchemaForeignKeysAsync(string databaseName, string tableName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves indexes for a table.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown table listing the indexes.</returns>
    Task<Result<string>> GetSchemaIndexesAsync(string databaseName, string tableName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves default and check constraints for a table.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown table listing the constraints.</returns>
    Task<Result<string>> GetSchemaConstraintsAsync(string databaseName, string tableName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the DDL definition of a specific trigger.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="tableName">The parent table name.</param>
    /// <param name="triggerName">The trigger name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown code block containing the trigger definition SQL.</returns>
    Task<Result<string>> GetTriggerDefinitionAsync(string databaseName, string tableName, string triggerName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves static database references using sys.dm_sql_referencing_entities.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="objectName">The object name (table/view).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown list of referencing entities.</returns>
    Task<Result<string>> GetObjectReferencesAsync(string databaseName, string objectName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves parameters and return types for a stored procedure or function.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="routineName">The procedure or function name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Markdown table of parameters.</returns>
    Task<Result<string>> GetRoutineParametersAsync(string databaseName, string routineName, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(VerifiedSchemaTarget target, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(VerifiedSchemaTarget target, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportTriggerDefinitionAsync(VerifiedSchemaTarget target, SchemaObject trigger, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaForeignKeysAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportObjectReferencesAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaIndexesAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaConstraintsAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportRoutineParametersAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default);
}
