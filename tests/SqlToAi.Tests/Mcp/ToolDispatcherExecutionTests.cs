using SqlToAi.Domain;
using SqlToAi.Mcp;
using static SqlToAi.Tests.Mcp.ToolDispatcherTestHelper;

namespace SqlToAi.Tests.Mcp;

public sealed class ToolDispatcherExecutionTests
{

    [Fact]
    public async Task ExecuteQuery_ShouldReturnExecutionInfoAndData_WhenNotAnonymized()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: false);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(2, result.Content.Count);
        Assert.Contains("Execution Info:", result.Content[0].Text);
        Assert.Equal("{\"Col\":1}", result.Content[1].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldReturnThreeContentBlocks_WhenAnonymized()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: true);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(3, result.Content.Count);
        Assert.Contains("anonymized (mode: ScramblePattern)", result.Content[0].Text);
        Assert.Contains("Anonymized columns: FirstName, Email.", result.Content[0].Text);
        Assert.Contains("Execution Info:", result.Content[1].Text);
        Assert.Equal("{\"Col\":1}", result.Content[2].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldSeparateNoteAndExecutionInfoWithNewlines_AndListColumnsOnce()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: true, withSearchableTokens: true);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        string note = result.Content[0].Text!;
        Assert.EndsWith("\n", note);
        Assert.EndsWith("\n", result.Content[1].Text!);
        Assert.Contains("Anonymized columns: FirstName, Email (searchable token).", note);
        Assert.Equal(1, note.Split("Email").Length - 1);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldReportTruncationInExecutionInfo()
    {
        var exec = new FakeQueryExecutionService(truncatedAt: 100);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.Contains("| truncated at 100 rows (row limit) |", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldNotMentionTruncation_WhenNotTruncated()
    {
        var dispatcher = BuildDispatcher(exec: new FakeQueryExecutionService());

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain("truncated", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldReportTokenizationMode_WhenResultCarriesIt()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: true, anonymizationMode: "Tokenization");
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.Contains("(mode: Tokenization)", result.Content[0].Text);
        Assert.DoesNotContain("ScramblePattern", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldExplainReusableTokens_WhenSearchableColumnsPresent()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: true, withSearchableTokens: true);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Contains("Email", result.Content[0].Text);
        Assert.Contains("(searchable token)", result.Content[0].Text);
        Assert.Contains("reuse a token verbatim", result.Content[0].Text);
        Assert.Contains("on the same target", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldIncludeCpuAndLogicalReads_InExecutionInfoText()
    {
        var exec = new FakeQueryExecutionService(cpuTimeMs: 12, logicalReads: 34);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Contains("cpu: 12 ms | logical reads: 34.", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldNotMentionTokens_WhenNoSearchableColumns()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: true, withSearchableTokens: false);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 1"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.DoesNotContain("searchable token", result.Content[0].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldAddSchemaHintForCatalogQuery_AndKeepResultData()
    {
        var exec = new FakeQueryExecutionService(wasAnonymized: true);
        var dispatcher = BuildDispatcher(exec: exec);

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT c.name FROM sys.columns AS c"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(4, result.Content.Count);
        Assert.Equal("{\"Col\":1}", result.Content[2].Text);
        Assert.Contains("Direct catalog results may be anonymized", result.Content[3].Text);
        Assert.Contains("sql_get_schema", result.Content[3].Text);
        Assert.Contains("sql_get_trigger_definition", result.Content[3].Text);
        Assert.Contains("sql_search_objects", result.Content[3].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldAddSchemaHintForUnmaskedCatalogQuery()
    {
        var dispatcher = BuildDispatcher(exec: new FakeQueryExecutionService(wasAnonymized: false));

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT c.name FROM sys.columns AS c"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(3, result.Content.Count);
        Assert.Equal("{\"Col\":1}", result.Content[1].Text);
        Assert.Contains("Direct catalog results may be anonymized", result.Content[2].Text);
    }

    [Fact]
    public async Task ExecuteQuery_ShouldNotAddSchemaHintForMetadataNamesInLiteral()
    {
        var dispatcher = BuildDispatcher();

        var result = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolExecuteQuery,
                (McpConstants.ArgQuery, "SELECT 'sys.columns' AS value"),
                (McpConstants.ArgDatabase, TestConstants.DatabaseName)),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(2, result.Content.Count);
        Assert.Equal("{\"Col\":1}", result.Content[1].Text);
    }
}
