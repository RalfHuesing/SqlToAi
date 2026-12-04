using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Tests.Database;

public sealed class QueryExecutionServiceTransactionTests
{
    // The fake validator stands in for the pipeline's WriteOperationBlocked error; the real regex is covered by the QuerySafetyValidator tests.
    [Theory]
    [InlineData("sp_executesql N'DELETE FROM Customers'")]
    [InlineData("EXEC sp_executesql N'DELETE FROM dbo.Customers; COMMIT'")]
    [InlineData("sys.sp_executesql N'DELETE FROM Customers'")]
    public async Task ExecuteQueryAsync_ShouldReject_SpExecuteSql_BeforeTouchingDatabase(string query)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(SqlToAiError.WriteOperationBlocked(
                "The query contains mutating SQL keywords and was rejected.")),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, query, null, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.WriteOperationBlockedCode, result.Error.Code);
        Assert.Null(factory.LastConnection);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly, "BEGIN TRAN")]
    [InlineData(AccessLevel.ReadOnly, "BEGIN TRANSACTION")]
    [InlineData(AccessLevel.ReadOnly, "COMMIT")]
    [InlineData(AccessLevel.ReadOnly, "ROLLBACK TRAN")]
    [InlineData(AccessLevel.ReadOnly, "SAVE TRAN sp1")]
    [InlineData(AccessLevel.ReadOnlyAnonymized, "BEGIN TRAN")]
    [InlineData(AccessLevel.ReadOnlyAnonymized, "ROLLBACK")]
    [InlineData(AccessLevel.ReadOnlyAnonymized, "SET IMPLICIT_TRANSACTIONS ON")]
    public async Task ExecuteQueryAsync_ShouldRejectCallerTransactionControl_BeforeOpeningAConnection_OnReadLevels(AccessLevel level, string query)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(level, IsWriteAllowed: false)),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, query, null, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
        Assert.Contains("transaction", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(factory.LastConnection);
    }

    [Theory]
    [InlineData("SELECT 'BEGIN TRAN' AS Text")]
    [InlineData("SELECT 1 /* COMMIT */")]
    public async Task ExecuteQueryAsync_ShouldNotTreatLiteralsOrCommentsAsTransactionControl(string query)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(AccessLevel.ReadOnly, IsWriteAllowed: false)),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, query, null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(AccessLevel.ReadWrite)]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    public async Task ExecuteQueryAsync_ShouldKeepAllowingTransactionControl_OnWriteCapableLevels(AccessLevel level)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(level, IsWriteAllowed: true)),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "BEGIN TRAN", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.NotNull(factory.LastConnection);
    }

    // Defense in depth independent of any keyword: a changed @@TRANCOUNT after execution must fail the query.
    [Fact]
    public async Task ExecuteQueryAsync_ShouldRejectResult_WhenTransactionStateChangedDuringExecution()
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig(TranCountSequence: new MockTranCountSequence(1, 0)));
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(AccessLevel.ReadOnly, IsWriteAllowed: false)),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
        Assert.Equal(0, factory.LastConnection?.LastTransaction?.CommitCount);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSwallowRollbackFailure_AfterTransactionIntegrityViolation()
    {
        // The transaction is often already gone when the defensive rollback runs; that failure must not mask the violation error.
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig(
            TranCountSequence: new MockTranCountSequence(1, 0), ThrowOnRollback: true));
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(AccessLevel.ReadOnly, IsWriteAllowed: false)),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSucceed_WhenTransactionStateUnchanged_NoRegression()
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig(TranCountSequence: new MockTranCountSequence(1, 1)));
        var service = new QueryExecutionService(
            factory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(AccessLevel.ReadOnly, IsWriteAllowed: false)),
            new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        var result = await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
        Assert.Equal(0, factory.LastConnection?.LastTransaction?.CommitCount);
    }
}

