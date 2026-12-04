using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Database;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(SqlServerCollectionFixture.Name)]
public sealed class DataExportServiceIntegrationTests(SqlServerFixture fx)
{
    private static CancellationToken TestCt => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public async Task ExportDataAsync_CapturesLogicalReadsFromStatisticsMessages(int? rowLimit)
    {
        using var temp = TestTempDirectory.Create();
        string outputPath = Path.Combine(temp.DirectoryPath, "reads.csv");
        var service = new DataExportService(
            fx.ConnectionFactory, fx.QuerySafetyValidator, fx.ReadOnlyGuard,
            new AnonymizationDependencies(fx.Anonymizer, fx.AnonymizationRuleProvider, fx.QueryTokenResolver),
            Options.Create(fx.Options), NullLogger<DataExportService>.Instance);

        var result = await service.ExportDataAsync(
            new DataExportRequest(TestConstants.QualifiedDatabaseName, "SELECT ProjectName FROM dbo.FakeProjects", outputPath, RequestedRowLimit: rowLimit), TestCt);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.True(result.Value.RowCount > 0);
        Assert.True(result.Value.LogicalReads > 0, $"logical_reads was {result.Value.LogicalReads}");
    }
}
