using SqlToAi.Database;

namespace SqlToAi.Mcp;

/// <summary>
/// Builds and returns the canonical list of all MCP tool definitions exposed by this server.
/// This is the single source of truth for <c>tools/list</c> responses.
/// All tool names, argument names, and type information reference <see cref="McpConstants"/>
/// — no string literals appear here.
/// </summary>
public sealed class ToolRegistry
{
    private readonly IReadOnlyList<ToolDefinition> _tools;

    /// <summary>Initializes the registry and pre-builds all tool definitions.</summary>
    public ToolRegistry()
    {
        _tools = BuildTools();
    }

    /// <summary>Returns the full list of registered tool definitions.</summary>
    public IReadOnlyList<ToolDefinition> GetAll() => _tools;

    // -------------------------------------------------------------------------
    // Private builders — one method per tool keeps diffs minimal
    // -------------------------------------------------------------------------

    private static IReadOnlyList<ToolDefinition> BuildTools() =>
    [
        BuildListServers(),
        BuildListDatabases(),
        BuildSearchDatabases(),
        BuildGetEnvironment(),
        BuildValidateQuery(),
        BuildExplainQuery(),
        BuildSearchObjects(),
        BuildGetSchema(),
        BuildExportSchema(),
        BuildGetSchemaForeignKeys(),
        BuildGetSchemaIndexes(),
        BuildGetSchemaConstraints(),
        BuildGetTriggerDefinition(),
        BuildGetObjectReferences(),
        BuildGetRoutineParameters(),
        BuildExecuteQuery(),
        BuildExportData(),
        BuildExecuteFile(),
        BuildCompareQueries(),
        BuildMeasurePerformance(),
        BuildBenchmarkOptimization(),
        BuildSuggestIndexes(),
        BuildRefresh()
    ];

