using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Cli;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Mcp;
using SqlToAi.Security;

namespace SqlToAi.Tests.Mcp;

internal static class ToolDispatcherTestHelper
{
    public static ToolDispatcher BuildDispatcher(
        ISchemaService? schema = null,
        IEnvironmentService? environment = null,
        IQueryExecutionService? exec = null,
        FakeScriptExecutionService? script = null,
        FakeQueryValidationService? validation = null,
        IExplainQueryService? explainQuery = null,
        DatabaseAnalysisServices? analysis = null,
        SchemaExportService? export = null,
        IDataExportService? dataExport = null,
        ICacheRefreshService? cacheRefresh = null)
    {
        var options = new SqlToAiOptions();
        return new ToolDispatcher(
            schema ?? new FakeSchemaService(),
            environment ?? new FakeEnvironmentService(),
            exec   ?? new FakeQueryExecutionService(),
            script ?? new FakeScriptExecutionService(),
            validation ?? new FakeQueryValidationService(),
            explainQuery ?? new FakeExplainQueryService(),
            analysis ?? new DatabaseAnalysisServices(
                new FakePerformanceMeasurementService(),
                new FakeQueryComparisonService(),
                new FakeOptimizationBenchmarkService(),
                new FakeIndexSuggestionService()),
            Options.Create(options),
            NullLogger<ToolDispatcher>.Instance,
            export ?? new SchemaExportService(schema ?? new FakeSchemaService(), TestTargets.BoundOptions, NullLogger<SchemaExportService>.Instance),
            dataExport ?? new FakeDataExportService(),
            cacheRefresh ?? new FakeCacheRefreshService());
    }

    public static ToolCallParams Call(string toolName, params (string key, object value)[] args)
        => new()
        {
            Name = toolName,
            Arguments = args.ToDictionary(a => a.key, a => (object?)a.value)
        };
}

internal sealed class CountingCache(int entries = 1) : IRefreshableCache
{
    public int InvalidateCalls { get; private set; }
    public List<string?> Servers { get; } = [];

    public int Invalidate(string? serverAlias)
    {
        InvalidateCalls++;
        Servers.Add(serverAlias);
        return entries;
    }
}

internal sealed class FakeCacheRefreshService : ICacheRefreshService
{
    public int RefreshCalls { get; private set; }
    public string? LastServer { get; private set; }
    public Result<CacheRefreshResult>? NextResult { get; set; }

    public Result<CacheRefreshResult> Refresh(string? server)
    {
        RefreshCalls++;
        LastServer = server;
        return NextResult ?? new CacheRefreshResult(server, 0);
    }
}

internal sealed class FakeDataExportService : IDataExportService
{
    public bool ExportCalled { get; private set; }
    public DataExportRequest? LastRequest { get; private set; }
    public Result<DataExportResult>? NextResult { get; set; }

    public Task<Result<DataExportResult>> ExportDataAsync(
        DataExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ExportCalled = true;
        LastRequest = request;
        return Task.FromResult(NextResult ?? (Result<DataExportResult>)new DataExportResult(
            Status: "completed",
            FilePath: request.OutputPath,
            Format: request.Format ?? "csv",
            RowCount: 1,
            FileSizeBytes: 100,
            Columns: [new ExportColumnInfo("Col1", "int")],
            ElapsedMs: 10,
            CpuMs: 5,
            LogicalReads: 2,
            WasAnonymized: false,
            AnonymizedColumns: []));
    }
}

internal sealed class FakeEnvironmentService : IEnvironmentService
{
    public bool GetEnvironmentCalled { get; private set; }
    public string? LastDatabase { get; private set; }
    public DatabaseTargetContext? LastTarget { get; private set; }
    public Result<DatabaseEnvironmentResult>? NextResult { get; set; }

    public Task<Result<DatabaseEnvironmentResult>> GetEnvironmentAsync(
        string databaseName,
        CancellationToken cancellationToken = default)
    {
        GetEnvironmentCalled = true;
        LastDatabase = databaseName;
        return Task.FromResult(NextResult ?? (Result<DatabaseEnvironmentResult>)new DatabaseEnvironmentResult(
            Target: databaseName,
            ProductVersion: "16.0.4180.1",
            ProductMajorVersion: 16,
            Edition: "Developer Edition (64-bit)",
            EngineEdition: 3,
            CompatibilityLevel: 160,
            Collation: "Latin1_General_CI_AS",
            StateDesc: "ONLINE",
            IsReadOnly: false,
            UnavailableFields: []));
    }

