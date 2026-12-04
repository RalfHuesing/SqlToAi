using System.Data;
using System.Data.Common;
using SqlToAi.Domain;

namespace SqlToAi.Database;

internal static class DetailSchemaRenderer
{
    internal const string DdlUnavailableNote =
        "*Definition not available — either the object is encrypted, or the configured login lacks VIEW DEFINITION permission on it.*";

    internal const string DdlNoPermissionNote =
        "*Definition not available — the configured login lacks VIEW DEFINITION permission on this object.*";

    internal const string DdlEncryptedNote =
        "*Definition not available — the object is encrypted.*";

    internal const string ReferencesMayBeIncompleteNote =
        "References may be incomplete: the login lacks database-level VIEW DEFINITION, so referencing objects it cannot see are not listed.";

    private const string ConstraintNoPermissionMarker = "n/a (no VIEW DEFINITION)";
    private const string ConstraintUnavailableMarker = "n/a (definition unavailable)";

    // A NULL definition means either encryption or missing VIEW DEFINITION; SQL Server returns NULL in both cases.
    internal static async Task<string> ResolveDdlUnavailableNoteAsync(DbConnection connection, string objectName, int? objectId, CancellationToken cancellationToken)
    {
        string idExpression = objectId.HasValue ? "@DefinitionObjectId" : "OBJECT_ID(@DefinitionObject)";
        int? permitted = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<int?>(
            connection,
            $"DECLARE @id int = {idExpression}; SELECT HAS_PERMS_BY_NAME(QUOTENAME(OBJECT_SCHEMA_NAME(@id)) + N'.' + QUOTENAME(OBJECT_NAME(@id)), N'OBJECT', N'VIEW DEFINITION')",
                static row => row.GetNullableInt32(0), cancellationToken,
                parameters: objectId.HasValue
                    ? new Dictionary<string, object?> { ["DefinitionObjectId"] = new SqlParameterValue(objectId, DbType.Int32) }
                    : new Dictionary<string, object?> { ["DefinitionObject"] = new SqlParameterValue(objectName, DbType.String) });

        return permitted switch
        {
            0 => DdlNoPermissionNote,
            1 => DdlEncryptedNote,
            _ => DdlUnavailableNote
        };
    }

