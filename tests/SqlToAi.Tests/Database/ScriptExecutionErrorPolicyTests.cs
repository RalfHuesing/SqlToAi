using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class ScriptExecutionErrorPolicyTests
{
    private const string Marker = "secret-value-xyz";

    private static async Task<ScriptExecutionReport> RunAsync(AccessLevel level, bool useTransaction)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        var bound = Options.Create(options);
        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig(
            ThrowOnExecute: SqlExceptionFactory.Create(245, $"Conversion failed when converting the varchar value '{Marker}' to data type int.")));
        var validator = new FakeQuerySafetyValidator(new QuerySafetyCheckResult(level, level is AccessLevel.ReadWrite or AccessLevel.ReadWriteAnonymized));
        var query = new QueryExecutionService(
            factory, validator, AnonymizationTestHelper.Dependencies(bound), bound, NullLogger<QueryExecutionService>.Instance);
        var script = new ScriptExecutionService(factory, validator, query, bound, NullLogger<ScriptExecutionService>.Instance);

        return await script.ExecuteAsync(
            new ScriptExecutionRequest(
                new SqlScriptFile("script.sql", "SELECT Id FROM Accounts WHERE Ref = '1'", "UTF-8"),
                TestConstants.QualifiedDatabaseName,
                UseTransaction: useTransaction),
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnlyAnonymized, true)]
    [InlineData(AccessLevel.ReadWriteAnonymized, true)]
    [InlineData(AccessLevel.ReadWriteAnonymized, false)]
    public async Task ExecuteAsync_DoesNotEchoRawServerText_OnAnonymizedLevels(AccessLevel level, bool useTransaction)
    {
        var report = await RunAsync(level, useTransaction);

        Assert.Equal(ScriptExecutionStatus.Failed, report.Status);
        Assert.DoesNotContain(Marker, ScriptExecutionReportRenderer.Render(report), StringComparison.Ordinal);
        Assert.Contains("(SQL error 245)", report.Error!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly, true)]
    [InlineData(AccessLevel.ReadWrite, true)]
    [InlineData(AccessLevel.ReadWrite, false)]
    public async Task ExecuteAsync_KeepsRawServerText_OnLevelsWithoutAnonymization(AccessLevel level, bool useTransaction)
    {
        var report = await RunAsync(level, useTransaction);

        Assert.Equal(ScriptExecutionStatus.Failed, report.Status);
        Assert.Contains(Marker, report.Error!.Message, StringComparison.Ordinal);
    }
}
