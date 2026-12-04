using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.Database;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(SqlServerCollectionFixture.Name)]
public sealed class QueryComparisonIntegrationTests
{
    private const string AlphaName = "Fictional Alpha Project";
    private readonly SqlServerFixture _fx;

    public QueryComparisonIntegrationTests(SqlServerFixture fx) => _fx = fx;

    private QueryComparisonService Build(AccessLevel level, IAnonymizationRuleProvider? rules = null)
    {
        var options = Options.Create(_fx.Options);
        var dependencies = new QueryExecutionDependencies(
            _fx.CreateFactoryWithLoginFor(level),
            new QuerySafetyValidator(new FakeAccessLevelProvider(level), _fx.ReadOnlyGuard),
            options);
        return new QueryComparisonService(
            dependencies,
            new AnonymizationDependencies(new Anonymizer(options, new TokenVault()), rules),
            NullLogger<QueryComparisonService>.Instance);
    }

    private static Task<Result<QueryComparisonResult>> CompareAsync(QueryComparisonService service, string column = "ProjectName") =>
        service.CompareQueriesAsync(
            new QueryComparisonArgs(
                TestConstants.QualifiedDatabaseName,
                $"SELECT ProjectName AS {column} FROM dbo.FakeProjects WHERE Mandant = 1",
                $"SELECT ProjectName AS {column} FROM dbo.FakeProjects WHERE Mandant = 2"),
            TestContext.Current.CancellationToken);

    private static string[] Names(string samples) =>
        samples.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => { using var document = JsonDocument.Parse(line); return document.RootElement.EnumerateObject().First().Value.GetString()!; })
            .ToArray();

    [Fact]
    public async Task CompareQueries_MasksSamplesAgainstARealServer_OnAnonymizedLevels()
    {
        var result = await CompareAsync(Build(AccessLevel.ReadOnlyAnonymized));

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.False(result.Value.IsEqual);
        Assert.DoesNotContain(AlphaName, result.Value.RowsInANotInB, StringComparison.Ordinal);
        Assert.DoesNotContain("Gamma", result.Value.RowsInBNotInA, StringComparison.Ordinal);
        Assert.True(result.Value.WasAnonymized);
        Assert.Contains("FakeProjects.ProjectName", result.Value.AnonymizedColumns);
    }

    [Fact]
    public async Task CompareQueries_ReturnsRawSamples_OnReadOnly()
    {
        var result = await CompareAsync(Build(AccessLevel.ReadOnly));

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Contains(AlphaName, Names(result.Value.RowsInANotInB));
        Assert.False(result.Value.WasAnonymized);
    }

    [Fact]
    public async Task CompareQueries_ResolvesTheSourceColumnThroughAnAlias_ForCentralExemptions()
    {
        var exempt = new ColumnNameRuleProvider("ProjectName");
        var result = await CompareAsync(Build(AccessLevel.ReadWriteAnonymized, exempt), column: "Title");

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Contains(AlphaName, Names(result.Value.RowsInANotInB));
        Assert.Empty(result.Value.AnonymizedColumns);
        Assert.Contains(("dbo", "FakeProjects", "ProjectName"), exempt.Lookups);

        var aliasOnly = new ColumnNameRuleProvider("Title");
        var masked = await CompareAsync(Build(AccessLevel.ReadWriteAnonymized, aliasOnly), column: "Title");

        Assert.DoesNotContain(AlphaName, masked.Value.RowsInANotInB, StringComparison.Ordinal);
        Assert.Contains("FakeProjects.ProjectName (as Title)", masked.Value.AnonymizedColumns);
    }
}
