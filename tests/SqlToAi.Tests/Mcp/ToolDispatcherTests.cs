using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Mcp;

using static SqlToAi.Tests.Mcp.ToolDispatcherTestHelper;

namespace SqlToAi.Tests.Mcp;

/// <summary>
/// Unit tests for <see cref="ToolDispatcher"/> — verifies routing, argument extraction,
/// and error translation without hitting a real database.
/// </summary>
public sealed class ToolDispatcherTests : IDisposable
{
    private readonly string _tempDirectory;

    public ToolDispatcherTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "SqlToAiDispatcherTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Routing: each tool name dispatches to the correct service
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ListServers_ShouldRouteToSchemaService()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(Call(McpConstants.ToolListServers), TestContext.Current.CancellationToken);

        Assert.True(schema.ListServersCalled);
        Assert.False(result.IsError);
        Assert.Contains(TestTargets.ServerAlias, result.Content[0].Text);
    }

    [Fact]
    public async Task ListDatabases_ShouldRouteToSchemaService()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolListDatabases, (McpConstants.ArgServer, TestTargets.ServerAlias)),
            TestContext.Current.CancellationToken);

        Assert.True(schema.ListDatabasesCalled);
        Assert.False(result.IsError);
        // Without a note the result keeps its plain shape: exactly the JSON list.
        Assert.Single(result.Content);
        Assert.Contains(TestConstants.DatabaseName, result.Content[0].Text);
    }

    [Theory]
    [InlineData(McpConstants.ToolListDatabases)]
    [InlineData(McpConstants.ToolSearchDatabases)]
    public async Task ListingTools_AddTheNoteAsASeparateTextBlock_AndKeepTheJsonListIntact(string tool)
    {
        const string note = "Note: The list may be incomplete.";
        var schema = new FakeSchemaService { ListingNote = note };
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(
            Call(tool, (McpConstants.ArgServer, TestTargets.ServerAlias), (McpConstants.ArgSearchTerm, "Demo")),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(2, result.Content.Count);
        var names = System.Text.Json.JsonSerializer.Deserialize<string[]>(result.Content[0].Text!);
        Assert.Equal([TestConstants.DatabaseName], Assert.IsType<string[]>(names));
        Assert.Equal(note, result.Content[1].Text);
    }

    [Fact]
    public async Task Refresh_WithoutServer_ClearsAllServers()
    {
        var refresh = new FakeCacheRefreshService { NextResult = new CacheRefreshResult(null, 3) };
        var dispatcher = BuildDispatcher(cacheRefresh: refresh);

        var result = await dispatcher.DispatchAsync(Call(McpConstants.ToolRefresh), TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(1, refresh.RefreshCalls);
        Assert.Null(refresh.LastServer);
        Assert.Equal("{\"server\":null,\"cleared_entries\":3}", Assert.Single(result.Content).Text);
    }

    [Fact]
    public async Task Refresh_WithServer_PassesAliasToService()
    {
        var refresh = new FakeCacheRefreshService { NextResult = new CacheRefreshResult(TestTargets.ServerAlias, 1) };
        var dispatcher = BuildDispatcher(cacheRefresh: refresh);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolRefresh, (McpConstants.ArgServer, TestTargets.ServerAlias)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(TestTargets.ServerAlias, refresh.LastServer);
        Assert.Equal($"{{\"server\":\"{TestTargets.ServerAlias}\",\"cleared_entries\":1}}", Assert.Single(result.Content).Text);
    }

    [Fact]
    public async Task Refresh_NullServerJsonValue_ClearsAllServers()
    {
        var refresh = new FakeCacheRefreshService();
        var dispatcher = BuildDispatcher(cacheRefresh: refresh);
        using var json = System.Text.Json.JsonDocument.Parse("null");

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolRefresh, (McpConstants.ArgServer, json.RootElement.Clone())),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Null(refresh.LastServer);
    }

    [Fact]
    public async Task Refresh_UnknownAlias_ReturnsCatalogErrorAndClearsNothing()
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var caches = new CountingCache();
        var dispatcher = BuildDispatcher(cacheRefresh: new CacheRefreshService([caches], Options.Create(options)));

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolRefresh, (McpConstants.ArgServer, "nope")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
        Assert.Contains("nope", result.Content[0].Text);
        Assert.Equal(0, caches.InvalidateCalls);
    }

    [Fact]
    public async Task Refresh_NonStringServer_ReturnsInvalidParametersWithoutRefreshing()
    {
        var refresh = new FakeCacheRefreshService();
        var dispatcher = BuildDispatcher(cacheRefresh: refresh);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolRefresh, (McpConstants.ArgServer, 42)),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
        Assert.Equal(0, refresh.RefreshCalls);
    }

    [Fact]
    public async Task ListDatabases_MissingServer_ReturnsInvalidParameters()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(Call(McpConstants.ToolListDatabases), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
    }


    [Fact]
    public async Task ExplainQuery_ShouldRouteToExplainQueryService()
    {
        var explain = new FakeExplainQueryService();
        var dispatcher = BuildDispatcher(explainQuery: explain);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExplainQuery,
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgQuery, "SELECT 1")),
            TestContext.Current.CancellationToken);

        Assert.True(explain.ExplainQueryCalled);
        Assert.Equal(TestConstants.DatabaseName, explain.LastDatabase);
        Assert.Equal("SELECT 1", explain.LastQuery);
        Assert.False(result.IsError);
        Assert.Single(result.Content);
        Assert.Contains("estimated", result.Content[0].Text);
    }

    [Fact]
    public async Task ExplainQuery_MissingDatabase_ReturnsInvalidParameters()
    {
        var explain = new FakeExplainQueryService();
        var dispatcher = BuildDispatcher(explainQuery: explain);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExplainQuery, (McpConstants.ArgQuery, "SELECT 1")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
        Assert.False(explain.ExplainQueryCalled);
    }

    [Fact]
    public async Task ExplainQuery_MissingQuery_ReturnsInvalidParameters()
    {
        var explain = new FakeExplainQueryService();
        var dispatcher = BuildDispatcher(explainQuery: explain);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExplainQuery, (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
        Assert.False(explain.ExplainQueryCalled);
    }

    [Fact]
    public async Task ExplainQuery_PassesParametersToService()
    {
        var explain = new FakeExplainQueryService();
        var dispatcher = BuildDispatcher(explainQuery: explain);
        var parameters = new Dictionary<string, object?> { ["id"] = 42 };

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExplainQuery,
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgParameters, parameters)),
            TestContext.Current.CancellationToken);

        Assert.True(explain.ExplainQueryCalled);
        Assert.Equal(parameters, explain.LastParameters);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task ExplainQuery_PropagatesServiceError()
    {
        var explain = new FakeExplainQueryService
        {
            NextResult = SqlToAiError.WriteOperationBlocked("Mutating statement rejected.")
        };
        var dispatcher = BuildDispatcher(explainQuery: explain);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExplainQuery,
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgQuery, "INSERT INTO T VALUES (1)")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.WriteOperationBlockedCode, result.Content[0].Text);
    }
    [Fact]
    public async Task SearchDatabases_ShouldRouteToSchemaService()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolSearchDatabases, (McpConstants.ArgServer, TestTargets.ServerAlias), (McpConstants.ArgSearchTerm, "Demo")),
            TestContext.Current.CancellationToken);

        Assert.True(schema.SearchDatabasesCalled);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task SearchDatabases_MissingServer_ReturnsInvalidParameters()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolSearchDatabases, (McpConstants.ArgSearchTerm, "Demo")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
    }

    [Fact]
    public async Task GetEnvironment_ShouldRouteToEnvironmentService()
    {
        var environment = new FakeEnvironmentService();
        var dispatcher = BuildDispatcher(environment: environment);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolGetEnvironment, (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(environment.GetEnvironmentCalled);
        Assert.Equal(TestConstants.DatabaseName, environment.LastDatabase);
        Assert.False(result.IsError);
        Assert.Single(result.Content);
        Assert.Contains("product_version", result.Content[0].Text);
    }

    [Fact]
    public async Task GetEnvironment_MissingDatabase_ReturnsInvalidParameters()
    {
        var environment = new FakeEnvironmentService();
        var dispatcher = BuildDispatcher(environment: environment);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolGetEnvironment),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
    }

    [Fact]
    public async Task ValidateQuery_ShouldRouteToValidationService()
    {
        var validation = new FakeQueryValidationService();
        var dispatcher = BuildDispatcher(validation: validation);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolValidateQuery, (McpConstants.ArgQuery, "SELECT 1"), (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(validation.ValidateCalled);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldRouteToExecutionService()
    {
        var exec = new FakeQueryExecutionService();
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery, (McpConstants.ArgQuery, "SELECT 1"), (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(exec.ExecuteCalled);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task GetSchema_ShouldRouteToSchemaService()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolGetSchema, (McpConstants.ArgObjectName, "Customers"), (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(schema.GetSchemaCalled);
        Assert.False(result.IsError);
    }

    // -------------------------------------------------------------------------
    // Database check
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WhenDatabaseArgMissing_ShouldReturnError()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolGetSchema, (McpConstants.ArgObjectName, "Orders")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("Database name must be explicitly specified", result.Content[0].Text);
    }

    [Fact]
    public async Task WhenDatabaseArgProvided_ShouldUseIt()
    {
        var schema = new FakeSchemaService();
        var dispatcher = BuildDispatcher(schema);

        await dispatcher.DispatchAsync(
            Call(McpConstants.ToolGetSchema,
                (McpConstants.ArgObjectName, "Orders"),
                (McpConstants.ArgDatabase, "ExplicitDb")),
            TestContext.Current.CancellationToken);

        Assert.Equal("ExplicitDb", schema.LastDatabase);
    }

    // -------------------------------------------------------------------------
    // Error handling
    // -------------------------------------------------------------------------

    [Fact]
    public async Task UnknownTool_ShouldReturnError()
    {
        var dispatcher = BuildDispatcher();
        var result = await dispatcher.DispatchAsync(
            Call("sql_nonexistent_tool"),
            TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains("Unknown tool", result.Content[0].Text);
    }

    [Fact]
    public async Task MissingRequiredArg_ShouldReturnInvalidParametersError()
    {
        var dispatcher = BuildDispatcher();
        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolGetSchema),
            TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
    }

    [Fact]
    public async Task ServiceReturnsFailure_ShouldPropagateErrorCode()
    {
        var exec = new FakeQueryExecutionService(fail: true);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery, (McpConstants.ArgQuery, "SELECT 1"), (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.SafetyCheckFailedCode, result.Content[0].Text);
    }

    // -------------------------------------------------------------------------
    // Argument extraction: integer
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ExecuteQuery_ShouldForwardRowLimit()
    {
        var exec = new FakeQueryExecutionService();
        var dispatcher = BuildDispatcher(exec: exec);

        await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgRequestedRowLimit, (object)50)),
            TestContext.Current.CancellationToken);

        Assert.Equal(50, exec.LastRowLimit);
    }

    [Fact]
    public async Task ExecuteFile_ShouldForwardFileRequestAndRenderReport()
    {
        string filePath = WriteScript("SELECT @CustomerId;");
        var parameters = new Dictionary<string, object?> { ["CustomerId"] = 42 };
        var report = CreateReport(ScriptExecutionStatus.Success, ScriptTransactionMode.ReadWriteProviderAutocommit);
        var script = new FakeScriptExecutionService(report);
        var dispatcher = BuildDispatcher(script: script);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteFile,
                (McpConstants.ArgFilePath, filePath),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgUseTransaction, false),
                (McpConstants.ArgRequestedRowLimit, (object)25),
                (McpConstants.ArgParameters, parameters)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Single(result.Content);
        Assert.Contains("# SQL Script Execution Report", result.Content[0].Text);
        Assert.True(script.ExecuteCalled);
        Assert.Equal(Path.GetFullPath(filePath), script.LastRequest?.ScriptFile.ResolvedPath);
        Assert.Equal("SELECT @CustomerId;", script.LastRequest?.ScriptFile.Text);
        Assert.Equal(TestConstants.DatabaseName, script.LastRequest?.DatabaseName);
        Assert.Equal(25, script.LastRequest?.RequestedRowLimit);
        Assert.Same(parameters, script.LastRequest?.Parameters);
        Assert.False(script.LastRequest?.UseTransaction ?? true);
    }

    [Fact]
    public async Task ExecuteFile_ShouldDefaultToTransaction()
    {
        string filePath = WriteScript("SELECT 1;");
        var script = new FakeScriptExecutionService();
        var dispatcher = BuildDispatcher(script: script);

        await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteFile,
                (McpConstants.ArgFilePath, filePath),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(script.LastRequest?.UseTransaction ?? false);
    }

    [Fact]
    public async Task ExecuteFile_ShouldReturnRenderedFailureReport()
    {
        string filePath = WriteScript("SELECT 1;");
        var error = SqlToAiError.QueryError("syntax failure");
        var batch = new SqlBatch("SELECT BAD", 3, 3);
        var failedBatch = ScriptExecutionReportFactory.BuildFailedBatch(2, batch, [], error);
        var report = ScriptExecutionReportFactory.BuildReport(new ScriptExecutionReportInput(
            new SqlScriptFile(filePath, "SELECT 1;", "UTF-8"),
            TestConstants.DatabaseName,
            ScriptTransactionMode.ReadWriteAtomic,
            [failedBatch],
            error));
        var dispatcher = BuildDispatcher(script: new FakeScriptExecutionService(report));

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteFile,
                (McpConstants.ArgFilePath, filePath),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("# SQL Script Execution Report", result.Content[0].Text);
        Assert.Contains("failed_batch: 2", result.Content[0].Text);
        Assert.Contains("failed_source_lines: 3-3", result.Content[0].Text);
        Assert.Contains(SqlToAiError.QueryErrorCode, result.Content[0].Text);
        Assert.Contains("syntax failure", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteFile_ShouldReturnFileErrorWithoutExecuting()
    {
        string filePath = Path.Combine(_tempDirectory, "missing.sql");
        var script = new FakeScriptExecutionService();
        var dispatcher = BuildDispatcher(script: script);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteFile,
                (McpConstants.ArgFilePath, filePath),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.FileNotFoundCode, result.Content[0].Text);
        Assert.False(script.ExecuteCalled);
    }

    [Fact]
    public async Task ExportData_ShouldRouteToDataExportService()
    {
        var dataExport = new FakeDataExportService();
        var dispatcher = BuildDispatcher(dataExport: dataExport);
        var parameters = new Dictionary<string, object?> { ["id"] = 42 };

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExportData,
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgOutputPath, @"C:\data\export.csv"),
                (McpConstants.ArgFormat, "csv"),
                (McpConstants.ArgOverwrite, true),
                (McpConstants.ArgRequestedRowLimit, (object)500),
                (McpConstants.ArgParameters, parameters)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Single(result.Content);
        Assert.True(dataExport.ExportCalled);
        Assert.Equal(TestConstants.DatabaseName, dataExport.LastRequest?.Database);
        Assert.Equal("SELECT 1", dataExport.LastRequest?.Query);
        Assert.Equal(@"C:\data\export.csv", dataExport.LastRequest?.OutputPath);
        Assert.Equal("csv", dataExport.LastRequest?.Format);
        Assert.True(dataExport.LastRequest?.Overwrite);
        Assert.Equal(500, dataExport.LastRequest?.RequestedRowLimit);
        Assert.Same(parameters, dataExport.LastRequest?.Parameters);

        using var doc = System.Text.Json.JsonDocument.Parse(result.Content[0].Text!);
        Assert.Equal("completed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(@"C:\data\export.csv", doc.RootElement.GetProperty("file_path").GetString());
        Assert.Equal("csv", doc.RootElement.GetProperty("format").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("row_count").GetInt32());
    }

    [Theory]
    [InlineData(McpConstants.ArgQuery)]
    [InlineData(McpConstants.ArgOutputPath)]
    public async Task ExportData_MissingRequiredArguments_ReturnsInvalidParameters(string missingArg)
    {
        var dataExport = new FakeDataExportService();
        var dispatcher = BuildDispatcher(dataExport: dataExport);

        var args = new Dictionary<string, object>
        {
            [McpConstants.ArgDatabase] = TestConstants.DatabaseName,
            [McpConstants.ArgQuery] = "SELECT 1",
            [McpConstants.ArgOutputPath] = @"C:\data\export.csv"
        };
        args.Remove(missingArg);

        var callParams = new ToolCallParams
        {
            Name = McpConstants.ToolExportData,
            Arguments = args.ToDictionary(a => a.Key, a => (object?)a.Value)
        };

        var result = await dispatcher.DispatchAsync(callParams, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
        Assert.False(dataExport.ExportCalled);
    }

    [Fact]
    public async Task ExportData_MissingDatabase_ReturnsInvalidParameters()
    {
        var dataExport = new FakeDataExportService();
        var dispatcher = BuildDispatcher(dataExport: dataExport);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExportData,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgOutputPath, @"C:\data\export.csv")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.InvalidParametersCode, result.Content[0].Text);
        Assert.False(dataExport.ExportCalled);
    }

    [Fact]
    public async Task ExportData_PropagatesServiceError()
    {
        var dataExport = new FakeDataExportService
        {
            NextResult = SqlToAiError.FileAlreadyExists(@"C:\data\export.csv")
        };
        var dispatcher = BuildDispatcher(dataExport: dataExport);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExportData,
                (McpConstants.ArgDatabase, TestConstants.DatabaseName),
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgOutputPath, @"C:\data\export.csv")),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(SqlToAiError.FileAlreadyExistsCode, result.Content[0].Text);
    }

    private string WriteScript(string content)
    {
        string filePath = Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".sql");
        File.WriteAllText(filePath, content);
        return filePath;
    }

    private static ScriptExecutionReport CreateReport(
        ScriptExecutionStatus status,
        ScriptTransactionMode mode) =>
        new("script.sql", "UTF-8", TestConstants.DatabaseName, status, mode, 0, 0, 0, []);
}
