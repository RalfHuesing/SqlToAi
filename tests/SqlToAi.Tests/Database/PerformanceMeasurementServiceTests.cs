using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class PerformanceMeasurementServiceTests
{
    private static PerformanceMeasurementService BuildService(
        bool isAllowed = true,
        AccessLevel accessLevel = AccessLevel.ReadOnly,
        SqlToAiError? error = null, IDatabaseConnectionFactory? factory = null, int? commandTimeout = null)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        if (commandTimeout.HasValue) options.QueryExecution.CommandTimeoutSeconds = commandTimeout.Value;
        var dependencies = new QueryExecutionDependencies(
            factory ?? new ValidationMockConnectionFactory(),
            FakeQuerySafetyValidator.Create(isAllowed, accessLevel, error),
            Options.Create(options));

        return new PerformanceMeasurementService(
            dependencies,
            NullLogger<PerformanceMeasurementService>.Instance);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnlyAnonymized, false)]
    [InlineData(AccessLevel.ReadWriteAnonymized, false)]
    [InlineData(AccessLevel.ReadOnly, true)]
    public async Task MeasurePerformanceAsync_EchoesRawServerTextOnlyOnLevelsWithoutAnonymization(AccessLevel level, bool rawMessage)
    {
        const string serverText = "Conversion failed when converting the varchar value 'secret-value-xyz' to data type int.";
        var factory = new ValidationMockConnectionFactory(throwOnExecute: SqlExceptionFactory.Create(245, serverText));
        var service = BuildService(accessLevel: level, factory: factory);

        var result = await service.MeasurePerformanceAsync(
            new QueryPerformanceArgs(TestConstants.QualifiedDatabaseName, "SELECT 1", WarmupRuns: 0, ExecutionRuns: 1, IncludePlanAnalysis: false),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(rawMessage, result.Error.Message.Contains("secret-value-xyz", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndexAndImplicitConversion_ParsesWarningsCorrectly()
    {
        // Hand-rolled because ShowPlanTestHelper does not model RelOp, Warnings and PlanAffectingConvert.
        string sampleXml = """
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
          <BatchSequence>
            <Batch>
              <Statements>
                <StmtSimple>
                  <QueryPlan>
                    <MissingIndexes>
                      <MissingIndexGroup Impact="85.4">
                        <MissingIndex Table="[dbo].[Orders]" />
                      </MissingIndexGroup>
                    </MissingIndexes>
                    <RelOp LogicalOp="Table Scan">
                      <Warnings>
                        <PlanAffectingConvert Expression="CONVERT_IMPLICIT(int, OrderDate)" />
                      </Warnings>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements>
            </Batch>
          </BatchSequence>
        </ShowPlanXML>
        """;

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        Assert.Equal(3, warnings.Count);
        Assert.Contains(warnings, w => w.Type == "MissingIndex" && w.Impact > 80);
        Assert.Contains(warnings, w => w.Type == "ImplicitConversion");
        Assert.Contains(warnings, w => w.Type == "TableScan");
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_EqualityOnly_BuildsStatement()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 72.5,
            table: "[dbo].[Orders]",
            columns: [new ColumnSpec("CustomerId", "EQUALITY")]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("CREATE NONCLUSTERED INDEX", missing.MissingIndexStatement);
        Assert.Contains("IX_Orders_CustomerId", missing.MissingIndexStatement);
        Assert.Contains("ON [dbo].[Orders]", missing.MissingIndexStatement);
        Assert.Contains("(CustomerId)", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_EqualityPlusInequalityPlusInclude_BuildsFullStatement()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 85.7,
            table: "[dbo].[Orders]",
            columns:
            [
                new ColumnSpec("CustomerId", "EQUALITY"),
                new ColumnSpec("OrderDate", "INEQUALITY"),
                new ColumnSpec("Amount", "INCLUDE"),
                new ColumnSpec("Status", "INCLUDE"),
            ]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("CREATE NONCLUSTERED INDEX", missing.MissingIndexStatement);
        Assert.Contains("ON [dbo].[Orders]", missing.MissingIndexStatement);
        Assert.Contains("(CustomerId, OrderDate)", missing.MissingIndexStatement);
        Assert.Contains("INCLUDE (Amount, Status)", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_EqualityOnlyWithInclude_BuildsStatementWithInclude()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 60.0,
            table: "[dbo].[Orders]",
            columns:
            [
                new ColumnSpec("CustomerId", "EQUALITY"),
                new ColumnSpec("Amount", "INCLUDE"),
                new ColumnSpec("Status", "INCLUDE"),
            ]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("ON [dbo].[Orders] (CustomerId)", missing.MissingIndexStatement);
        Assert.Contains("INCLUDE (Amount, Status)", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_DescendingColumn_RendersDescSuffix()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 75.0,
            table: "[dbo].[Orders]",
            columns:
            [
                new ColumnSpec("CustomerId", "EQUALITY"),
                new ColumnSpec("OrderDate", "INEQUALITY", Descending: true),
                new ColumnSpec("Amount", "INCLUDE"),
            ]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("(CustomerId, OrderDate DESC)", missing.MissingIndexStatement);
        Assert.Contains("INCLUDE (Amount)", missing.MissingIndexStatement);
        Assert.DoesNotContain("CustomerId DESC", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_DescendingFalse_IsAscendingLikeBefore()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 60.0,
            table: "[dbo].[Orders]",
            columns:
            [
                new ColumnSpec("CustomerId", "EQUALITY", Descending: false),
                new ColumnSpec("Amount", "INCLUDE"),
            ]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("ON [dbo].[Orders] (CustomerId)", missing.MissingIndexStatement);
        Assert.DoesNotContain("CustomerId DESC", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_AllColumnsDescending_RendersAllDesc()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 80.0,
            table: "[dbo].[Orders]",
            columns:
            [
                new ColumnSpec("ColA", "EQUALITY", Descending: true),
                new ColumnSpec("ColB", "EQUALITY", Descending: true),
            ]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("(ColA DESC, ColB DESC)", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Fact]
    public void ParseExecutionPlanXml_MissingIndex_DescendingInInclude_IsIgnored()
    {
        string sampleXml = ShowPlanTestHelper.BuildShowPlanXml(
            impact: 55.0,
            table: "[dbo].[Orders]",
            columns:
            [
                new ColumnSpec("CustomerId", "EQUALITY"),
                new ColumnSpec("Amount", "INCLUDE", Descending: true),
            ]);

        var warnings = PerformanceMeasurementService.ParseExecutionPlanXml(sampleXml);

        var missing = Assert.Single(warnings, w => w.Type == "MissingIndex");
        Assert.NotNull(missing.MissingIndexStatement);
        Assert.Contains("INCLUDE (Amount)", missing.MissingIndexStatement);
        Assert.DoesNotContain("Amount DESC", missing.MissingIndexStatement);
        Assert.EndsWith(";", missing.MissingIndexStatement);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(0)]
    public async Task MeasurePerformanceAsync_AppliesTimeoutToWarmupMeasuredAndSetCommands(int commandTimeout)
    {
        var factory = new MockQueryConnectionFactory();
        var result = await BuildService(factory: factory, commandTimeout: commandTimeout).MeasurePerformanceAsync(
            new QueryPerformanceArgs(TestConstants.QualifiedDatabaseName, "SELECT 1", WarmupRuns: 1, ExecutionRuns: 2),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, factory.ExecutedReaderCommands.Count);
        Assert.Equal(3, factory.ExecutedNonQueryCommands.Count);
        Assert.Contains("SET STATISTICS XML ON", factory.ExecutedNonQueryCommands);
        Assert.Contains("SET STATISTICS IO ON", factory.ExecutedNonQueryCommands);
        Assert.Contains("SET STATISTICS TIME ON", factory.ExecutedNonQueryCommands);
        Assert.All(factory.ExecutedCommands, command => Assert.Equal(commandTimeout, command.CommandTimeout));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task MeasurePerformanceAsync_ReportsClientElapsedTimeIndependentOfServerMessages(int executionRuns)
    {
        var result = await BuildService(factory: new MockQueryConnectionFactory()).MeasurePerformanceAsync(
            new QueryPerformanceArgs(TestConstants.QualifiedDatabaseName, "SELECT 1", WarmupRuns: 0, ExecutionRuns: executionRuns),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(0L, result.Value.Metrics.ElapsedTimeMs);
        Assert.NotNull(result.Value.Metrics.ClientElapsedMs);
        Assert.True(result.Value.Metrics.ClientElapsedMs >= 0);
    }

    [Theory]
    [InlineData(17, 0)]
    [InlineData(0, 0)]
    [InlineData(17, 1)]
    [InlineData(0, 1)]
    public async Task MeasurePerformanceAsync_ShowplanFallbackRetainsTimeout(int commandTimeout, int warmupRuns)
    {
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig(
            ThrowOnExecute: SqlExceptionFactory.Create(SqlServerErrorCode.ShowplanPermissionMissing, "SHOWPLAN permission missing.")));
        var result = await BuildService(factory: factory, commandTimeout: commandTimeout).MeasurePerformanceAsync(
            new QueryPerformanceArgs(TestConstants.QualifiedDatabaseName, "SELECT 1", WarmupRuns: warmupRuns),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
        Assert.Contains("SET STATISTICS XML OFF", factory.ExecutedNonQueryCommands);
        Assert.Equal(2, factory.ExecutedReaderCommands.Count);
        Assert.All(factory.ExecutedCommands, command => Assert.Equal(commandTimeout, command.CommandTimeout));
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
    }
}