    // Without this check, detail queries on a procedure or function silently return an empty result instead of signalling the wrong object type.
    private static async Task<Result<string>?> ValidateTableOrViewAsync(DbConnection connection, string objectName, CancellationToken cancellationToken)
    {
        string? objectType = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
            connection, "SELECT RTRIM(type) FROM sys.objects WHERE object_id = OBJECT_ID(@ObjectName)",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["ObjectName"] = new SqlParameterValue(objectName, DbType.String) });

        if (string.IsNullOrEmpty(objectType))
        {
            return SqlToAiError.ObjectNotFound(objectName);
        }

        if (objectType != SqlServerObjectType.UserTable && objectType != SqlServerObjectType.View)
        {
            return SqlToAiError.InvalidDetailQueryType(objectName);
        }

        return null;
    }

    public static async Task<Result<string>> GetSchemaForeignKeysAsync(DbConnection connection, string tableName, string databaseName, CancellationToken cancellationToken, SchemaRenderingContext? context = null)
    {
        var typeCheck = await ValidateTableOrViewAsync(connection, tableName, cancellationToken);
        if (typeCheck is not null)
        {
            return typeCheck;
        }

        string sql = """
            SELECT
                fk.name AS ForeignKeyName,
                object_schema_name(fk.parent_object_id) AS ParentSchemaName,
                object_name(fk.parent_object_id) AS ParentObjectName,
                object_schema_name(fk.referenced_object_id) AS ReferencedSchemaName,
                object_name(fk.referenced_object_id) AS ReferencedObjectName,
                schema_name(fk.schema_id) + '.' + object_name(fk.parent_object_id) AS ParentTable,
                col.name AS ParentColumn,
                schema_name(fk.schema_id) + '.' + object_name(fk.referenced_object_id) AS ReferencedTable,
                refcol.name AS ReferencedColumn
            FROM sys.foreign_keys fk
            INNER JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
            INNER JOIN sys.columns col ON fkc.parent_object_id = col.object_id AND fkc.parent_column_id = col.column_id
            INNER JOIN sys.columns refcol ON fkc.referenced_object_id = refcol.object_id AND fkc.referenced_column_id = refcol.column_id
            WHERE fk.parent_object_id = OBJECT_ID(@TableName)
               OR fk.referenced_object_id = OBJECT_ID(@TableName)
            ORDER BY ParentTable, ForeignKeyName, fkc.constraint_column_id
            """;

        var rows = await DatabaseCommandExecutor.QueryAsync<ForeignKeyRow>(
            connection, sql,
                ReadForeignKeyRow, cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(tableName, DbType.String) });

        // Composite-key FKs yield one row per column pair; regroup so counts match the Discovery Index.
        var fkGroups = rows.GroupBy(r => new { r.ForeignKeyName, r.ParentTable, r.ReferencedTable, r.ParentSchemaName, r.ParentObjectName, r.ReferencedSchemaName, r.ReferencedObjectName });

        var renderedRows = new List<string[]>();
        foreach (var g in fkGroups)
        {
            var parentColumns = g.Select(r => r.ParentColumn).ToList();
            var referencedColumns = g.Select(r => r.ReferencedColumn).ToList();
            string parentTable = context is null ? g.Key.ParentTable : $"{g.Key.ParentSchemaName}.{g.Key.ParentObjectName}";
            string referencedTable = context is null ? g.Key.ReferencedTable : $"{g.Key.ReferencedSchemaName}.{g.Key.ReferencedObjectName}";
            string parentLabel = FormatColumnReference(parentTable, parentColumns);
            string referencedLabel = FormatColumnReference(referencedTable, referencedColumns);
            renderedRows.Add([
                context is null ? g.Key.ForeignKeyName : OfflineSqlNameFormatter.Text(g.Key.ForeignKeyName),
                context?.ObjectLink(g.Key.ParentSchemaName, g.Key.ParentObjectName, parentLabel) ?? parentLabel,
                "→",
                context?.ObjectLink(g.Key.ReferencedSchemaName, g.Key.ReferencedObjectName, referencedLabel) ?? referencedLabel
            ]);
        }

        if (renderedRows.Count == 0)
        {
            return context is null ? $"No foreign keys found for table '{tableName}' in database '{databaseName}'."
                : $"No foreign keys found for table {OfflineSqlNameFormatter.Code(context.Source.DisplayName)} in database {OfflineSqlNameFormatter.Code(databaseName)}.";
        }

        return $"# Foreign Keys for {(context is null ? $"`{tableName}`" : OfflineSqlNameFormatter.Code(context.Source.DisplayName))}\n\n" + MarkdownTableRenderer.Render(["FK Name", "Source Column", "Dir", "Reference Column"], renderedRows);
    }

    private static string FormatColumnReference(string table, List<string> columns) =>
        columns.Count == 1 ? $"{table}.{columns[0]}" : $"{table} ({string.Join(", ", columns)})";

    public static async Task<Result<string>> GetSchemaIndexesAsync(DbConnection connection, string tableName, string databaseName, CancellationToken cancellationToken, SchemaRenderingContext? context = null)
    {
        var typeCheck = await ValidateTableOrViewAsync(connection, tableName, cancellationToken);
        if (typeCheck is not null)
        {
            return typeCheck;
        }

        string sql = """
            SELECT 
                i.name AS IndexName,
                i.type_desc AS IndexType,
                i.is_unique AS IsUnique,
                i.is_primary_key AS IsPrimaryKey,
                c.name AS ColumnName,
                ic.is_included_column AS IsIncluded
            FROM sys.indexes i
            INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            WHERE i.object_id = OBJECT_ID(@TableName)
              AND i.is_hypothetical = 0
            ORDER BY i.index_id, ic.key_ordinal, ic.is_included_column
            """;

        var rows = await DatabaseCommandExecutor.QueryAsync<IndexRow>(
            connection, sql,
                ReadIndexRow, cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(tableName, DbType.String) });

        var indexGroups = rows.GroupBy(r => new { IndexName = r.IndexName, IndexType = r.IndexType, IsUnique = r.IsUnique, IsPrimaryKey = r.IsPrimaryKey });

        var renderedRows = new List<string[]>();
        foreach (var g in indexGroups)
        {
            var keys = new List<string>();
            var includes = new List<string>();

            foreach (var col in g)
            {
                if (col.IsIncluded)
                {
                    includes.Add(context is null ? col.ColumnName : OfflineSqlNameFormatter.Text(col.ColumnName));
                }
                else
                {
                    keys.Add(context is null ? col.ColumnName : OfflineSqlNameFormatter.Text(col.ColumnName));
                }
            }

            string properties = g.Key.IsPrimaryKey ? "Primary Key" : (g.Key.IsUnique ? "Unique" : "Standard");
            renderedRows.Add([
                context is null ? g.Key.IndexName ?? "HEAP" : OfflineSqlNameFormatter.Text(g.Key.IndexName ?? "HEAP"),
                g.Key.IndexType,
                properties,
                string.Join(", ", keys),
                string.Join(", ", includes)
            ]);
        }

        if (renderedRows.Count == 0)
        {
            return context is null ? $"No indexes found for table '{tableName}' in database '{databaseName}'."
                : $"No indexes found for table {OfflineSqlNameFormatter.Code(context.Source.DisplayName)} in database {OfflineSqlNameFormatter.Code(databaseName)}.";
        }

        return $"# Indexes for {(context is null ? $"`{tableName}`" : OfflineSqlNameFormatter.Code(context.Source.DisplayName))}\n\n" + MarkdownTableRenderer.Render(["Index Name", "Type", "Property", "Keys", "Included Columns"], renderedRows);
    }

    public static async Task<Result<string>> GetSchemaConstraintsAsync(DbConnection connection, string tableName, string databaseName, CancellationToken cancellationToken, SchemaRenderingContext? context = null)
    {
        var typeCheck = await ValidateTableOrViewAsync(connection, tableName, cancellationToken);
        if (typeCheck is not null)
        {
            return typeCheck;
        }

        string defaultSql = """
            SELECT 
                dc.name AS ConstraintName,
                c.name AS ColumnName,
                dc.definition AS Definition
            FROM sys.default_constraints dc
            INNER JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
            WHERE dc.parent_object_id = OBJECT_ID(@TableName)
            """;

        string checkSql = """
            SELECT 
                cc.name AS ConstraintName,
                c.name AS ColumnName,
                cc.definition AS Definition
            FROM sys.check_constraints cc
            LEFT JOIN sys.columns c ON cc.parent_object_id = c.object_id AND cc.parent_column_id = c.column_id
            WHERE cc.parent_object_id = OBJECT_ID(@TableName)
            """;

        var defaultConstraints = await DatabaseCommandExecutor.QueryAsync<ConstraintRow>(
            connection, defaultSql,
                ReadConstraintRow, cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(tableName, DbType.String) });

        var checkConstraints = await DatabaseCommandExecutor.QueryAsync<ConstraintRow>(
            connection, checkSql,
                ReadConstraintRow, cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(tableName, DbType.String) });

        string? missingDefinitionMarker = null;
        if (defaultConstraints.Concat(checkConstraints).Any(c => string.IsNullOrWhiteSpace(c.Definition)))
        {
            int? permitted = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<int?>(
                connection,
                "SELECT HAS_PERMS_BY_NAME(QUOTENAME(OBJECT_SCHEMA_NAME(OBJECT_ID(@DefinitionObject))) + N'.' + QUOTENAME(OBJECT_NAME(OBJECT_ID(@DefinitionObject))), N'OBJECT', N'VIEW DEFINITION')",
                    static row => row.GetNullableInt32(0), cancellationToken,
                    parameters: new Dictionary<string, object?> { ["DefinitionObject"] = new SqlParameterValue(tableName, DbType.String) });
            missingDefinitionMarker = permitted == 0 ? ConstraintNoPermissionMarker : ConstraintUnavailableMarker;
        }

        string DefinitionCell(ConstraintRow row) => string.IsNullOrWhiteSpace(row.Definition) ? missingDefinitionMarker! : row.Definition;

        var renderedRows = new List<string[]>();
        foreach (var dc in defaultConstraints)
        {
            renderedRows.Add([context is null ? dc.ConstraintName : OfflineSqlNameFormatter.Text(dc.ConstraintName), context is null ? dc.ColumnName ?? "" : OfflineSqlNameFormatter.Text(dc.ColumnName ?? ""), "DEFAULT", DefinitionCell(dc)]);
        }
        foreach (var cc in checkConstraints)
        {
            renderedRows.Add([context is null ? cc.ConstraintName : OfflineSqlNameFormatter.Text(cc.ConstraintName), context is null ? cc.ColumnName ?? "" : OfflineSqlNameFormatter.Text(cc.ColumnName ?? ""), "CHECK", DefinitionCell(cc)]);
        }

        if (renderedRows.Count == 0)
        {
            return context is null ? $"No default or check constraints found for table '{tableName}' in database '{databaseName}'."
                : $"No default or check constraints found for table {OfflineSqlNameFormatter.Code(context.Source.DisplayName)} in database {OfflineSqlNameFormatter.Code(databaseName)}.";
        }

        return $"# Constraints for {(context is null ? $"`{tableName}`" : OfflineSqlNameFormatter.Code(context.Source.DisplayName))}\n\n" + MarkdownTableRenderer.Render(["Constraint Name", "Column", "Type", "Definition"], renderedRows);
    }

    public static async Task<Result<string>> GetTriggerDefinitionAsync(DbConnection connection, string tableName, string triggerName, string databaseName, CancellationToken cancellationToken)
    {
        var tName = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
            connection, "SELECT name FROM sys.triggers WHERE name = @TriggerName AND parent_id = OBJECT_ID(@TableName)",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?>
                {
                    ["TriggerName"] = new SqlParameterValue(triggerName, DbType.String),
                    ["TableName"] = new SqlParameterValue(tableName, DbType.String)
                });

        if (string.IsNullOrEmpty(tName))
        {
            return SqlToAiError.ObjectNotFound(triggerName);
        }

        string? definition = await ReadTriggerDefinitionAsync(connection, triggerName, null, cancellationToken);
        string? note = string.IsNullOrWhiteSpace(definition) ? await ResolveDdlUnavailableNoteAsync(connection, triggerName, null, cancellationToken) : null;
        return RenderTriggerDefinition(triggerName, tableName, definition, note);
    }

    public static async Task<Result<string>> GetExportTriggerDefinitionAsync(DbConnection connection, SchemaObject trigger, CancellationToken cancellationToken)
    {
        var identity = trigger.Identity;
        var parent = trigger.Parent;
        if (identity.Kind != SchemaObjectKind.Trigger || parent is null || parent.Kind is not (SchemaObjectKind.Table or SchemaObjectKind.View))
        {
            return SqlToAiError.InvalidParameters("Export trigger identity requires a table or view parent.");
        }

        // Validate the discovered ID, original SQL names, and parent association together.
        // Module lookup below uses this same ID rather than resolving a simple name again.
        int? objectId = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<int?>(
            connection, """
            SELECT t.object_id
            FROM sys.triggers t
            INNER JOIN sys.objects o ON o.object_id = t.object_id
            INNER JOIN sys.objects parent ON parent.object_id = t.parent_id
            WHERE t.object_id = @ObjectId AND t.parent_class = 1
              AND t.parent_id = @ParentObjectId
              AND o.type = 'TR' AND o.is_ms_shipped = 0
              AND o.schema_id = SCHEMA_ID(@SchemaName) AND o.name = @ObjectName
              AND parent.schema_id = SCHEMA_ID(@ParentSchemaName) AND parent.name = @ParentObjectName
              AND parent.type = @ParentType
            """,
                static row => row.GetNullableInt32(0), cancellationToken,
                parameters: new Dictionary<string, object?>
                {
                    ["ObjectId"] = new SqlParameterValue(identity.ObjectId, DbType.Int32),
                    ["SchemaName"] = new SqlParameterValue(identity.SchemaName, DbType.String),
                    ["ObjectName"] = new SqlParameterValue(identity.ObjectName, DbType.String),
                    ["ParentObjectId"] = new SqlParameterValue(parent.ObjectId, DbType.Int32),
                    ["ParentSchemaName"] = new SqlParameterValue(parent.SchemaName, DbType.String),
                    ["ParentObjectName"] = new SqlParameterValue(parent.ObjectName, DbType.String),
                    ["ParentType"] = new SqlParameterValue(parent.Kind == SchemaObjectKind.Table ? "U" : "V", DbType.String)
                });

        if (!objectId.HasValue)
        {
            return SqlToAiError.ObjectNotFound(identity.DisplayName);
        }

        string? definition = await ReadTriggerDefinitionAsync(connection, identity.DisplayName, objectId.Value, cancellationToken);
        string? note = string.IsNullOrWhiteSpace(definition) ? await ResolveDdlUnavailableNoteAsync(connection, identity.DisplayName, objectId.Value, cancellationToken) : null;
        return RenderTriggerDefinition(identity.DisplayName, parent.DisplayName, definition, note, offline: true);
    }

    private static Task<string?> ReadTriggerDefinitionAsync(DbConnection connection, string triggerName, int? objectId, CancellationToken cancellationToken)
        => DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
            connection, objectId.HasValue
                ? "SELECT definition FROM sys.sql_modules WHERE object_id = @ObjectId"
                : "SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(@TriggerName)",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: objectId.HasValue
                    ? new Dictionary<string, object?> { ["ObjectId"] = new SqlParameterValue(objectId, DbType.Int32) }
                    : new Dictionary<string, object?> { ["TriggerName"] = new SqlParameterValue(triggerName, DbType.String) });

    private static string RenderTriggerDefinition(string triggerName, string tableName, string? definition, string? unavailableNote, bool offline = false)
    {
        if (string.IsNullOrWhiteSpace(definition))
        {
            unavailableNote ??= DdlUnavailableNote;
            return offline ? $"*Definition for trigger {OfflineSqlNameFormatter.Code(triggerName)} not available.* {unavailableNote}"
                : $"*Definition for trigger '{triggerName}' not available.* {unavailableNote}";
        }

        return $"# Trigger Definition: {(offline ? OfflineSqlNameFormatter.Code(triggerName) : $"`{triggerName}`")} (on table {(offline ? OfflineSqlNameFormatter.Code(tableName) : $"`{tableName}`")})\n\n```sql\n{definition.Trim()}\n```";
    }

    public static async Task<Result<string>> GetObjectReferencesAsync(DbConnection connection, string objectName, string databaseName, CancellationToken cancellationToken, SchemaRenderingContext? context = null)
    {
        string? objectType = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
            connection, "SELECT RTRIM(type) FROM sys.objects WHERE object_id = OBJECT_ID(@ObjectName)",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["ObjectName"] = new SqlParameterValue(objectName, DbType.String) });

        if (string.IsNullOrEmpty(objectType))
        {
            return SqlToAiError.ObjectNotFound(objectName);
        }

        if (objectType != SqlServerObjectType.UserTable && objectType != SqlServerObjectType.View)
        {
            return SqlToAiError.InvalidReferenceType(objectName);
        }

        string sql = """
            SELECT 
                referencing_schema_name AS SchemaName,
                referencing_entity_name AS EntityName,
                referencing_class_desc AS ClassDescription
            FROM sys.dm_sql_referencing_entities(@ObjectName, 'OBJECT')
            ORDER BY referencing_schema_name, referencing_entity_name
            """;

        var rows = await DatabaseCommandExecutor.QueryAsync<ReferenceRow>(
            connection, sql,
                ReadReferenceRow, cancellationToken,
                parameters: new Dictionary<string, object?> { ["ObjectName"] = new SqlParameterValue(objectName, DbType.String) });

        var renderedRows = new List<string[]>();
        foreach (var r in rows)
        {
            renderedRows.Add([context is null ? r.SchemaName : OfflineSqlNameFormatter.Text(r.SchemaName), context?.ObjectLink(r.SchemaName, r.EntityName, r.EntityName) ?? r.EntityName, r.ClassDescription]);
        }

        // Dependency metadata is filtered by visibility, so a login without VIEW DEFINITION sees an empty or partial list rather than an error.
        int? databasePermitted = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<int?>(
            connection, "SELECT HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'VIEW DEFINITION')",
                static row => row.GetNullableInt32(0), cancellationToken);
        bool mayBeIncomplete = databasePermitted == 0;

        if (renderedRows.Count == 0)
        {
            string qualifier = mayBeIncomplete ? "visible " : "";
            string none = context is null ? $"No {qualifier}objects reference '{objectName}' in database '{databaseName}'."
                : $"No {qualifier}objects reference {OfflineSqlNameFormatter.Code(context.Source.DisplayName)} in database {OfflineSqlNameFormatter.Code(databaseName)}.";
            return mayBeIncomplete ? $"{none} {ReferencesMayBeIncompleteNote}" : none;
        }

        string table = $"# Referencing Entities for {(context is null ? $"`{objectName}`" : OfflineSqlNameFormatter.Code(context.Source.DisplayName))}\n\n" + MarkdownTableRenderer.Render(["Schema", "Entity Name", "Type"], renderedRows);
        return mayBeIncomplete ? $"{table}\n*{ReferencesMayBeIncompleteNote}*" : table;
    }

    public static async Task<Result<string>> GetRoutineParametersAsync(DbConnection connection, string routineName, string databaseName, CancellationToken cancellationToken, SchemaRenderingContext? context = null)
    {
        string? objectType = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
            connection, "SELECT RTRIM(type) FROM sys.objects WHERE object_id = OBJECT_ID(@RoutineName)",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["RoutineName"] = new SqlParameterValue(routineName, DbType.String) });

        if (string.IsNullOrEmpty(objectType))
        {
            return SqlToAiError.ObjectNotFound(routineName);
        }

        if (objectType != "P" && objectType != "FN" && objectType != "TF" && objectType != "IF")
        {
            return SqlToAiError.InvalidParameterType(routineName);
        }

        string sql = """
            SELECT 
                p.name AS ParameterName,
                t.name AS DataType,
                p.max_length AS MaxLength,
                p.is_output AS IsOutput
            FROM sys.parameters p
            INNER JOIN sys.types t ON p.user_type_id = t.user_type_id
            WHERE p.object_id = OBJECT_ID(@RoutineName)
            ORDER BY p.parameter_id
            """;

        var rows = await DatabaseCommandExecutor.QueryAsync<ParameterRow>(
            connection, sql,
                ReadParameterRow, cancellationToken,
                parameters: new Dictionary<string, object?> { ["RoutineName"] = new SqlParameterValue(routineName, DbType.String) });

        var renderedRows = new List<string[]>();
        foreach (var r in rows)
        {
            string pName = string.IsNullOrWhiteSpace(r.ParameterName) ? "(ReturnValue)" : r.ParameterName;
            renderedRows.Add([
                context is null ? pName : OfflineSqlNameFormatter.Text(pName),
                context is null ? r.DataType : OfflineSqlNameFormatter.Text(r.DataType),
                r.MaxLength == -1 ? "MAX" : r.MaxLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                r.IsOutput ? "Yes" : "No"
            ]);
        }

        if (renderedRows.Count == 0)
        {
            return context is null ? $"Routine '{routineName}' accepts no parameters."
                : $"Routine {OfflineSqlNameFormatter.Code(context.Source.DisplayName)} accepts no parameters.";
        }

        return $"# Parameters for Routine {(context is null ? $"`{routineName}`" : OfflineSqlNameFormatter.Code(context.Source.DisplayName))}\n\n" + MarkdownTableRenderer.Render(["Parameter Name", "Type", "Length", "Output"], renderedRows);
    }

    private sealed class ForeignKeyRow
    {
        public string ParentSchemaName { get; init; } = string.Empty;
        public string ParentObjectName { get; init; } = string.Empty;
        public string ReferencedSchemaName { get; init; } = string.Empty;
        public string ReferencedObjectName { get; init; } = string.Empty;
        public string ForeignKeyName { get; init; } = string.Empty;
        public string ParentTable { get; init; } = string.Empty;
        public string ParentColumn { get; init; } = string.Empty;
        public string ReferencedTable { get; init; } = string.Empty;
        public string ReferencedColumn { get; init; } = string.Empty;
    }

    private sealed class IndexRow
    {
        public string? IndexName { get; init; }
        public string IndexType { get; init; } = string.Empty;
        public bool IsUnique { get; init; }
        public bool IsPrimaryKey { get; init; }
        public string ColumnName { get; init; } = string.Empty;
        public bool IsIncluded { get; init; }
    }

    private sealed class ConstraintRow
    {
        public string ConstraintName { get; init; } = string.Empty;
        public string? ColumnName { get; init; }
        public string Definition { get; init; } = string.Empty;
    }

    private sealed class ReferenceRow
    {
        public string SchemaName { get; init; } = string.Empty;
        public string EntityName { get; init; } = string.Empty;
        public string ClassDescription { get; init; } = string.Empty;
    }

    private sealed class ParameterRow
    {
        public string? ParameterName { get; init; }
        public string DataType { get; init; } = string.Empty;
        public int MaxLength { get; init; }
        public bool IsOutput { get; init; }
    }

    private static ConstraintRow ReadConstraintRow(DatabaseRow row) => new()
    {
        ConstraintName = row.GetString("ConstraintName"),
        ColumnName = row.GetStringOrNull("ColumnName"),
        Definition = row.GetString("Definition")
    };

    private static ForeignKeyRow ReadForeignKeyRow(DatabaseRow row) => new()
    {
        ParentSchemaName = row.GetString("ParentSchemaName"),
        ParentObjectName = row.GetString("ParentObjectName"),
        ReferencedSchemaName = row.GetString("ReferencedSchemaName"),
        ReferencedObjectName = row.GetString("ReferencedObjectName"),
        ForeignKeyName = row.GetString("ForeignKeyName"),
        ParentTable = row.GetString("ParentTable"),
        ParentColumn = row.GetString("ParentColumn"),
        ReferencedTable = row.GetString("ReferencedTable"),
        ReferencedColumn = row.GetString("ReferencedColumn")
    };

    private static IndexRow ReadIndexRow(DatabaseRow row) => new()
    {
        IndexName = row.GetStringOrNull("IndexName"),
        IndexType = row.GetString("IndexType"),
        IsUnique = row.GetBoolean("IsUnique"),
        IsPrimaryKey = row.GetBoolean("IsPrimaryKey"),
        ColumnName = row.GetString("ColumnName"),
        IsIncluded = row.GetBoolean("IsIncluded")
    };

    private static ParameterRow ReadParameterRow(DatabaseRow row) => new()
    {
        ParameterName = row.GetStringOrNull("ParameterName"),
        DataType = row.GetString("DataType"),
        MaxLength = row.GetInt32("MaxLength"),
        IsOutput = row.GetBoolean("IsOutput")
    };

    private static ReferenceRow ReadReferenceRow(DatabaseRow row) => new()
    {
        SchemaName = row.GetString("SchemaName"),
        EntityName = row.GetString("EntityName"),
        ClassDescription = row.GetString("ClassDescription")
    };
}