    private static ToolDefinition BuildRefresh() => new()
    {
        Name = McpConstants.ToolRefresh,
        Description = McpConstants.RefreshDescription,
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgServer] = StringParam(McpConstants.RefreshServerDescription)
            },
            Required = []
        }
    };

    private static ToolDefinition BuildListServers() => new()
    {
        Name = McpConstants.ToolListServers,
        Description = "Lists all configured named server aliases available for database routing.",
        InputSchema = NoArgs()
    };

    private static ToolDefinition BuildListDatabases() => new()
    {
        Name = McpConstants.ToolListDatabases,
        Description = "Lists all databases on the specified server alias that at least one configured access-level login can access (discovered from SQL Server permissions).",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgServer] = StringParam("The named server alias to list databases for.")
            },
            Required = [McpConstants.ArgServer]
        }
    };

    private static ToolDefinition BuildSearchDatabases() => new()
    {
        Name = McpConstants.ToolSearchDatabases,
        Description = "Filters the list of allowed databases on the specified server alias by a partial search term.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgServer] = StringParam("The named server alias to search databases on."),
                [McpConstants.ArgSearchTerm] = StringParam("Substring to filter database names by.")
            },
            Required = [McpConstants.ArgServer, McpConstants.ArgSearchTerm]
        }
    };

    private static ToolDefinition BuildGetEnvironment() => new()
    {
        Name = McpConstants.ToolGetEnvironment,
        Description = "Retrieves SQL Server version, edition, compatibility level, collation, state, and read-only status for the target database.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgDatabase] = StringParam(McpConstants.DatabaseTargetDescription)
            },
            Required = [McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildValidateQuery() => new()
    {
        Name = McpConstants.ToolValidateQuery,
        Description = ExecutionToolDescriptions.ValidateQuery,
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgQuery]      = StringParam("The SQL query to validate."),
                [McpConstants.ArgDatabase]   = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgParameters] = new() { Type = "object", Description = "Optional dictionary of typed SQL parameters (e.g. {\"CustomerId\": 42} or {\"val\": {\"value\": \"123\", \"dbType\": \"AnsiString\"}})." }
            },
            Required = [McpConstants.ArgQuery, McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildExplainQuery() => new()
    {
        Name = McpConstants.ToolExplainQuery,
        Description = ExecutionToolDescriptions.ExplainQuery,
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgQuery]      = StringParam("The SQL query to inspect the estimated execution plan for."),
                [McpConstants.ArgDatabase]   = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgParameters] = new() { Type = "object", Description = "Optional dictionary of typed SQL parameters (e.g. {\"CustomerId\": 42} or {\"val\": {\"value\": \"123\", \"dbType\": \"AnsiString\"}})." }
            },
            Required = [McpConstants.ArgQuery, McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildSearchObjects() => new()
    {
        Name = McpConstants.ToolSearchObjects,
        Description = "Searches for database objects (tables, views, procedures, triggers) by name using LIKE.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgSearchTerm] = StringParam("Partial object name to search for."),
                [McpConstants.ArgMaxResults] = new() { Type = "integer", Description = "Maximum number of results to return. Optional." },
                [McpConstants.ArgObjectType] = StringParam(
                    "Optional filter on SQL Server type_desc. Common values: 'USER_TABLE', 'VIEW', " +
                    "'SQL_STORED_PROCEDURE', 'SQL_TRIGGER', 'SQL_SCALAR_FUNCTION'. Supports LIKE wildcards (e.g. 'SQL_%')."),
                [McpConstants.ArgDatabase]   = StringParam(McpConstants.DatabaseTargetDescription)
            },
            Required = [McpConstants.ArgSearchTerm, McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildGetSchema() => new()
    {
        Name = McpConstants.ToolGetSchema,
        Description = "Returns enriched primary schemas for tables, views, procedures or functions. " +
            "Omitted/null object_names preserves scalar object_name validation and Markdown. " +
            "Any supplied array (including []) selects a bounded JSON batch: object_name first, then object_names; " +
            "trim names and ignore null/empty/whitespace entries. At least one name must remain. " +
            "Use schema-qualified names when ambiguous. Defaults: 10 inputs before deduplication, 65536 UTF-8 bytes. " +
            "Results retain input order and duplicates with status ok/error/not_returned; complete is true only for all ok. " +
            "Errors or response_limit omissions set isError; request detail sections separately.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgObjectName] = NullableParameter("string", "Optional scalar name; required when object_names is absent/null."),
                [McpConstants.ArgObjectNames] = NullableParameter("array", "Optional array of names. A supplied array selects batch mode, including [].",
                    NullableParameter("string", "Object name; null/empty/whitespace entries are ignored.")),
                [McpConstants.ArgDatabase] = StringParam(McpConstants.DatabaseTargetDescription)
            },
            Required = [McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildExportSchema() => new()
    {
        Name = McpConstants.ToolExportSchema,
        Description = "Deliberately creates persistent schema documentation on the SERVER filesystem. " +
            "Can produce a large dump with many files and take substantial time; the agent needs access to that filesystem. " +
            "Requires database access (SchemaOnly is sufficient) and server process write permissions. " +
            "Explicit scope selected requires object_name and/or object_names; all exports the whole permitted catalog and rejects non-empty selections. " +
            "Names are scalar-first, trimmed, with null/empty/whitespace ignored; use schema-qualified names when ambiguous. " +
            "Selected export resolves all names before writes, deduplicates objects and does not expand dependencies. " +
            "output_path must be a fully qualified Windows drive-rooted or UNC directory, absent or completely empty. " +
            "Relative, drive/root-relative, URL and device-namespace paths are rejected. " +
            "Returns compact JSON status completed/failed/cancelled, resolved output_path when valid, partial_output and catalog error/reason; no contents. " +
            "Failures/cancellation set isError and retain files/child directories (partial_output=true, including incomplete files); an empty root alone is false. " +
            "Retry with an empty root, otherwise a new or manually emptied directory. No automatic cleanup. " +
            "Offline UTF-8 Markdown schema documentation, not a SQL backup; batch response limits do not apply. Existing command timeouts and cancellation apply.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgDatabase] = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgScope] = StringParam("Required explicit scope: selected or all. Never defaults to all."),
                [McpConstants.ArgOutputPath] = StringParam("Required fully qualified Windows server directory: drive-rooted or UNC; absent or completely empty."),
                [McpConstants.ArgObjectName] = NullableParameter("string", "Optional scalar selection name."),
                [McpConstants.ArgObjectNames] = NullableParameter("array", "Optional selection array; combine after scalar, ignoring null/empty/whitespace entries.",
                    NullableParameter("string", "Object name; null/empty/whitespace entries are ignored."))
            },
            Required = [McpConstants.ArgDatabase, McpConstants.ArgScope, McpConstants.ArgOutputPath]
        }
    };

    private static ToolParameterDefinition NullableParameter(string type, string description, ToolParameterDefinition? items = null) => new()
    {
        Type = null,
        Description = description,
        AnyOf = [new() { Type = type, Items = items }, new() { Type = "null" }]
    };

    private static ToolDefinition BuildGetSchemaForeignKeys() =>
        BuildObjectDetailTool(McpConstants.ToolGetSchemaForeignKeys, "Returns all inbound and outbound foreign keys for a table as a Markdown table.");

    private static ToolDefinition BuildGetSchemaIndexes() =>
        BuildObjectDetailTool(McpConstants.ToolGetSchemaIndexes, "Returns all indexes (PK, Unique, Non-Clustered) including key and included columns for a table.");

    private static ToolDefinition BuildGetSchemaConstraints() =>
        BuildObjectDetailTool(McpConstants.ToolGetSchemaConstraints, "Returns all Default and Check constraints including their definition texts for a table.");

    private static ToolDefinition BuildGetTriggerDefinition() => new()
    {
        Name = McpConstants.ToolGetTriggerDefinition,
        Description = "Returns the full CREATE TRIGGER DDL definition of a DML trigger.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgObjectName]  = StringParam("The name of the parent table or view."),
                [McpConstants.ArgTriggerName] = StringParam("The name of the trigger."),
                [McpConstants.ArgDatabase]    = StringParam(McpConstants.DatabaseTargetDescription)
            },
            Required = [McpConstants.ArgObjectName, McpConstants.ArgTriggerName, McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildGetObjectReferences() =>
        BuildObjectDetailTool(McpConstants.ToolGetObjectReferences, "Returns all objects that reference or are referenced by the specified table or view.");

    private static ToolDefinition BuildGetRoutineParameters() =>
        BuildObjectDetailTool(McpConstants.ToolGetRoutineParameters, "Returns all parameters (name, type, direction) of a stored procedure or function.");

    private static ToolDefinition BuildExecuteQuery() => new()
    {
        Name = McpConstants.ToolExecuteQuery,
        Description = "Executes a single SQL statement and returns results as JSON lines with execution metrics (rows, latency, CPU, logical reads). " +
            "ReadOnly and ReadOnlyAnonymized databases enforce rollback protection and block writes; ReadWrite and ReadWriteAnonymized databases commit changes permanently. " +
            "String columns are anonymized when required by access level.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgQuery]             = StringParam("The SQL query to execute."),
                [McpConstants.ArgDatabase]          = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgRequestedRowLimit] = new() { Type = "integer", Description = "Maximum rows to return. Capped by the server's configured maximum. Optional." },
                [McpConstants.ArgParameters]        = new() { Type = "object", Description = "Optional dictionary of typed SQL parameters (e.g. {\"CustomerId\": 42} or {\"val\": {\"value\": \"123\", \"dbType\": \"AnsiString\"}})." }
            },
            Required = [McpConstants.ArgQuery, McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildExportData() => new()
    {
        Name = McpConstants.ToolExportData,
        Description = ExecutionToolDescriptions.ExportData,
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgDatabase]          = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgQuery]             = StringParam("The read-only SQL query to execute and export."),
                [McpConstants.ArgOutputPath]        = StringParam("Required absolute Windows drive-rooted or UNC file path for the exported file."),
                [McpConstants.ArgFormat]            = StringParam("Optional export format ('csv' or 'jsonl'). Defaults to auto-detection from the output_path extension (fallback 'csv')."),
                [McpConstants.ArgOverwrite]         = new() { Type = "boolean", Description = "Whether to overwrite an existing file at output_path. Default is false." },
                [McpConstants.ArgRequestedRowLimit] = new() { Type = "integer", Description = "Maximum rows to export. Capped by the server's configured export maximum. Optional." },
                [McpConstants.ArgParameters]        = new() { Type = "object", Description = "Optional dictionary of typed SQL parameters (e.g. {\"CustomerId\": 42} or {\"val\": {\"value\": \"123\", \"dbType\": \"AnsiString\"}})." }
            },
            Required = [McpConstants.ArgDatabase, McpConstants.ArgQuery, McpConstants.ArgOutputPath]
        }
    };

    private static ToolDefinition BuildExecuteFile() => new()
    {
        Name = McpConstants.ToolExecuteFile,
        Description = ExecutionToolDescriptions.ExecuteFile,
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgFilePath]           = StringParam("Local .sql file path, absolute or relative to the server working directory. Required."),
                [McpConstants.ArgDatabase]           = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgUseTransaction]     = new() { Type = "boolean", Description = ExecutionToolDescriptions.UseTransaction },
                [McpConstants.ArgRequestedRowLimit] = new() { Type = "integer", Description = "Maximum rows returned per SELECT batch. Capped by the server's configured maximum. Optional." },
                [McpConstants.ArgParameters]        = new() { Type = "object", Description = "Optional dictionary of typed SQL parameters for all batches." }
            },
            Required = [McpConstants.ArgFilePath, McpConstants.ArgDatabase]
        }
    };

    private static ToolDefinition BuildCompareQueries() => new()
    {
        Name = McpConstants.ToolCompareQueries,
        Description = "Compares two SQL queries for semantic equivalence (schema, row counts, and database-side EXCEPT set differences) without transferring full datasets.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgDatabase]    = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgQueryA]       = StringParam("Baseline SQL query (Query A). Required."),
                [McpConstants.ArgQueryB]       = StringParam("Candidate SQL query (Query B). Required."),
                [McpConstants.ArgParametersA]  = new() { Type = "object", Description = "Optional dictionary of parameters for Query A." },
                [McpConstants.ArgParametersB]  = new() { Type = "object", Description = "Optional dictionary of parameters for Query B." },
                [McpConstants.ArgParameters]   = new() { Type = "object", Description = "Optional shared dictionary of parameters for both queries." },
                [McpConstants.ArgMaxDiffRows]  = new() { Type = "integer", Description = "Maximum example diff rows to return when queries differ. Default is 5." }
            },
            Required = [McpConstants.ArgDatabase, McpConstants.ArgQueryA, McpConstants.ArgQueryB]
        }
    };

    private static ToolDefinition BuildMeasurePerformance() => new()
    {
        Name = McpConstants.ToolMeasurePerformance,
        Description = "Measures SQL query performance via SET STATISTICS IO/TIME on the actual execution (not an " +
            "estimated plan): returns JSON with metrics (cpu_time_ms, elapsed_time_ms, logical_reads, " +
            "physical_reads, read_ahead_reads), runs_evaluated, warmup_runs, warnings[] " +
            "(type/severity/message/impact from the actual execution plan XML; MissingIndex warnings " +
            "additionally include missing_index_statement with a ready-to-execute CREATE NONCLUSTERED " +
            "INDEX DDL string when key columns are present, null otherwise), has_showplan_permission, " +
            "showplan_note. Use warmup_runs to pre-warm the plan cache (default 1, not measured); " +
            "execution_runs (default 1) controls how many measured runs are averaged into cpu_time_ms/ " +
            "elapsed_time_ms/logical_reads — when execution_runs > 1, metrics additionally include " +
            "min_elapsed_ms/max_elapsed_ms/min_cpu_ms/max_cpu_ms (null when execution_runs = 1). Set " +
            "include_plan_analysis to false to skip execution plan XML analysis. Degrades gracefully " +
            "(has_showplan_permission=false, showplan_note explains why) if SHOWPLAN permission is missing — " +
            "metrics are still returned.",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgDatabase]             = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgQuery]                = StringParam("SQL query to measure. Required."),
                [McpConstants.ArgParameters]           = new() { Type = "object", Description = "Optional dictionary of typed parameters for the query." },
                [McpConstants.ArgWarmupRuns]           = new() { Type = "integer", Description = "Number of initial unmeasured warmup runs (default 1)." },
                [McpConstants.ArgExecutionRuns]        = new() { Type = "integer", Description = "Number of measured execution runs (default 1). When > 1, results include min/avg/max per metric instead of only the average." },
                [McpConstants.ArgIncludePlanAnalysis]  = new() { Type = "boolean", Description = "Whether to attempt actual execution plan XML analysis (default true)." }
            },
            Required = [McpConstants.ArgDatabase, McpConstants.ArgQuery]
        }
    };

    private static ToolDefinition BuildBenchmarkOptimization() => new()
    {
        Name = McpConstants.ToolBenchmarkOptimization,
        Description = "Runs a full optimization benchmark comparing baseline (Query A) vs candidate (Query B): checks " +
            "result set equivalence (via sql_compare_queries semantics) and measures both queries' performance " +
            "(same mechanism as sql_measure_performance, using warmup_runs/execution_runs). Returns JSON with " +
            $"verdict (one of \"{BenchmarkVerdict.Recommended}\" — equivalent and candidate uses less or equal CPU/logical reads " +
            $"with at least one strictly improved; \"{BenchmarkVerdict.NotRecommended}\" — equivalent but candidate uses more CPU or " +
            $"logical reads; \"{BenchmarkVerdict.Neutral}\" — equivalent with identical resource usage; \"{BenchmarkVerdict.UnsafeDueToDataMismatch}\" — " +
            "candidate produces different results or schema, cannot replace baseline), summary (human-readable " +
            "explanation), comparison (schema/row-count/EXCEPT diff result), performance_a/performance_b (full " +
            "sql_measure_performance-style results for each query), and deltas (cpu_time/elapsed_time/ " +
            "logical_reads/physical_reads, each with baseline_value/candidate_value/absolute_delta/ " +
            "percentage_delta — negative percentage_delta means the candidate improved).",
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgDatabase]     = StringParam(McpConstants.DatabaseTargetDescription),
                [McpConstants.ArgQueryA]        = StringParam("Baseline SQL query (Query A). Required."),
                [McpConstants.ArgQueryB]        = StringParam("Candidate SQL query (Query B). Required."),
                [McpConstants.ArgParametersA]   = new() { Type = "object", Description = "Optional dictionary of parameters for Query A." },
                [McpConstants.ArgParametersB]   = new() { Type = "object", Description = "Optional dictionary of parameters for Query B." },
                [McpConstants.ArgParameters]    = new() { Type = "object", Description = "Optional shared dictionary of parameters for both queries." },
                [McpConstants.ArgWarmupRuns]    = new() { Type = "integer", Description = "Number of initial unmeasured warmup runs (default 1)." },
                [McpConstants.ArgExecutionRuns] = new() { Type = "integer", Description = "Number of measured execution runs to average (default 1)." }
            },
            Required = [McpConstants.ArgDatabase, McpConstants.ArgQueryA, McpConstants.ArgQueryB]
        }
    };

    private static ToolDefinition BuildSuggestIndexes() =>
        new()
        {
            Name = McpConstants.ToolSuggestIndexes,
            Description = "Returns server-wide cumulative missing-index recommendations sourced from the SQL Server DMVs " +
                "(sys.dm_db_missing_index_group_stats, sys.dm_db_missing_index_details, sys.dm_db_missing_index_columns). " +
                "Each row reports an improvement_score computed as avg_total_user_cost * avg_user_impact * (user_seeks + user_scans), " +
                "the table, the equality/inequality/include column lists, the seek/scan counts, and the last-seek timestamp. " +
                "Output is a Markdown document prefixed with a restart-reset note (DMV data accumulates since the last SQL Server " +
                "restart, so a freshly started server returns little or nothing). Filters: table_name (optional LIKE substring on the " +
                "DMV 'statement' column, e.g. 'Orders' or 'dbo.%'; case-insensitive substring match), min_score (optional " +
                "improvement_score threshold, default 0 = no threshold), top (maximum number of recommendations to return, " +
                "default 10). Degrades gracefully (returns a structured permission note instead of a hard error) if the database " +
                "user lacks the server-scoped VIEW SERVER STATE permission — see docs/architecture-spec.md §G for the grant.",
            InputSchema = new ToolInputSchema
            {
                Properties = new Dictionary<string, ToolParameterDefinition>
                {
                    [McpConstants.ArgDatabase]  = StringParam(McpConstants.DatabaseTargetDescription),
                    [McpConstants.ArgTableName] = StringParam("Optional LIKE filter on the DMV 'statement' column (e.g. 'Orders' or 'dbo.%'). Case-insensitive substring match."),
                    [McpConstants.ArgMinScore]  = new() { Type = "number", Description = "Optional minimum improvement_score threshold; rows below it are excluded. Default 0 (no threshold)." },
                    [McpConstants.ArgTop]       = new() { Type = "integer", Description = "Maximum number of recommendations to return. Default 10." }
                },
                Required = [McpConstants.ArgDatabase]
            }
        };

    // -------------------------------------------------------------------------
    // Shared parameter builders
    // -------------------------------------------------------------------------

    private static ToolInputSchema NoArgs() => new()
    {
        Properties = [],
        Required = []
    };

    private static ToolParameterDefinition StringParam(string description) => new()
    {
        Type = "string",
        Description = description
    };

    /// <summary>
    /// Builds a standard "object-detail" tool that takes an <c>object_name</c> and a
    /// <c>database</c> as required parameters. The five MCP detail tools share this
    /// exact schema; the trigger tool has an additional <c>trigger_name</c> parameter
    /// and therefore does not use this helper.
    /// </summary>
    private static ToolDefinition BuildObjectDetailTool(string name, string description) => new()
    {
        Name = name,
        Description = description,
        InputSchema = new ToolInputSchema
        {
            Properties = new Dictionary<string, ToolParameterDefinition>
            {
                [McpConstants.ArgObjectName] = StringParam("The name of the target object."),
                [McpConstants.ArgDatabase]   = StringParam(McpConstants.DatabaseTargetDescription)
            },
            Required = [McpConstants.ArgObjectName, McpConstants.ArgDatabase]
        }
    };
}