    public Task<Result<DatabaseEnvironmentResult>> GetEnvironmentAsync(
        DatabaseTargetContext target,
        CancellationToken cancellationToken = default)
    {
        GetEnvironmentCalled = true;
        LastTarget = target;
        LastDatabase = target.QualifiedName;
        return Task.FromResult(NextResult ?? (Result<DatabaseEnvironmentResult>)new DatabaseEnvironmentResult(
            Target: target.QualifiedName,
            ProductVersion: "16.0.4180.1",
            ProductMajorVersion: 16,
            Edition: "Developer Edition (64-bit)",
            EngineEdition: 3,
            CompatibilityLevel: 160,
            Collation: "Latin1_General_CI_AS",
            StateDesc: "ONLINE",
            IsReadOnly: false,
            UnavailableFields: []));
    }
}

internal sealed class FakeExplainQueryService : IExplainQueryService
{
    public bool ExplainQueryCalled { get; private set; }
    public string? LastDatabase { get; private set; }
    public string? LastQuery { get; private set; }
    public object? LastParameters { get; private set; }
    public DatabaseTargetContext? LastTarget { get; private set; }
    public Result<ExplainQueryResult>? NextResult { get; set; }

    public Task<Result<ExplainQueryResult>> ExplainQueryAsync(
        string databaseName,
        string query,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ExplainQueryCalled = true;
        LastDatabase = databaseName;
        LastQuery = query;
        LastParameters = parameters;
        return Task.FromResult(NextResult ?? (Result<ExplainQueryResult>)new ExplainQueryResult(
            Target: databaseName,
            PlanKind: "estimated",
            Truncated: false,
            Nodes: [new ExplainPlanNode(1, null, "Clustered Index Scan", "Clustered Index Scan", 10.0, 0.003, null, null)],
            Warnings: []));
    }

    public Task<Result<ExplainQueryResult>> ExplainQueryAsync(
        DatabaseTargetContext target,
        string query,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ExplainQueryCalled = true;
        LastTarget = target;
        LastDatabase = target.QualifiedName;
        LastQuery = query;
        LastParameters = parameters;
        return Task.FromResult(NextResult ?? (Result<ExplainQueryResult>)new ExplainQueryResult(
            Target: target.QualifiedName,
            PlanKind: "estimated",
            Truncated: false,
            Nodes: [new ExplainPlanNode(1, null, "Clustered Index Scan", "Clustered Index Scan", 10.0, 0.003, null, null)],
            Warnings: []));
    }
}

internal sealed class FakeScriptExecutionService : IScriptExecutionService
{
    private readonly ScriptExecutionReport _report;

    public FakeScriptExecutionService(ScriptExecutionReport? report = null)
    {
        _report = report ?? new ScriptExecutionReport(
            "script.sql",
            "UTF-8",
            TestConstants.DatabaseName,
            ScriptExecutionStatus.Success,
            ScriptTransactionMode.NotStarted,
            0,
            0,
            0,
            []);
    }

    public bool ExecuteCalled { get; private set; }
    public ScriptExecutionRequest? LastRequest { get; private set; }

    public Task<ScriptExecutionReport> ExecuteAsync(
        ScriptExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ExecuteCalled = true;
        LastRequest = request;
        return Task.FromResult(_report);
    }
}

