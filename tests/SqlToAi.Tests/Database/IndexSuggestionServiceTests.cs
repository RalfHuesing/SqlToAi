using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class IndexSuggestionServiceTests
{
    private static IndexSuggestionService BuildService(
        bool isAllowed = true,
        AccessLevel accessLevel = AccessLevel.ReadOnly,
        Exception? throwOnExecuteReader = null,
        IReadOnlyList<DmvRow>? rows = null)
    {
        var factory = new DmvMockConnectionFactory(rows ?? [], throwOnExecuteReader);
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        return new IndexSuggestionService(
            factory,
            new FakeAccessLevelProvider(isAllowed ? accessLevel : AccessLevel.None),
            Options.Create(options),
            NullLogger<IndexSuggestionService>.Instance);
    }

    private static IndexSuggestionService BuildService(DmvMockConnectionFactory factory)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        return new IndexSuggestionService(
            factory,
            new FakeAccessLevelProvider(AccessLevel.ReadOnly),
            Options.Create(options),
            NullLogger<IndexSuggestionService>.Instance);
    }

    [Fact]
    public async Task SuggestIndexesAsync_DatabaseNameEmpty_ReturnsInvalidParametersError()
    {
        var service = BuildService();
        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(""), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
    }

    [Fact]
    public async Task SuggestIndexesAsync_TopZero_ReturnsInvalidParametersError()
    {
        var service = BuildService();
        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs("DemoDB", Top: 0), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
    }

    [Fact]
    public async Task SuggestIndexesAsync_MinScoreNegative_ReturnsInvalidParametersError()
    {
        var service = BuildService();
        var result = await service.SuggestIndexesAsync(
            new IndexSuggestionArgs("DemoDB", MinScore: -1.0), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
    }

    [Fact]
    public async Task SuggestIndexesAsync_DatabaseNotInWhitelist_ReturnsSafetyCheckFailedError()
    {
        var service = BuildService(isAllowed: false);
        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
    }

    [Fact]
    public async Task SuggestIndexesAsync_DatabaseAccessLevelNone_ReturnsSafetyCheckFailedError()
    {
        var service = BuildService(accessLevel: AccessLevel.None);
        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
    }

    [Fact]
    public async Task SuggestIndexesAsync_QueryReturnsRows_RendersMarkdownWithScoreAndRestartHint()
    {
        var rows = new List<DmvRow>
        {
            new(
                Statement: "[dbo].[Orders]",
                IndexHandle: 1,
                UserSeeks: 45230,
                UserScans: 12,
                LastUserSeek: new DateTime(2026, 8, 3, 14, 32, 11),
                AvgTotalUserCost: 10.5,
                AvgUserImpact: 25.0,
                Columns:
                [
                    new DmvColumn(2, "EQUALITY"),
                    new DmvColumn(3, "EQUALITY"),
                    new DmvColumn(4, "INEQUALITY"),
                    new DmvColumn(5, "INCLUDE"),
                    new DmvColumn(6, "INCLUDE"),
                ]),
        };

        var service = BuildService(rows: rows);
        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        string md = result.Value;
        Assert.Contains($"# Missing Index Recommendations — {TestConstants.QualifiedDatabaseName}", md);
        Assert.Contains("since the last SQL Server restart", md);
        Assert.Contains("| Score |", md);
        Assert.Contains("| Table |", md);
        Assert.Contains("| Equality Columns |", md);
        Assert.Contains("| Inequality Columns |", md);
        Assert.Contains("| Include Columns |", md);
        Assert.Contains("| Seeks |", md);
        Assert.Contains("| Scans |", md);
        Assert.Contains("| Last Seek |", md);
        // Score = AvgTotalUserCost * AvgUserImpact * (UserSeeks + UserScans) = 10.5 * 25 * 45242
        Assert.Contains("11876025", md);
        Assert.Contains("[dbo].[Orders]", md);
        Assert.Contains("2, 3", md);
        Assert.Contains("4", md);
        Assert.Contains("5, 6", md);
        Assert.Contains("45230", md);
        Assert.Contains("12", md);
        Assert.Contains("2026-08-03", md);
    }

    [Fact]
    public async Task SuggestIndexesAsync_MultipleHandlesWithDifferentColumnCounts_AllColumnsPerHandlePreserved()
    {
        // Three handles with different column counts. Handle 2 has 5 columns — the
        // CTE-anchored query applies TOP at handle granularity, so all 5 column-IDs
        // of Handle 2 must survive end-to-end (the previous OFFSET/FETCH-on-joined
        // query would have truncated it mid-stream).
        var rows = new List<DmvRow>
        {
            new("[dbo].[Orders]", 1, 45230, 12, null, 10.5, 25.0, [new DmvColumn(2, "EQUALITY"), new DmvColumn(3, "EQUALITY")]),
            new("[dbo].[OrderItems]", 2, 30000, 5, null, 8.0, 30.0, [new DmvColumn(10, "EQUALITY"), new DmvColumn(11, "EQUALITY"), new DmvColumn(12, "INCLUDE"), new DmvColumn(13, "INCLUDE"), new DmvColumn(14, "INCLUDE")]),
            new("[dbo].[Customers]", 3, 20000, 0, null, 5.0, 20.0, [new DmvColumn(20, "EQUALITY"), new DmvColumn(21, "INEQUALITY"), new DmvColumn(22, "INCLUDE")]),
        };
        var service = BuildService(rows: rows);
        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName, Top: 10), TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        string md = result.Value;
        Assert.Contains("[dbo].[Orders]", md);
        Assert.Contains("[dbo].[OrderItems]", md);
        Assert.Contains("[dbo].[Customers]", md);
        Assert.Contains("2, 3", md);
        // Regression guard: all five columns of the second handle survive.
        Assert.Contains("10, 11", md);
        Assert.Contains("12, 13, 14", md);
        Assert.Contains("20", md);
        Assert.Contains("21", md);
        Assert.Contains("22", md);
        Assert.Contains("| Score |", md);
        Assert.Contains("| Table |", md);
        Assert.Contains("| Equality Columns |", md);
        Assert.Contains("| Inequality Columns |", md);
        Assert.Contains("| Include Columns |", md);
        Assert.Contains("| Seeks |", md);
        Assert.Contains("| Scans |", md);
        Assert.Contains("| Last Seek |", md);
        Assert.Contains("since the last SQL Server restart", md);
    }

    [Fact]
    public async Task SuggestIndexesAsync_TableNameFilter_PassedAsLikeParameter()
    {
        var factory = new DmvMockConnectionFactory([], throwOnExecuteReader: null);
        var service = BuildService(factory: factory);

        await service.SuggestIndexesAsync(
            new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName, TableName: "Orders"), TestContext.Current.CancellationToken);

        var paramsCmd = factory.LastReaderCommand;
        Assert.NotNull(paramsCmd);
        DbParameter? tableParam = null;
        foreach (DbParameter p in paramsCmd!.Parameters)
        {
            // The binder prefixes parameter names with '@'.
            string name = p.ParameterName.TrimStart('@');
            if (string.Equals(name, "TableName", StringComparison.OrdinalIgnoreCase))
            {
                tableParam = p;
                break;
            }
        }

        Assert.NotNull(tableParam);
        Assert.Equal("Orders", (string)tableParam!.Value!);
    }

    [Fact]
    public async Task SuggestIndexesAsync_TopFilter_PassedAsFetchNextParameter()
    {
        var factory = new DmvMockConnectionFactory([], throwOnExecuteReader: null);
        var service = BuildService(factory: factory);

        await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName, Top: 25), TestContext.Current.CancellationToken);

        var paramsCmd = factory.LastReaderCommand;
        Assert.NotNull(paramsCmd);
        DbParameter? topParam = null;
        foreach (DbParameter p in paramsCmd!.Parameters)
        {
            string name = p.ParameterName.TrimStart('@');
            if (string.Equals(name, "Top", StringComparison.OrdinalIgnoreCase))
            {
                topParam = p;
                break;
            }
        }

        Assert.NotNull(topParam);
        Assert.Equal(25, (int)topParam!.Value!);
    }

    [Fact]
    public async Task SuggestIndexesAsync_PermissionDeniedSqlException_ReturnsGracefulDegradationNote()
    {
        var sqlEx = SqlExceptionFactory.Create(number: 300, message: "The user does not have permission to perform this action. VIEW SERVER STATE permission is required.");
        var service = BuildService(throwOnExecuteReader: sqlEx);

        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        string md = result.Value;
        Assert.Contains($"# Missing Index Recommendations — {TestConstants.QualifiedDatabaseName}", md);
        Assert.Contains("since the last SQL Server restart", md);
        Assert.Contains("VIEW SERVER STATE", md);
    }

    [Fact]
    public async Task SuggestIndexesAsync_GenericSqlException_ReturnsQueryError()
    {
        var sqlEx = SqlExceptionFactory.Create(number: 102, message: "Incorrect syntax near 'SELECTX'.");
        var service = BuildService(throwOnExecuteReader: sqlEx);

        var result = await service.SuggestIndexesAsync(new IndexSuggestionArgs(TestConstants.QualifiedDatabaseName), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
    }

    [Fact]
    public void PerformanceMeasurementService_IsPermissionError_RefactoredToHelper_StillRecognizesShowplanError()
    {
        var byNumber = SqlExceptionFactory.Create(number: 262, message: "Some unrelated message");
        var byMessage = SqlExceptionFactory.Create(number: 9999, message: "VIEW permission denied to SHOWPLAN object");
        var unrelated = SqlExceptionFactory.Create(number: 102, message: "Incorrect syntax");

        Assert.True(PerformanceMeasurementService.IsPermissionError(byNumber, 262, "SHOWPLAN"));
        Assert.True(PerformanceMeasurementService.IsPermissionError(byMessage, 262, "SHOWPLAN"));
        Assert.False(PerformanceMeasurementService.IsPermissionError(unrelated, 262, "SHOWPLAN"));

        var vssByMessage = SqlExceptionFactory.Create(number: 5000, message: "Insufficient permission for VIEW SERVER STATE");
        Assert.True(PerformanceMeasurementService.IsPermissionError(vssByMessage, 300, "VIEW SERVER STATE"));
    }

    [Fact]
    public void SuggestIndexesArgs_DefaultsAreCorrect()
    {
        var args = new IndexSuggestionArgs("FooDb");

        Assert.Equal("FooDb", args.DatabaseName);
        Assert.Null(args.TableName);
        Assert.Null(args.MinScore);
        Assert.Equal(10, args.Top);
    }

    private sealed record DmvColumn(int ColumnId, string ColumnUsage);

    private sealed record DmvRow(
        string Statement,
        long IndexHandle,
        long UserSeeks,
        long UserScans,
        DateTime? LastUserSeek,
        double AvgTotalUserCost,
        double AvgUserImpact,
        IReadOnlyList<DmvColumn> Columns);

    private sealed class DmvMockConnectionFactory(
        IReadOnlyList<DmvRow> rows,
        Exception? throwOnExecuteReader) : IDatabaseConnectionFactory
    {
        public System.Data.Common.DbConnection CreateTargetConnection(SqlToAi.Domain.DatabaseTargetContext target, SqlToAi.Domain.AccessLevel level, bool pooling = true) => CreateConnection(target.DatabaseName);
        public SqlToAi.Domain.Result<System.Data.Common.DbConnection> CreateCatalogConnection(string? serverAlias, SqlToAi.Domain.AccessLevel level) => throw new NotSupportedException();

        public FakeDbConnection? LastConnection { get; private set; }

        public FakeDbCommand? LastReaderCommand { get; private set; }

        public DbConnection CreateConnection(string? databaseName)
        {
            var conn = new FakeDbConnection(
                c => new FakeDbCommand(
                    c,
                    new FakeDbCommandHandlers(
                        ExecuteReader: cmd => ExecuteReader(cmd, c))),
                new FakeDbConnectionOptions(
                    Database: TestConstants.DatabaseName,
                    DataSource: "mock",
                    ServerVersion: "16.0",
                    BeginTransaction: (connection, _) => new FakeDbTransaction(connection)));
            conn.LastCommand = null;
            LastConnection = conn;
            return conn;
        }

        public DbConnection CreateConnection() => CreateConnection(null);

        private FakeDbDataReader ExecuteReader(FakeDbCommand cmd, FakeDbConnection conn)
        {
            LastReaderCommand = cmd;
            if (throwOnExecuteReader != null)
            {
                throw throwOnExecuteReader;
            }

            string[] columns =
            [
                "Statement", "IndexHandle", "UserSeeks", "UserScans", "LastUserSeek",
                "AvgTotalUserCost", "AvgUserImpact", "ColumnId", "ColumnUsage",
            ];
            var raw = new List<object?[]>();
            foreach (var r in rows)
            {
                foreach (var c in r.Columns)
                {
                    raw.Add([r.Statement, r.IndexHandle, r.UserSeeks, r.UserScans, r.LastUserSeek,
                        r.AvgTotalUserCost, r.AvgUserImpact, c.ColumnId, c.ColumnUsage]);
                }
            }
            return new FakeDbDataReader(columns, raw);
        }
    }
}
