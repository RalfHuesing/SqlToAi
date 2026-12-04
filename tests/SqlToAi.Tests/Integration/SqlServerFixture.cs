using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Metadata;
using SqlToAi.Security;

namespace SqlToAi.Tests.Integration;

/// <summary>
/// Shared fixture for live SQL integration tests.
/// Explicitly loads the copied DemoDB example and its test-only trust overlay instead of user settings.
/// </summary>
public sealed class SqlServerFixture
{
    public SqlToAiOptions Options { get; }
    public SqlConnectionFactory ConnectionFactory { get; }
    public DatabaseAccessCatalog Catalog { get; }
    public AccessLevelProvider AccessLevelProvider { get; }
    public ReadOnlyGuard ReadOnlyGuard { get; }
    public IQuerySafetyValidator QuerySafetyValidator { get; }
    public MetadataProvider MetadataProvider { get; }
    public SchemaService SchemaService { get; }
    public QueryExecutionService QueryExecutionService { get; }
    public QueryValidationService QueryValidationService { get; }
    public IndexSuggestionService IndexSuggestionService { get; }
    public EnvironmentService EnvironmentService { get; }
    public ShowplanExecutionService ShowplanExecutionService { get; }
    public ShowplanXmlParser ShowplanXmlParser { get; }
    public ExplainQueryService ExplainQueryService { get; }
    public Anonymizer Anonymizer { get; }
    public AnonymizationRuleProvider AnonymizationRuleProvider { get; }
    public AnonymizationPolicyResolver AnonymizationPolicyResolver { get; }
    public TokenVault TokenVault { get; }
    public QueryTokenResolver QueryTokenResolver { get; }

    public SqlServerFixture()
    {
        string appsettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.integration.json");
        if (!File.Exists(appsettingsPath))
            throw new FileNotFoundException("The explicit SQL integration demo profile was not copied to the test output.", appsettingsPath);
        var configuration = BuildConfiguration(Path.GetDirectoryName(appsettingsPath)!);

        Options = LoadOptions(configuration);

        var optionsWrapper = Microsoft.Extensions.Options.Options.Create(Options);
        ConnectionFactory   = new SqlConnectionFactory(optionsWrapper);
        Catalog             = new DatabaseAccessCatalog(ConnectionFactory, optionsWrapper, NullLogger<DatabaseAccessCatalog>.Instance);
        AccessLevelProvider = new AccessLevelProvider(Catalog);
        AnonymizationRuleProvider = new AnonymizationRuleProvider(ConnectionFactory, optionsWrapper, NullLogger<AnonymizationRuleProvider>.Instance);
        AnonymizationPolicyResolver = new AnonymizationPolicyResolver(optionsWrapper, AnonymizationRuleProvider);
        ReadOnlyGuard       = new ReadOnlyGuard();
        MetadataProvider    = new MetadataProvider(ConnectionFactory, optionsWrapper, NullLogger<MetadataProvider>.Instance);
        SchemaService       = new SchemaService(ConnectionFactory, AccessLevelProvider, Catalog, MetadataProvider, AnonymizationPolicyResolver, optionsWrapper, NullLogger<SchemaService>.Instance);
        TokenVault          = new TokenVault();
        QueryTokenResolver  = new QueryTokenResolver(TokenVault, optionsWrapper);
        Anonymizer          = new Anonymizer(optionsWrapper, TokenVault);
        QuerySafetyValidator = new QuerySafetyValidator(AccessLevelProvider, ReadOnlyGuard);
        QueryExecutionService = new QueryExecutionService(ConnectionFactory, QuerySafetyValidator, new AnonymizationDependencies(Anonymizer, AnonymizationRuleProvider, QueryTokenResolver), optionsWrapper, NullLogger<QueryExecutionService>.Instance);
        QueryValidationService = new QueryValidationService(ConnectionFactory, QuerySafetyValidator, optionsWrapper, NullLogger<QueryValidationService>.Instance);
        IndexSuggestionService = new IndexSuggestionService(ConnectionFactory, AccessLevelProvider, optionsWrapper, NullLogger<IndexSuggestionService>.Instance);
        EnvironmentService = new EnvironmentService(ConnectionFactory, AccessLevelProvider, optionsWrapper, NullLogger<EnvironmentService>.Instance);
        ShowplanExecutionService = new ShowplanExecutionService(ConnectionFactory, optionsWrapper, NullLogger<ShowplanExecutionService>.Instance);
        ShowplanXmlParser = new ShowplanXmlParser(optionsWrapper);
        ExplainQueryService = new ExplainQueryService(
            ShowplanExecutionService,
            ShowplanXmlParser,
            new ExplainQueryStatementGuard(ReadOnlyGuard),
            AccessLevelProvider,
            optionsWrapper,
            NullLogger<ExplainQueryService>.Instance);
    }

    private static SqlToAiOptions LoadOptions(IConfigurationRoot configuration)
    {
        var options = configuration.GetSection("SqlToAi").Get<SqlToAiOptions>() ?? new SqlToAiOptions();
        ConfigurationResolver.Resolve(options);
        return options;
    }

    public SqlConnectionFactory CreateFactoryWithLoginFor(AccessLevel level)
    {
        SqlToAiOptions options = LoadOptions(BuildConfiguration(AppContext.BaseDirectory));
        CopyReadWriteLoginTo(options, level);
        return new SqlConnectionFactory(Microsoft.Extensions.Options.Options.Create(options));
    }

    public SqlToAiOptions CreateOptionsWithOnlyLoginFor(AccessLevel level)
    {
        SqlToAiOptions options = LoadOptions(BuildConfiguration(AppContext.BaseDirectory));
        CopyReadWriteLoginTo(options, level);
        if (level != AccessLevel.ReadWrite)
        {
            options.Servers[TestTargets.ServerAlias].Logins.ReadWrite.Enabled = false;
        }

        return options;
    }

    private static void CopyReadWriteLoginTo(SqlToAiOptions options, AccessLevel level)
    {
        LevelLoginOptions source = options.Servers[TestTargets.ServerAlias].Logins.ReadWrite;
        LevelLoginOptions entry = options.Servers[TestTargets.ServerAlias].Logins.Get(level)!;
        entry.Enabled = true;
        entry.UserId = source.UserId;
        entry.Password = source.Password;
        entry.IntegratedSecurity = source.IntegratedSecurity;
    }

    internal static IConfigurationRoot BuildConfiguration(string basePath)
    {
        return new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.integration.json", optional: false, reloadOnChange: false)
            .AddJsonFile("appsettings.integration.test.json", optional: false, reloadOnChange: false)
            .AddEnvironmentVariables("SQLTOAI_INTEGRATION_")
            .Build();
    }

}

/// <summary>
/// xUnit v3 collection that shares a single <see cref="SqlServerFixture"/> across all integration test classes.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerCollectionFixture : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}

