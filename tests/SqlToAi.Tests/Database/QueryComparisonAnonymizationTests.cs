using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class QueryComparisonAnonymizationTests
{
    private const string QueryA = "SELECT Name, Code FROM dbo.Customers";
    private const string QueryB = "SELECT Name, Code FROM dbo.CustomersNew";
    private const string SecretName = "Ralf Huesing";
    private const string SecretCode = "C-12345";
    private const string OnlyInB = "Erika Mustermann";

    private sealed record Origin(string? Table, string? Column, string? Schema = "dbo");

    private sealed class OriginReader(string[] columns, IReadOnlyList<object?[]> rows, Origin?[]? origins) : FakeDbDataReader(columns, rows)
    {
        public override DataTable? GetSchemaTable()
        {
            if (origins is null)
            {
                return null;
            }

            var table = new DataTable();
            table.Columns.Add("ColumnOrdinal", typeof(int));
            table.Columns.Add("BaseTableName", typeof(string));
            table.Columns.Add("BaseColumnName", typeof(string));
            table.Columns.Add("BaseSchemaName", typeof(string));
            for (int i = 0; i < origins.Length; i++)
            {
                DataRow row = table.NewRow();
                row["ColumnOrdinal"] = i;
                row["BaseTableName"] = (object?)origins[i]?.Table ?? DBNull.Value;
                row["BaseColumnName"] = (object?)origins[i]?.Column ?? DBNull.Value;
                row["BaseSchemaName"] = (object?)origins[i]?.Schema ?? DBNull.Value;
                table.Rows.Add(row);
            }
            return table;
        }
    }

    private sealed class ComparisonFactory(
        Origin?[]? originsA, Origin?[]? originsB, Exception? diffFailure = null) : IDatabaseConnectionFactory
    {
        private int _exceptCalls;

        public DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true) =>
            new FakeDbConnection(
                connection => new FakeDbCommand(connection, new FakeDbCommandHandlers(
                    ExecuteReader: command =>
                    {
                        if (command.CommandText.Contains(" EXCEPT ", StringComparison.Ordinal))
                        {
                            if (diffFailure is not null)
                            {
                                throw diffFailure;
                            }
                            // The first difference query is A except B, the second B except A.
                            return ++_exceptCalls == 1
                                ? new FakeDbDataReader(["Name", "Code"], [[SecretName, SecretCode]])
                                : new FakeDbDataReader(["Name", "Code"], [[OnlyInB, "C-99999"]]);
                        }

                        Origin?[]? origins = command.CommandText.Contains("CustomersNew", StringComparison.Ordinal) ? originsB : originsA;
                        return new OriginReader(["Name", "Code"], [], origins);
                    },
                    ExecuteScalar: _ => 2L)),
                new FakeDbConnectionOptions(BeginTransaction: (connection, _) => new FakeDbTransaction(connection)));

        public Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level) => throw new NotSupportedException();
    }

    private sealed record Harness(QueryComparisonService Service, ComparisonFactory Factory, TokenVault Vault, SqlToAiOptions Options);

    private static Harness Build(
        AccessLevel level,
        Origin?[]? originsA = null,
        Origin?[]? originsB = null,
        IAnonymizationRuleProvider? rules = null,
        bool tokenization = false,
        Exception? diffFailure = null)
    {
        var options = AnonymizationTestHelper.BuildTokenizationOptions(enabled: tokenization);
        var bound = Options.Create(options);
        var vault = new TokenVault();
        Origin[] defaults = [new("Customers", "Name"), new("Customers", "Code")];
        var factory = new ComparisonFactory(originsA ?? defaults, originsB ?? [new("CustomersNew", "Name"), new("CustomersNew", "Code")], diffFailure);
        var service = new QueryComparisonService(
            new QueryExecutionDependencies(factory, FakeQuerySafetyValidator.Create(accessLevel: level), bound),
            AnonymizationTestHelper.Dependencies(bound, vault, rules),
            NullLogger<QueryComparisonService>.Instance);
        return new Harness(service, factory, vault, options);
    }

    private static Task<Result<QueryComparisonResult>> CompareAsync(Harness harness, string queryA = QueryA, string queryB = QueryB) =>
        harness.Service.CompareQueriesAsync(
            new QueryComparisonArgs(TestConstants.QualifiedDatabaseName, queryA, queryB), TestContext.Current.CancellationToken);

    private static JsonElement FirstRow(string samples)
    {
        using var document = JsonDocument.Parse(samples.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]);
        return document.RootElement.Clone();
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    public async Task CompareQueries_MasksDifferenceSamples_OnAnonymizedLevels(AccessLevel level)
    {
        var harness = Build(level);

        var result = await CompareAsync(harness);

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.IsEqual);
        foreach (string raw in new[] { SecretName, SecretCode, OnlyInB, "C-99999" })
        {
            Assert.DoesNotContain(raw, result.Value.RowsInANotInB, StringComparison.Ordinal);
            Assert.DoesNotContain(raw, result.Value.RowsInBNotInA, StringComparison.Ordinal);
        }
        Assert.True(result.Value.WasAnonymized);
        Assert.Equal(["Customers.Name", "Customers.Code", "CustomersNew.Name", "CustomersNew.Code"], result.Value.AnonymizedColumns);
        Assert.Equal(SecretName.Length, FirstRow(result.Value.RowsInANotInB).GetProperty("Name").GetString()!.Length);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadWrite)]
    public async Task CompareQueries_ReturnsRawSamples_OnLevelsWithoutAnonymization(AccessLevel level)
    {
        var harness = Build(level);

        var result = await CompareAsync(harness);

        Assert.True(result.IsSuccess);
        Assert.Equal(SecretName, FirstRow(result.Value.RowsInANotInB).GetProperty("Name").GetString());
        Assert.Equal(OnlyInB, FirstRow(result.Value.RowsInBNotInA).GetProperty("Name").GetString());
        Assert.False(result.Value.WasAnonymized);
        Assert.Empty(result.Value.AnonymizedColumns);
    }

    [Fact]
    public async Task CompareQueries_KeepsExemptColumnsRaw_AndMasksTheOthers()
    {
        var rules = new ColumnNameRuleProvider("Code");
        var harness = Build(AccessLevel.ReadOnlyAnonymized, rules: rules);

        var result = await CompareAsync(harness);

        JsonElement row = FirstRow(result.Value.RowsInANotInB);
        Assert.Equal(SecretCode, row.GetProperty("Code").GetString());
        Assert.NotEqual(SecretName, row.GetProperty("Name").GetString());
        Assert.DoesNotContain("Customers.Code", result.Value.AnonymizedColumns);
        Assert.Contains("Customers.Name", result.Value.AnonymizedColumns);
        Assert.Contains(("dbo", "Customers", "Code"), rules.Lookups);
        Assert.Equal(["Customers", "CustomersNew"], rules.Lookups.Select(lookup => lookup.Table).Distinct().Order().ToArray());
    }

    [Fact]
    public async Task CompareQueries_JudgesEachDirectionBySourceQueryOrigin()
    {
        // Query B reads the same output position from a protected column, so only its samples stay masked.
        var rules = new ColumnNameRuleProvider("Code");
        var harness = Build(
            AccessLevel.ReadOnlyAnonymized,
            originsB: [new("CustomersNew", "Name"), new("CustomersNew", "Secret")],
            rules: rules);

        var result = await CompareAsync(harness);

        Assert.Equal(SecretCode, FirstRow(result.Value.RowsInANotInB).GetProperty("Code").GetString());
        Assert.NotEqual("C-99999", FirstRow(result.Value.RowsInBNotInA).GetProperty("Code").GetString());
    }

    [Fact]
    public async Task CompareQueries_MasksEverything_WhenTheSourceOriginIsUnknown()
    {
        var rules = new ColumnNameRuleProvider("Code");
        var harness = Build(AccessLevel.ReadOnlyAnonymized, originsA: [null, null], originsB: [null, null], rules: rules);

        var result = await CompareAsync(harness);

        Assert.DoesNotContain(SecretCode, result.Value.RowsInANotInB, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretName, result.Value.RowsInANotInB, StringComparison.Ordinal);
        Assert.Empty(rules.Lookups);
    }

    [Fact]
    public async Task CompareQueries_LeavesColumnIndependentQueriesUnmasked_LikeExecuteQuery()
    {
        var harness = Build(AccessLevel.ReadOnlyAnonymized);

        var result = await CompareAsync(harness, "SELECT 'Ralf Huesing' AS Name, 'C-12345' AS Code", "SELECT 'x' AS Name, 'y' AS Code");

        Assert.Equal(SecretName, FirstRow(result.Value.RowsInANotInB).GetProperty("Name").GetString());
        Assert.False(result.Value.WasAnonymized);
    }

    [Fact]
    public async Task CompareQueries_UsesTargetScopedTokens_ConsistentWithExecuteQuery()
    {
        var harness = Build(AccessLevel.ReadOnlyAnonymized, tokenization: true);

        var result = await CompareAsync(harness);

        string token = FirstRow(result.Value.RowsInANotInB).GetProperty("Name").GetString()!;
        Assert.StartsWith(harness.Options.Anonymizer.Tokenization.Prefix, token, StringComparison.Ordinal);
        var target = TestTargets.ResolveTarget(harness.Options, TestConstants.QualifiedDatabaseName);
        Assert.True(harness.Vault.TryResolve(token, target, out string? real));
        Assert.Equal(SecretName, real);
        Assert.False(harness.Vault.TryResolve(token, TestTargets.ResolveTarget(
            harness.Options.WithNamedServers("other"), "other/" + TestConstants.DatabaseName), out _));

        // sql_execute_query on the same vault and target issues the identical token for the same plaintext.
        var execFactory = new MockQueryConnectionFactory(new MockQueryRowConfig(
            SecretName, Origin: new MockSchemaOrigin("Customers", "Name", BaseSchemaName: "dbo")));
        var bound = Options.Create(harness.Options);
        var exec = new QueryExecutionService(
            execFactory,
            new FakeQuerySafetyValidator(new QuerySafetyCheckResult(AccessLevel.ReadOnlyAnonymized, false)),
            AnonymizationTestHelper.Dependencies(bound, harness.Vault),
            bound, NullLogger<QueryExecutionService>.Instance);
        var executed = await exec.ExecuteQueryAsync(TestConstants.QualifiedDatabaseName, QueryA, null, TestContext.Current.CancellationToken);

        Assert.Equal(token, FirstRow(executed.Value.Data).GetProperty("Name").GetString());
        Assert.Contains("Customers.Name", executed.Value.AnonymizedColumns);
    }

    [Fact]
    public async Task Benchmark_EmbedsTheMaskedComparison()
    {
        var harness = Build(AccessLevel.ReadWriteAnonymized);
        var benchmark = new OptimizationBenchmarkService(
            harness.Service, new FixedPerformanceService(), Options.Create(harness.Options));

        var result = await benchmark.BenchmarkOptimizationAsync(
            new QueryBenchmarkArgs(TestConstants.QualifiedDatabaseName, QueryA, QueryB), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.DoesNotContain(SecretName, result.Value.Comparison.RowsInANotInB, StringComparison.Ordinal);
        Assert.DoesNotContain(OnlyInB, result.Value.Comparison.RowsInBNotInA, StringComparison.Ordinal);
        Assert.True(result.Value.Comparison.WasAnonymized);
    }

    [Fact]
    public async Task CompareQueries_DoesNotEchoRawServerText_OnAnonymizedLevels()
    {
        var failure = new InvalidOperationException($"Conversion failed when converting the varchar value '{SecretName}' to data type int.");

        var anonymized = await CompareAsync(Build(AccessLevel.ReadOnlyAnonymized, diffFailure: failure));
        var plain = await CompareAsync(Build(AccessLevel.ReadOnly, diffFailure: failure));

        Assert.True(anonymized.IsFailure);
        Assert.DoesNotContain(SecretName, anonymized.Error.Message, StringComparison.Ordinal);
        Assert.True(plain.IsFailure);
        Assert.Contains(SecretName, plain.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompareQueries_SerializesTheMaskingReport()
    {
        var harness = Build(AccessLevel.ReadOnlyAnonymized);

        var result = await CompareAsync(harness);
        string json = JsonSerializer.Serialize(result.Value, typeof(QueryComparisonResult), SqlToAi.Mcp.McpAnalysisJsonContext.Default);

        Assert.Contains("\"was_anonymized\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"anonymized_columns\":[\"Customers.Name\"", json, StringComparison.Ordinal);
    }

    private sealed class FixedPerformanceService : IPerformanceMeasurementService
    {
        private static Result<PerformanceMeasurementResult> Measured() => Result<PerformanceMeasurementResult>.Success(
            new PerformanceMeasurementResult("db", 1, 1, new PerformanceMetrics(10, 10, 10, 0, 0), [], true, null));

        public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(QueryPerformanceArgs args, CancellationToken cancellationToken = default) =>
            Task.FromResult(Measured());

        public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(string databaseName, string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Measured());

        public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(DatabaseTargetContext target, QueryPerformanceArgs args, CancellationToken cancellationToken = default) =>
            Task.FromResult(Measured());
    }
}
