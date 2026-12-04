using System.Text.Json;
using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Database;

// Access verified once for a target. The export operations take it so that a whole export runs at one level and one login.
public sealed record VerifiedSchemaTarget(DatabaseTargetContext Target, TargetAccess Access);

public interface ISchemaService
{
    Result<IReadOnlyList<string>> ListServers();

    Task<Result<DatabaseListing>> ListDatabasesAsync(string server, CancellationToken cancellationToken = default);

    Task<Result<DatabaseListing>> SearchDatabasesAsync(string server, string searchTerm, CancellationToken cancellationToken = default);

    Task<Result<VerifiedSchemaTarget>> VerifyTargetAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);

    Task<Result<string>> SearchObjectsAsync(string databaseName, string searchTerm, int? maxResults = null, string? objectType = null, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(string databaseName, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(
        string databaseName, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportTriggerDefinitionAsync(string databaseName, SchemaObject trigger, CancellationToken cancellationToken = default);

    Task<Result<string>> GetSchemaAsync(string databaseName, string objectName, CancellationToken cancellationToken = default);

    Task<Result<SchemaBatchResponse>> GetSchemaBatchAsync(
        string databaseName, JsonElement objectName = default, JsonElement objectNames = default, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaForeignKeysAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportObjectReferencesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaIndexesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportSchemaConstraintsAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetExportRoutineParametersAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default);

    Task<Result<string>> GetSchemaForeignKeysAsync(string databaseName, string tableName, CancellationToken cancellationToken = default);

    Task<Result<string>> GetSchemaIndexesAsync(string databaseName, string tableName, CancellationToken cancellationToken = default);

    Task<Result<string>> GetSchemaConstraintsAsync(string databaseName, string tableName, CancellationToken cancellationToken = default);

    Task<Result<string>> GetTriggerDefinitionAsync(string databaseName, string tableName, string triggerName, CancellationToken cancellationToken = default);

    Task<Result<string>> GetObjectReferencesAsync(string databaseName, string objectName, CancellationToken cancellationToken = default);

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
