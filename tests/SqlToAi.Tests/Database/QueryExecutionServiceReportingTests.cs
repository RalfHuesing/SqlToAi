using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class QueryExecutionServiceReportingTests
{
    private static QueryExecutionService BuildService(
        MockQueryConnectionFactory factory,
        SqlToAiOptions options,
        AccessLevel level,
        bool withTokenResolver = false) =>
        new(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(level, level is AccessLevel.ReadWrite or AccessLevel.ReadWriteAnonymized)),
            AnonymizationTestHelper.Dependencies(Options.Create(options), withTokenResolver: withTokenResolver),
            Options.Create(options),
            NullLogger<QueryExecutionService>.Instance);

    private static SqlToAiOptions Limits(int defaultLimit, int maxLimit = 1000)
    {
        var options = new SqlToAiOptions { QueryExecution = new QueryExecutionOptions { DefaultRowLimit = defaultLimit, MaxRowLimit = maxLimit } }
            .WithNamedServers(TestTargets.ServerAlias);
        options.Anonymizer.Enabled = true;
        return options;
    }

    [Theory]
    [InlineData(3, 2, true, 2)]
    [InlineData(2, 2, false, 2)]
    [InlineData(1, 2, false, 1)]
    public async Task ExecuteQueryAsync_ReportsTruncation_OnlyWhenAnExtraRowExists(int available, int limit, bool truncated, int returned)
    {
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig("v", RowCount: available));
        var service = BuildService(factory, Limits(limit), AccessLevel.ReadOnly);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT Name FROM Customers", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(truncated, result.Value.Truncated);
        Assert.Equal(returned, result.Value.RowCount);
        Assert.Equal(limit, result.Value.RowLimit);
        Assert.Equal(returned, result.Value.Data.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains($"SET ROWCOUNT {limit + 1}", factory.ExecutedNonQueryCommands);
    }

    [Fact]
    public async Task ExecuteQueryAsync_UsesRequestedRowLimitCappedByMaximum_ForTruncationProbe()
    {
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig("v", RowCount: 50));
        var service = BuildService(factory, Limits(defaultLimit: 5, maxLimit: 10), AccessLevel.ReadOnlyAnonymized);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT Name FROM Customers", 500, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.Truncated);
        Assert.Equal(10, result.Value.RowCount);
        Assert.Equal(10, result.Value.RowLimit);
    }

    [Fact]
    public async Task ExecuteQueryAsync_KeepsExactLimitAndReportsNoTruncation_ForStatementsThatMayModifyData()
    {
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig("v", RowCount: 5));
        var service = BuildService(factory, Limits(2), AccessLevel.ReadWrite);

        var result = await service.ExecuteQueryAsync(
            TestConstants.QualifiedDatabaseName, "UPDATE dbo.Customers SET Name = 'x' OUTPUT inserted.Name", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Contains("SET ROWCOUNT 2", factory.ExecutedNonQueryCommands);
        Assert.DoesNotContain("SET ROWCOUNT 3", factory.ExecutedNonQueryCommands);
        Assert.Equal(2, result.Value.RowCount);
        Assert.False(result.Value.Truncated);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ReportsTokenizationAsEffectiveMode_WhenTokenizationReplacesMasking()
    {
        var options = AnonymizationTestHelper.BuildTokenizationOptions();
        var service = BuildService(
            new MockQueryConnectionFactory(new MockQueryRowConfig("Ralf Huesing")), options, AccessLevel.ReadOnlyAnonymized);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT Name FROM Customers", null, TestContext.Current.CancellationToken);

        Assert.True(result.Value.WasAnonymized);
        Assert.Equal("Tokenization", result.Value.AnonymizationMode);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ReportsConfiguredMaskingMode_WhenTokenizationIsDisabled()
    {
        var options = AnonymizationTestHelper.BuildTokenizationOptions(enabled: false);
        options.Anonymizer.DefaultMode = "Hash";
        var service = BuildService(
            new MockQueryConnectionFactory(new MockQueryRowConfig("Ralf Huesing")), options, AccessLevel.ReadOnlyAnonymized);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT Name FROM Customers", null, TestContext.Current.CancellationToken);

        Assert.True(result.Value.WasAnonymized);
        Assert.Equal("Hash", result.Value.AnonymizationMode);
    }

    [Theory]
    [InlineData("Customers", "Name", "Name", "Customers.Name")]
    [InlineData("Customers", "SSN", "Name", "Customers.SSN (as Name)")]
    [InlineData("Customers", null, "Name", "Name")]
    [InlineData(null, null, "Name", "Name")]
    public async Task ExecuteQueryAsync_NamesAnonymizedColumnsByOutputName_QualifiedOnlyWhenBaseColumnIsKnown(
        string? baseTable, string? baseColumn, string outputName, string expected)
    {
        var options = Limits(10);
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig(
            "Ralf Huesing", ColumnName: outputName, Origin: new MockSchemaOrigin(baseTable, baseColumn, BaseSchemaName: "dbo")));
        var service = BuildService(factory, options, AccessLevel.ReadOnlyAnonymized);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT SSN AS Name FROM Customers", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal([expected], result.Value.AnonymizedColumns);
    }
}
