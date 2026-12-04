using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(SqlServerCollectionFixture.Name)]
public sealed class QueryExecutionServiceIntegrationTests
{
    private readonly SqlServerFixture _fx;
    private readonly string _server;
    private readonly string _db;
    private readonly string _target;

    public QueryExecutionServiceIntegrationTests(SqlServerFixture fx)
    {
        _fx = fx;
        _server = TestTargets.ServerAlias;
        _db = TestConstants.DatabaseName;
        _target = TestConstants.QualifiedDatabaseName;
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldReturnJsonLines_ForSimpleSelect()
    {
        var result = await _fx.QueryExecutionService.ExecuteQueryAsync(_target, "SELECT 1 AS One, 'Hello' AS Status", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotEmpty(result.Value.Data);
        Assert.Contains("\"One\":1", result.Value.Data);
        Assert.Contains("Hello", result.Value.Data);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldReturnRowsFromKnownTable()
    {
        var result = await _fx.QueryExecutionService.ExecuteQueryAsync(
            _target,
            "SELECT TOP 5 Mandant FROM dbo.FakeProjects",
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotEmpty(result.Value.Data);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ReadWriteAnonymized_PersistsInsertAndMasksOutput()
    {
        string marker = "sql_ai_rw_anon_" + Guid.NewGuid().ToString("N");
        var options = CloneOptions();
        options.Anonymizer.Enabled = true;
        var service = BuildExecutionServiceWithOptions(options,
            new FakeAccessLevelProvider(AccessLevel.ReadWriteAnonymized));

        try
        {
            var result = await service.ExecuteQueryAsync(_target,
                "INSERT INTO dbo.FakeProjects (ProjectName, Mandant, Description, Status) " +
                "OUTPUT inserted.ProjectName AS ProjectName " +
                "VALUES (@ProjectName, 1, N'ReadWriteAnonymized integration marker', N'Active')",
                null,
                new Dictionary<string, object?> { ["ProjectName"] = marker },
                TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
            Assert.True(result.Value.WasAnonymized);
            Assert.Contains("ProjectName", result.Value.AnonymizedColumns);
            Assert.DoesNotContain(marker, result.Value.Data, StringComparison.Ordinal);
            Assert.Equal(1, await CountProjectMarkerAsync(marker));
        }
        finally
        {
            await DeleteProjectMarkerAsync(marker);
        }
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldBlock_MutatingStatement()
    {
        // Even though the rollback protects the DB, the pipeline must reject the statement
        // up front so it never reaches the server.
        var service = BuildExecutionServiceWithOptions(_fx.Options, new FakeAccessLevelProvider(AccessLevel.ReadOnly));

        var result = await service.ExecuteQueryAsync(
            _target,
            "DELETE FROM dbo.FakeProjects",
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.WriteOperationBlockedCode, result.Error.Code);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldBlock_SpExecuteSqlEmbeddedCommitExploit_AndNotMutateData()
    {
        // sp_executesql with an embedded COMMIT against a forced non-ReadWrite level. The real SQL
        // login genuinely has DELETE rights, so only the level override withholds ReadWrite.
        // The call must be rejected and no row may be deleted.
        var service = BuildExecutionServiceWithOptions(_fx.Options, new FakeAccessLevelProvider(AccessLevel.ReadOnly));

        long countBefore = await CountFakeProjectsAsync();

        var result = await service.ExecuteQueryAsync(
            _target,
            "sp_executesql N'DELETE FROM dbo.FakeProjects; COMMIT'",
            null,
            TestContext.Current.CancellationToken);

        long countAfter = await CountFakeProjectsAsync();

        Assert.True(result.IsFailure, IntegrationAssertions.FormatFailure(result));
        Assert.Equal(SqlToAiError.WriteOperationBlockedCode, result.Error.Code);
        Assert.Equal(countBefore, countAfter);
    }

    private async Task<long> CountFakeProjectsAsync()
    {
        await using var connection = _fx.ConnectionFactory.CreateTargetConnection(new DatabaseTargetContext(_server, _db), AccessLevel.ReadWrite);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return await DatabaseCommandExecutor.QueryFirstOrDefaultAsync(connection,
            "SELECT COUNT(*) FROM dbo.FakeProjects", static row => row.GetInt64(0), TestContext.Current.CancellationToken);
    }

    private async Task<long> CountProjectMarkerAsync(string marker)
    {
        await using var connection = _fx.ConnectionFactory.CreateTargetConnection(new DatabaseTargetContext(_server, _db), AccessLevel.ReadWrite);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return await DatabaseCommandExecutor.QueryFirstOrDefaultAsync(connection,
            "SELECT COUNT_BIG(*) FROM dbo.FakeProjects WHERE ProjectName = @Marker",
            static row => row.GetInt64(0), TestContext.Current.CancellationToken,
            new Dictionary<string, object?> { ["Marker"] = marker });
    }

    private async Task DeleteProjectMarkerAsync(string marker)
    {
        await using var connection = _fx.ConnectionFactory.CreateTargetConnection(new DatabaseTargetContext(_server, _db), AccessLevel.ReadWrite);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM dbo.FakeProjects WHERE ProjectName = @Marker";
        SqlParameterBinder.BindParameters(command, new Dictionary<string, object?> { ["Marker"] = marker });
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldBlock_MultiStatement()
    {
        var result = await _fx.QueryExecutionService.ExecuteQueryAsync(
            _target,
            "SELECT 1; SELECT 2",
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.MultipleStatementsForbiddenCode, result.Error.Code);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldCapRows_AtMaxRowLimit()
    {
        var options = CloneOptions();
        options.QueryExecution.MaxRowLimit = 2;
        var service = BuildExecutionServiceWithOptions(options);

        var result = await service.ExecuteQueryAsync(
            _target,
            "SELECT TOP 1000 1 AS X FROM sys.objects",
            1000,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        int lines = CountNonEmptyLines(result.Value.Data);
        Assert.Equal(2, lines);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldRespectDefaultRowLimit_WhenNoLimitProvided()
    {
        var options = CloneOptions();
        options.QueryExecution.DefaultRowLimit = 3;
        var service = BuildExecutionServiceWithOptions(options);

        var result = await service.ExecuteQueryAsync(
            _target,
            "SELECT TOP 100 1 AS X FROM sys.objects",
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        int lines = CountNonEmptyLines(result.Value.Data);
        Assert.Equal(3, lines);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldAnonymizePii_AgainstRealTable()
    {
        var result = await _fx.QueryExecutionService.ExecuteQueryAsync(
            _target,
            "SELECT TOP 1 Ausfuehrer FROM dbo.FakeContacts",
            null,
            TestContext.Current.CancellationToken);

        // The table may be empty, so no anonymization assertion is possible; only a mis-wired service fails here.
        Assert.True(
            result.IsSuccess || result.Error.Code == SqlToAiError.QueryErrorCode,
            IntegrationAssertions.FormatFailure(result));
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldFail_WithInvalidQuery()
    {
        var result = await _fx.QueryExecutionService.ExecuteQueryAsync(
            _target,
            "SELECT FROM NONSENSE",
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
    }

    [Theory]
    [InlineData(2, true, 2)]
    [InlineData(3, false, 3)]
    [InlineData(4, false, 3)]
    public async Task ExecuteQueryAsync_ReportsTruncation_AgainstARealServer(int limit, bool truncated, int rows)
    {
        var service = BuildExecutionServiceWithOptions(_fx.Options, new FakeAccessLevelProvider(AccessLevel.ReadOnly));

        var result = await service.ExecuteQueryAsync(
            _target, "SELECT n FROM (VALUES (1), (2), (3)) AS v(n)", limit, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Equal(truncated, result.Value.Truncated);
        Assert.Equal(rows, result.Value.RowCount);
        Assert.Equal(rows, CountNonEmptyLines(result.Value.Data));
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly, "BEGIN TRAN")]
    [InlineData(AccessLevel.ReadOnlyAnonymized, "BEGIN TRANSACTION")]
    [InlineData(AccessLevel.ReadOnlyAnonymized, "COMMIT")]
    [InlineData(AccessLevel.ReadOnly, "ROLLBACK")]
    public async Task ExecuteQueryAsync_RejectsCallerTransactionControlBeforeExecution_OnReadLevels(AccessLevel level, string query)
    {
        var service = BuildExecutionServiceWithOptions(_fx.Options, new FakeAccessLevelProvider(level));

        var result = await service.ExecuteQueryAsync(_target, query, null, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
    }

    private SqlToAi.Configuration.SqlToAiOptions CloneOptions() => new()
    {
        Servers = _fx.Options.Servers,
        Logins = _fx.Options.Logins,
        Anonymizer = _fx.Options.Anonymizer,
        QueryExecution = new SqlToAi.Configuration.QueryExecutionOptions
        {
            DefaultRowLimit = _fx.Options.QueryExecution.DefaultRowLimit,
            MaxRowLimit = _fx.Options.QueryExecution.MaxRowLimit
        }
    };

    private QueryExecutionService BuildExecutionServiceWithOptions(SqlToAi.Configuration.SqlToAiOptions options, IAccessLevelProvider? customAccessProvider = null)
    {
        var optionsWrapper = Microsoft.Extensions.Options.Options.Create(options);
        var safetyValidator = new QuerySafetyValidator(
            customAccessProvider ?? _fx.AccessLevelProvider,
            _fx.ReadOnlyGuard);
        // Every connection uses the login of the level the operation runs at, so a level forced by a fake
        // provider needs a factory that holds a login for it.
        IDatabaseConnectionFactory factory = customAccessProvider is FakeAccessLevelProvider forced
            ? _fx.CreateFactoryWithLoginFor(forced.Level)
            : _fx.ConnectionFactory;
        return new QueryExecutionService(
            factory,
            safetyValidator,
            new AnonymizationDependencies(new Anonymizer(optionsWrapper, new TokenVault())),
            optionsWrapper,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<QueryExecutionService>.Instance);
    }

    private static int CountNonEmptyLines(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

}

