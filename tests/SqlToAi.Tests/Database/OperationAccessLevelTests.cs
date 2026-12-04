using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class OperationAccessLevelTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    private sealed class SequencedValidator(params QuerySafetyCheckResult[] results) : IQuerySafetyValidator
    {
        private int _next;

        public int Calls => _next;

        public Task<Result<QuerySafetyCheckResult>> ValidateTargetQuerySafetyAsync(
            DatabaseTargetContext target, string query, bool allowSchemaOnly = false, CancellationToken cancellationToken = default) =>
            Next(target);

        public Task<Result<QuerySafetyCheckResult>> ValidateTargetBatchSafetyAsync(
            DatabaseTargetContext target, string query, CancellationToken cancellationToken = default) =>
            Next(target);

        private Task<Result<QuerySafetyCheckResult>> Next(DatabaseTargetContext target)
        {
            var result = results[Math.Min(_next++, results.Length - 1)];
            return Task.FromResult(Result<QuerySafetyCheckResult>.Success(result with { Target = target }));
        }
    }

    [Theory]
    [InlineData(AccessLevel.ReadWrite)]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    public async Task ExecuteQuery_ShouldConnectWithTheValidatedLevel(AccessLevel level)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig("Col1\tVal1"));
        var validator = new SequencedValidator(new QuerySafetyCheckResult(level, level.IsWriteAllowed()));
        var service = new QueryExecutionService(
            factory, validator, new AnonymizationDependencies(new Anonymizer(Options.Create(options), new TokenVault())),
            Options.Create(options), NullLogger<QueryExecutionService>.Instance);

        await service.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", null, Token);

        Assert.Equal([level], factory.RequestedLevels);
    }

    [Fact]
    public async Task CompareQueries_ShouldFail_WhenTheLevelChangesBetweenTheTwoValidations()
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var validator = new SequencedValidator(
            new QuerySafetyCheckResult(AccessLevel.ReadWrite, true),
            new QuerySafetyCheckResult(AccessLevel.ReadOnlyAnonymized, false));
        var service = new QueryComparisonService(
            new QueryExecutionDependencies(factory, validator, Options.Create(options)),
            AnonymizationTestHelper.Dependencies(Options.Create(options)),
            NullLogger<QueryComparisonService>.Instance);

        var result = await service.CompareQueriesAsync(
            new QueryComparisonArgs(TestConstants.QualifiedDatabaseName, "SELECT 1", "SELECT 2"), Token);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
        Assert.Contains("changed", result.Error.Message);
        Assert.Empty(factory.RequestedLevels);
        Assert.Equal(2, validator.Calls);
    }

    [Fact]
    public async Task CompareQueries_ShouldConnectWithTheSharedLevel()
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var validator = new SequencedValidator(new QuerySafetyCheckResult(AccessLevel.ReadOnlyAnonymized, false));
        var service = new QueryComparisonService(
            new QueryExecutionDependencies(factory, validator, Options.Create(options)),
            AnonymizationTestHelper.Dependencies(Options.Create(options)),
            NullLogger<QueryComparisonService>.Instance);

        await service.CompareQueriesAsync(
            new QueryComparisonArgs(TestConstants.QualifiedDatabaseName, "SELECT 1", "SELECT 2"), Token);

        Assert.Equal([AccessLevel.ReadOnlyAnonymized], factory.RequestedLevels);
    }

    [Fact]
    public async Task ExecuteScript_ShouldFailBeforeConnecting_WhenTheLevelChangesBetweenBatches()
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var factory = new MockQueryConnectionFactory();
        var validator = new SequencedValidator(
            new QuerySafetyCheckResult(AccessLevel.ReadWrite, true),
            new QuerySafetyCheckResult(AccessLevel.ReadOnly, false));
        var service = new ScriptExecutionService(
            factory, validator, new NoopBatchExecutor(), Options.Create(options), NullLogger<ScriptExecutionService>.Instance);

        var report = await service.ExecuteAsync(
            new ScriptExecutionRequest(
                new SqlScriptFile("script.sql", "SELECT 1\nGO\nSELECT 2", "UTF-8"), TestConstants.QualifiedDatabaseName),
            Token);

        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, report.Error!.Code);
        Assert.Contains("changed", report.Error.Message);
        Assert.Equal(ScriptTransactionMode.NotStarted, report.Mode);
        Assert.Empty(factory.RequestedLevels);
    }

    private sealed class NoopBatchExecutor : IQueryBatchExecutor
    {
        public Task<Result<QueryExecutionResult>> ExecuteBatchAsync(QueryBatchExecutionArgs args, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No batch must run when validation fails.");
    }
}
