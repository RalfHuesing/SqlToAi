using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

// The guard decides with the policy level and the connection uses the login level. They differ for one combination
// (ReadOnly and ReadWriteAnonymized on the same database), so every service has to ask the access once and use both parts.
public sealed class LoginLevelPropagationTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    public static TheoryData<AccessLevel, AccessLevel> LevelPairs => new()
    {
        { AccessLevel.ReadWrite, AccessLevel.ReadWrite },
        { AccessLevel.ReadWriteAnonymized, AccessLevel.ReadWriteAnonymized },
        { AccessLevel.ReadOnly, AccessLevel.ReadOnly },
        { AccessLevel.ReadOnlyAnonymized, AccessLevel.ReadOnlyAnonymized },
        { AccessLevel.ReadOnlyAnonymized, AccessLevel.ReadOnly },
    };

    private sealed class LevelRecordingFactory : IDatabaseConnectionFactory
    {
        private readonly object _gate = new();
        private readonly List<AccessLevel> _levels = [];

        public IReadOnlyList<AccessLevel> Levels
        {
            get { lock (_gate) { return [.. _levels]; } }
        }

        public DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true)
        {
            lock (_gate)
            {
                _levels.Add(level);
            }

            return new FakeDbConnection(connection => new FakeDbCommand(connection, new FakeDbCommandHandlers(
                ExecuteReader: _ => new FakeDbDataReader(["value"], []),
                ExecuteScalar: _ => 1,
                ExecuteNonQuery: _ => 0)));
        }

        public Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level) => throw new NotSupportedException();

        public DbConnection CreateConnection(string? databaseName = null) => throw new NotSupportedException();
    }

    private sealed class LevelRecordingRules : IAnonymizationRuleProvider
    {
        public List<AccessLevel> Levels { get; } = [];

        public Task<bool> IsExcludedAsync(DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default)
        {
            Levels.Add(loginLevel);
            return Task.FromResult(false);
        }
    }

    private static SqlToAiOptions Options() => new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);

    private static IOptions<SqlToAiOptions> Bound(SqlToAiOptions options) => Microsoft.Extensions.Options.Options.Create(options);

    private static DatabaseTargetContext Target(SqlToAiOptions options) => TestTargets.ResolveTarget(options, TestConstants.QualifiedDatabaseName);

    private static QuerySafetyValidator Validator(AccessLevel level, AccessLevel loginLevel) =>
        new(new FakeAccessLevelProvider(level, loginLevel), new ReadOnlyGuard());

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task Validator_ReturnsTheLoginLevelNextToThePolicyLevel(AccessLevel level, AccessLevel loginLevel)
    {
        var options = Options();

        var result = await Validator(level, loginLevel).ValidateTargetQuerySafetyAsync(Target(options), "SELECT 1", cancellationToken: Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(level, result.Value.AccessLevel);
        Assert.Equal(loginLevel, result.Value.LoginLevel);
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task DataExport_ConnectsWithTheLoginLevelOfTheAccessItGuardedWith(AccessLevel level, AccessLevel loginLevel)
    {
        using var temp = TestTempDirectory.Create();
        var options = Options();
        var factory = new LevelRecordingFactory();
        var service = new DataExportService(
            factory,
            Validator(level, loginLevel),
            new ReadOnlyGuard(),
            new AnonymizationDependencies(new Anonymizer(Bound(options), new TokenVault()), new LevelRecordingRules()),
            Bound(options),
            NullLogger<DataExportService>.Instance);

        await service.ExportDataAsync(new DataExportRequest(TestConstants.QualifiedDatabaseName, "SELECT 1", temp.GetPath("out.csv")), Token);

        Assert.NotEmpty(factory.Levels);
        Assert.All(factory.Levels, connected => Assert.Equal(loginLevel, connected));
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task QueryValidation_ConnectsWithTheLoginLevelOfTheAccessItGuardedWith(AccessLevel level, AccessLevel loginLevel)
    {
        var options = Options();
        var factory = new LevelRecordingFactory();
        var service = new QueryValidationService(factory, Validator(level, loginLevel), Bound(options), NullLogger<QueryValidationService>.Instance);

        await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", Token);

        Assert.NotEmpty(factory.Levels);
        Assert.All(factory.Levels, connected => Assert.Equal(loginLevel, connected));
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task PerformanceMeasurement_ConnectsWithTheLoginLevelOfTheAccessItGuardedWith(AccessLevel level, AccessLevel loginLevel)
    {
        var options = Options();
        var factory = new LevelRecordingFactory();
        var service = new PerformanceMeasurementService(
            new QueryExecutionDependencies(factory, Validator(level, loginLevel), Bound(options)),
            NullLogger<PerformanceMeasurementService>.Instance);

        await service.MeasurePerformanceAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", Token);

        Assert.NotEmpty(factory.Levels);
        Assert.All(factory.Levels, connected => Assert.Equal(loginLevel, connected));
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task ExplainQuery_RunsTheShowplanWithTheLoginLevelOfTheAccessItGuardedWith(AccessLevel level, AccessLevel loginLevel)
    {
        var options = Options();
        var factory = new LevelRecordingFactory();
        var service = new ExplainQueryService(
            new ShowplanExecutionService(factory, Bound(options), NullLogger<ShowplanExecutionService>.Instance),
            new ShowplanXmlParser(Bound(options)),
            new ExplainQueryStatementGuard(new ReadOnlyGuard()),
            new FakeAccessLevelProvider(level, loginLevel),
            Bound(options),
            NullLogger<ExplainQueryService>.Instance);

        await service.ExplainQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", cancellationToken: Token);

        Assert.NotEmpty(factory.Levels);
        Assert.All(factory.Levels, connected => Assert.Equal(loginLevel, connected));
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task IndexSuggestion_ConnectsWithTheLoginLevelOfTheAccessItGuardedWith(AccessLevel level, AccessLevel loginLevel)
    {
        var options = Options();
        var factory = new LevelRecordingFactory();
        var service = new IndexSuggestionService(
            factory, new FakeAccessLevelProvider(level, loginLevel), Bound(options), NullLogger<IndexSuggestionService>.Instance);

        await service.SuggestIndexesAsync(TestConstants.QualifiedDatabaseName, cancellationToken: Token);

        Assert.NotEmpty(factory.Levels);
        Assert.All(factory.Levels, connected => Assert.Equal(loginLevel, connected));
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public async Task Environment_ConnectsWithTheLoginLevelOfTheAccessItGuardedWith(AccessLevel level, AccessLevel loginLevel)
    {
        var options = Options();
        var factory = new LevelRecordingFactory();
        var service = new EnvironmentService(
            factory, new FakeAccessLevelProvider(level, loginLevel), Bound(options), NullLogger<EnvironmentService>.Instance);

        await service.GetEnvironmentAsync(TestConstants.QualifiedDatabaseName, Token);

        Assert.NotEmpty(factory.Levels);
        Assert.All(factory.Levels, connected => Assert.Equal(loginLevel, connected));
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadWrite)]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    public void SecondaryConnectionBuilder_Fallback_UsesTheLoginLevelOfTheCaller(AccessLevel loginLevel)
    {
        var options = Options();
        var factory = new LevelRecordingFactory();
        var server = options.Servers[TestTargets.ServerAlias];

        using var connection = SecondaryConnectionBuilder.CreateForOwner(
            Target(options), loginLevel, server, server.AnonymizationRules, SecondaryConnectionBuilder.AnonymizationRulesApplicationName, factory);

        Assert.Equal([loginLevel], factory.Levels);
    }

    // The schema operations share one fixture whose database is granted to ReadOnly and ReadWriteAnonymized: the policy
    // level is ReadOnlyAnonymized while the connection, the metadata and the rule lookups use the ReadOnly login.
    [Fact]
    public async Task SchemaService_UsesThePolicyLevelForGuardsAndTheLoginLevelForEverythingElse_AtEveryEntryPoint()
    {
        var fixture = new SchemaPresentationFixture { ObjectType = "U" };
        var service = fixture.CreateService(AccessLevel.ReadOnly, AccessLevel.ReadWriteAnonymized);
        string database = TestConstants.QualifiedDatabaseName;

        await service.GetSchemaAsync(database, "sales.Customers", Token);
        await service.GetSchemaForeignKeysAsync(database, "sales.Customers", Token);
        await service.GetSchemaIndexesAsync(database, "sales.Customers", Token);
        await service.GetSchemaConstraintsAsync(database, "sales.Customers", Token);
        await service.GetObjectReferencesAsync(database, "sales.Customers", Token);
        await service.GetRoutineParametersAsync(database, "sales.Customers", Token);
        await service.GetTriggerDefinitionAsync(database, "sales.Customers", "Changed", Token);
        await service.SearchObjectsAsync(database, "Customers", cancellationToken: Token);
        await service.GetSchemaBatchAsync(database, objectName: System.Text.Json.JsonSerializer.SerializeToElement("sales.Customers"), cancellationToken: Token);

        fixture.ExportDiscovery = true;
        var verified = await service.VerifyTargetAsync(new DatabaseTargetContext(TestTargets.ServerAlias, TestConstants.DatabaseName), Token);
        Assert.True(verified.IsSuccess);
        Assert.Equal(AccessLevel.ReadOnlyAnonymized, verified.Value.Access.Level);
        Assert.Equal(AccessLevel.ReadOnly, verified.Value.Access.LoginLevel);
        var objects = await service.GetExportObjectsAsync(verified.Value, Token);
        Assert.True(objects.IsSuccess);

        Assert.NotEmpty(fixture.RequestedLevels);
        Assert.All(fixture.RequestedLevels, connected => Assert.Equal(AccessLevel.ReadOnly, connected));
        Assert.NotEmpty(fixture.MetadataLevels);
        Assert.All(fixture.MetadataLevels, level => Assert.Equal(AccessLevel.ReadOnly, level));
        Assert.NotEmpty(fixture.RuleLevels);
        Assert.All(fixture.RuleLevels, level => Assert.Equal(AccessLevel.ReadOnly, level));
        Assert.NotEmpty(fixture.PolicyLevels);
        Assert.All(fixture.PolicyLevels, level => Assert.Equal(AccessLevel.ReadOnlyAnonymized, level));
    }
}