internal sealed class FakeSchemaService : ISchemaService
{
    public Task<Result<VerifiedSchemaTarget>> VerifyTargetAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(VerifiedSchemaTarget target, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(VerifiedSchemaTarget target, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportTriggerDefinitionAsync(VerifiedSchemaTarget target, SchemaObject trigger, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaForeignKeysAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportObjectReferencesAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaIndexesAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaConstraintsAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportRoutineParametersAsync(VerifiedSchemaTarget target, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaIndexesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaConstraintsAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportRoutineParametersAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportSchemaForeignKeysAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportObjectReferencesAsync(string databaseName, SchemaRenderingContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<SchemaObject>>> GetExportObjectsAsync(string databaseName, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<SchemaObject>>> GetSelectedExportObjectsAsync(string databaseName, IReadOnlyList<string> objectNames, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<string>> GetExportTriggerDefinitionAsync(string databaseName, SchemaObject trigger, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Result<SchemaBatchResponse>> GetSchemaBatchAsync(string databaseName, JsonElement objectName = default, JsonElement objectNames = default, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public bool ListServersCalled { get; private set; }
    public bool ListDatabasesCalled { get; private set; }
    public bool SearchDatabasesCalled { get; private set; }
    public bool GetSchemaCalled { get; private set; }
    public string? LastServer { get; private set; }
    public string? LastDatabase { get; private set; }

    public Result<IReadOnlyList<string>> ListServers()
    {
        ListServersCalled = true;
        return Result<IReadOnlyList<string>>.Success([TestTargets.ServerAlias]);
    }

    public string? ListingNote { get; init; }

    public Task<Result<DatabaseListing>> ListDatabasesAsync(string server, CancellationToken ct = default)
    {
        ListDatabasesCalled = true;
        LastServer = server;
        return Task.FromResult(Result<DatabaseListing>.Success(new DatabaseListing([TestConstants.DatabaseName], ListingNote)));
    }

    public Task<Result<DatabaseListing>> SearchDatabasesAsync(string server, string searchTerm, CancellationToken ct = default)
    {
        SearchDatabasesCalled = true;
        LastServer = server;
        return Task.FromResult(Result<DatabaseListing>.Success(new DatabaseListing([TestConstants.DatabaseName], ListingNote)));
    }

    public Task<Result<string>> SearchObjectsAsync(string db, string searchTerm, int? maxResults = null, string? objectType = null, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# Results")); }

    public Task<Result<string>> GetSchemaAsync(string db, string objectName, CancellationToken ct = default)
    { GetSchemaCalled = true; LastDatabase = db; return Task.FromResult(Result<string>.Success("# Schema")); }

    public Task<Result<string>> GetSchemaForeignKeysAsync(string db, string tableName, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# FK")); }

    public Task<Result<string>> GetSchemaIndexesAsync(string db, string tableName, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# Idx")); }

    public Task<Result<string>> GetSchemaConstraintsAsync(string db, string tableName, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# Constraints")); }

    public Task<Result<string>> GetTriggerDefinitionAsync(string db, string tableName, string triggerName, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# Trigger")); }

    public Task<Result<string>> GetObjectReferencesAsync(string db, string objectName, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# Refs")); }

    public Task<Result<string>> GetRoutineParametersAsync(string db, string routineName, CancellationToken ct = default)
    { LastDatabase = db; return Task.FromResult(Result<string>.Success("# Params")); }
}

internal sealed class FakeQueryExecutionService(
    bool fail = false, bool wasAnonymized = false, bool withSearchableTokens = false,
    long cpuTimeMs = 0, long logicalReads = 0, bool validateTarget = false,
    int? truncatedAt = null, string anonymizationMode = "ScramblePattern") : IQueryExecutionService
{
    private static readonly string[] AnonymizedColumnsSample = new[] { "FirstName", "Email" };
    private static readonly string[] SearchableTokenColumnsSample = new[] { "Email" };

    public bool ExecuteCalled { get; private set; }
    public int? LastRowLimit { get; private set; }

    public Task<Result<QueryExecutionResult>> ExecuteQueryAsync(string db, string query, int? requestedRowLimit, CancellationToken ct = default)
        => ExecuteQueryAsync(db, query, requestedRowLimit, parameters: null, ct);

    public Task<Result<QueryExecutionResult>> ExecuteQueryAsync(string db, string query, int? requestedRowLimit, object? parameters, CancellationToken ct = default)
    {
        ExecuteCalled = true;
        LastRowLimit = requestedRowLimit;

        if (validateTarget)
        {
            var parsed = DatabaseTargetParser.Parse(db);
            if (parsed.IsFailure)
            {
                return Task.FromResult<Result<QueryExecutionResult>>(parsed.Error);
            }
        }

        if (fail)
        {
            return Task.FromResult<Result<QueryExecutionResult>>(SqlToAiError.SafetyCheckFailed(db));
        }

        var result = wasAnonymized
            ? new QueryExecutionResult("{\"Col\":1}", true, AnonymizedColumnsSample, anonymizationMode, CpuTimeMs: cpuTimeMs, LogicalReads: logicalReads)
            {
                SearchableTokenColumns = withSearchableTokens ? SearchableTokenColumnsSample : Array.Empty<string>()
            }
            : new QueryExecutionResult("{\"Col\":1}", false, Array.Empty<string>(), anonymizationMode, CpuTimeMs: cpuTimeMs, LogicalReads: logicalReads)
            {
                Truncated = truncatedAt.HasValue,
                RowLimit = truncatedAt ?? 0
            };

        return Task.FromResult(Result<QueryExecutionResult>.Success(result));
    }
}

internal sealed class FakeQueryValidationService : IQueryValidationService
{
    public bool ValidateCalled { get; private set; }

    public Task<Result<string>> ValidateQueryAsync(string db, string query, CancellationToken ct = default)
        => ValidateQueryAsync(db, query, parameters: null, ct);

    public Task<Result<string>> ValidateQueryAsync(string db, string query, object? parameters, CancellationToken ct = default)
    {
        ValidateCalled = true;
        return Task.FromResult(Result<string>.Success("Query syntax is valid."));
    }
}

internal sealed class FakeQueryComparisonService : IQueryComparisonService
{
    public Task<Result<QueryComparisonResult>> CompareQueriesAsync(DatabaseTargetContext target, QueryComparisonArgs args, CancellationToken cancellationToken = default)
        => CompareQueriesAsync(args with { DatabaseName = target.QualifiedName }, cancellationToken);

    public bool CompareCalled { get; private set; }

    public QueryComparisonResult? Response { get; init; }

    public Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        string databaseName, string queryA, string queryB, CancellationToken cancellationToken = default)
        => CompareQueriesAsync(new QueryComparisonArgs(databaseName, queryA, queryB), cancellationToken);

    public Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        QueryComparisonArgs args, CancellationToken cancellationToken = default)
    {
        CompareCalled = true;
        var res = Response ?? new QueryComparisonResult(true, true, true, 10, 10, Array.Empty<string>(), [], []);
        return Task.FromResult(Result<QueryComparisonResult>.Success(res));
    }
}

internal sealed class FakePerformanceMeasurementService : IPerformanceMeasurementService
{
    public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(DatabaseTargetContext target, QueryPerformanceArgs args, CancellationToken cancellationToken = default)
        => MeasurePerformanceAsync(args with { DatabaseName = target.QualifiedName }, cancellationToken);

    public bool MeasureCalled { get; private set; }

    public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        string databaseName, string query, CancellationToken cancellationToken = default)
        => MeasurePerformanceAsync(new QueryPerformanceArgs(databaseName, query), cancellationToken);

    public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        QueryPerformanceArgs args, CancellationToken cancellationToken = default)
    {
        MeasureCalled = true;
        var res = new PerformanceMeasurementResult(
            args.DatabaseName, 1, 1, new PerformanceMetrics(10, 15, 100, 0, 0), Array.Empty<PerformancePlanWarning>(), true, null);
        return Task.FromResult(Result<PerformanceMeasurementResult>.Success(res));
    }
}

internal sealed class FakeOptimizationBenchmarkService : IOptimizationBenchmarkService
{
    public bool BenchmarkCalled { get; private set; }

    public QueryComparisonResult? Comparison { get; init; }

    public Task<Result<OptimizationBenchmarkResult>> BenchmarkOptimizationAsync(
        string databaseName, string queryA, string queryB, CancellationToken cancellationToken = default)
        => BenchmarkOptimizationAsync(new QueryBenchmarkArgs(databaseName, queryA, queryB), cancellationToken);

    public Task<Result<OptimizationBenchmarkResult>> BenchmarkOptimizationAsync(
        QueryBenchmarkArgs args, CancellationToken cancellationToken = default)
    {
        BenchmarkCalled = true;
        var comp = Comparison ?? new QueryComparisonResult(true, true, true, 10, 10, Array.Empty<string>(), [], []);
        var perf = new PerformanceMeasurementResult(args.DatabaseName, 1, 1, new PerformanceMetrics(10, 15, 100, 0, 0), Array.Empty<PerformancePlanWarning>(), true, null);
        var deltas = new BenchmarkMetricsDelta(new MetricDelta(10, 5, -5, -50.0), new MetricDelta(15, 10, -5, -33.3), new MetricDelta(100, 50, -50, -50.0), new MetricDelta(0, 0, 0, 0.0));
        var res = new OptimizationBenchmarkResult(args.DatabaseName, BenchmarkVerdict.Recommended, "Summary", comp, perf, perf, deltas);
        return Task.FromResult(Result<OptimizationBenchmarkResult>.Success(res));
    }
}

internal sealed class FakeIndexSuggestionService : IIndexSuggestionService
{
    public bool SuggestCalled { get; private set; }
    public IndexSuggestionArgs? LastArgs { get; private set; }

    public Task<Result<string>> SuggestIndexesAsync(
        string databaseName,
        string? tableName = null,
        double? minScore = null,
        int? top = null,
        CancellationToken cancellationToken = default)
        => SuggestIndexesAsync(new IndexSuggestionArgs(databaseName, tableName, minScore, top ?? 10), cancellationToken);

    public Task<Result<string>> SuggestIndexesAsync(
        IndexSuggestionArgs args,
        CancellationToken cancellationToken = default)
    {
        SuggestCalled = true;
        LastArgs = args;
        return Task.FromResult(Result<string>.Success("# Missing Index Recommendations"));
    }
}
