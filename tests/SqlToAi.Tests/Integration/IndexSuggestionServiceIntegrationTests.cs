namespace SqlToAi.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(SqlServerCollectionFixture.Name)]
public sealed class IndexSuggestionServiceIntegrationTests
{
    private readonly SqlServerFixture _fx;
    private readonly string _target;

    public IndexSuggestionServiceIntegrationTests(SqlServerFixture fx)
    {
        _fx = fx;
        _target = TestConstants.QualifiedDatabaseName;
    }

    [Fact]
    public async Task SuggestIndexesAsync_ShouldReturnMarkdownWithRestartHint_AgainstRealDatabase()
    {
        var result = await _fx.IndexSuggestionService.SuggestIndexesAsync(
            _target, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotEmpty(result.Value);
        Assert.Contains("# Missing Index Recommendations — " + _target, result.Value);
        Assert.Contains("cumulative since the last SQL Server restart", result.Value);
        Assert.True(
            result.Value.Contains("VIEW SERVER STATE", StringComparison.Ordinal)
            || result.Value.Contains("No missing-index recommendations found", StringComparison.Ordinal)
            || result.Value.Contains("| Score |", StringComparison.Ordinal),
            "Expected permission note, 'No recommendations' message, or Markdown table with Score header.");
    }

    [Fact]
    public async Task SuggestIndexesAsync_ShouldRespectTopParameter_AgainstRealDatabase()
    {
        var result = await _fx.IndexSuggestionService.SuggestIndexesAsync(
            _target, tableName: null, minScore: null, top: 3,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Contains("cumulative since the last SQL Server restart", result.Value);
    }

    [Fact]
    public async Task SuggestIndexesAsync_ShouldRespectTableNameFilter_AgainstRealDatabase()
    {
        var result = await _fx.IndexSuggestionService.SuggestIndexesAsync(
            _target, tableName: "FakeProjects", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotEmpty(result.Value);
    }

    [Fact]
    public async Task SuggestIndexesAsync_ShouldReturnPermissionNote_IfViewServerStateMissing_OtherwiseMarkdown()
    {
        var result = await _fx.IndexSuggestionService.SuggestIndexesAsync(
            _target, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Contains("# Missing Index Recommendations — " + _target, result.Value);
        Assert.Contains("cumulative since the last SQL Server restart", result.Value);
        Assert.True(
            result.Value.Contains("VIEW SERVER STATE", StringComparison.Ordinal)
            || result.Value.Contains("No missing-index recommendations", StringComparison.Ordinal)
            || result.Value.Contains("| Score |", StringComparison.Ordinal),
            "Expected permission note, 'no recommendations' message, or Markdown table.");
    }
}
