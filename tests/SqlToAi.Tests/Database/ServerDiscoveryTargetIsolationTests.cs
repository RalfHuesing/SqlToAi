using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Metadata;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

/// <summary>
/// Milestone 3.3 acceptance tests: verifies server discovery (sql_list_servers),
/// explicit server-qualified database listing (sql_list_databases), and partial matching (sql_search_databases).
/// Verifies zero database calls for server discovery, strict pre-check validation, and cross-server catalog isolation.
/// </summary>
public sealed class ServerDiscoveryTargetIsolationTests
{
    private sealed class DiscoveryTrackingConnectionFactory : IDatabaseConnectionFactory
    {
        public List<string?> OpenedCatalogServers { get; } = [];
        public int CatalogConnectionCount { get; private set; }
        public bool FailCatalogQuery { get; set; }
        public Exception? CatalogQueryFailure { get; set; }
        public Action? BeforeCatalogQueryFailure { get; set; }
        public int CatalogQueryCount { get; private set; }
        public FakeDbConnection? LastCatalogConnection { get; private set; }
        public List<AccessLevel> OpenedCatalogLevels { get; } = [];
        public HashSet<AccessLevel> FailingLevels { get; } = [];

        public Dictionary<(string Alias, AccessLevel Level), string[]> DatabasesByLogin { get; } = [];

        public DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true) => throw new NotSupportedException();

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Returned fake connection is owned by caller.")]
        public Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level)
        {
            CatalogConnectionCount++;
            OpenedCatalogServers.Add(serverAlias);
            OpenedCatalogLevels.Add(level);
            string[] visible = DatabasesByLogin.GetValueOrDefault((serverAlias ?? string.Empty, level), []);
            LastCatalogConnection = new FakeDbConnection(conn => new FakeDbCommand(conn, new FakeDbCommandHandlers(
                ExecuteReader: cmd =>
                {
                    CatalogQueryCount++;
                    if (CatalogQueryFailure is not null)
                    {
                        BeforeCatalogQueryFailure?.Invoke();
                        throw CatalogQueryFailure;
                    }
                    if (FailCatalogQuery || FailingLevels.Contains(level))
                    {
                        throw new InvalidOperationException("Simulated catalog query failure");
                    }

                    if (cmd.CommandText.Contains("sys.databases", StringComparison.OrdinalIgnoreCase))
                    {
                        return new FakeDbDataReader(
                            ["name", "IsServerAdmin"],
                            [.. visible.Select(name => new object?[] { name, 0 })]);
                    }

                    return new FakeDbDataReader(["val"], []);
                })));
            return Result<DbConnection>.Success(LastCatalogConnection);
        }
    }

    private static (SchemaService Service, DiscoveryTrackingConnectionFactory Factory) CreateService(
        Action<SqlToAiOptions>? configure = null,
        CapturingLogger<DatabaseAccessCatalog>? logger = null,
        AccessLevel level = AccessLevel.ReadWrite)
    {
        var options = new SqlToAiOptions();
        options.Servers["alpha"] = new NamedServerOptions { Server = "srv-alpha", TrustServerCertificate = true };
        options.Servers["beta"] = new NamedServerOptions { Server = "srv-beta", TrustServerCertificate = true };
        foreach (NamedServerOptions server in options.Servers.Values)
        {
            server.Logins.Get(level)!.IntegratedSecurity = true;
        }

        configure?.Invoke(options);

        var factory = new DiscoveryTrackingConnectionFactory();
        factory.DatabasesByLogin[("alpha", level)] = ["CustomersDb", "OrdersDb"];
        factory.DatabasesByLogin[("beta", level)] = ["FinanceDb"];
        var opts = Options.Create(options);
        var catalog = new DatabaseAccessCatalog(factory, opts,
            (ILogger<DatabaseAccessCatalog>?)logger ?? NullLogger<DatabaseAccessCatalog>.Instance);
        var access = new AccessLevelProvider(catalog);
        var metadata = new MetadataProvider(factory, opts, NullLogger<MetadataProvider>.Instance);
        var policy = new AlwaysAllowPolicyResolver();
        var service = new SchemaService(factory, access, catalog, metadata, policy, opts, NullLogger<SchemaService>.Instance);
        return (service, factory);
    }

    [Fact]
    public void ListServers_ReturnsCanonicalConfiguredAliases_WithoutDatabaseConnection()
    {
        var (service, factory) = CreateService();

        var serversResult = service.ListServers();

        Assert.True(serversResult.IsSuccess);
        var servers = serversResult.Value;
        Assert.Equal(2, servers.Count);
        Assert.Contains("alpha", servers);
        Assert.Contains("beta", servers);
        Assert.Equal(0, factory.CatalogConnectionCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ListDatabasesAsync_EmptyServer_FailsBeforeConnection(string emptyServer)
    {
        var (service, factory) = CreateService();

        var result = await service.ListDatabasesAsync(emptyServer, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
        Assert.Equal(0, factory.CatalogConnectionCount);
    }

    [Fact]
    public async Task ListDatabasesAsync_UnknownServer_FailsBeforeConnection()
    {
        var (service, factory) = CreateService();

        var result = await service.ListDatabasesAsync("unknown_srv", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
        Assert.Contains("unknown_srv", result.Error.Message);
        Assert.Equal(0, factory.CatalogConnectionCount);
    }

    [Fact]
    public async Task ListDatabasesAsync_RoutesOnlyToRequestedServer_AndAppliesTargetGrants()
    {
        var (service, factory) = CreateService();

        var resultAlpha = await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken);
        Assert.True(resultAlpha.IsSuccess);
        Assert.Equal(2, resultAlpha.Value.Names.Count);
        Assert.Contains("alpha/CustomersDb", resultAlpha.Value.Names);
        Assert.Contains("alpha/OrdersDb", resultAlpha.Value.Names);
        Assert.DoesNotContain("beta/FinanceDb", resultAlpha.Value.Names);

        var resultBeta = await service.ListDatabasesAsync("beta", TestContext.Current.CancellationToken);
        Assert.True(resultBeta.IsSuccess);
        Assert.Single(resultBeta.Value.Names);
        Assert.Contains("beta/FinanceDb", resultBeta.Value.Names);
        Assert.DoesNotContain("alpha/CustomersDb", resultBeta.Value.Names);
        Assert.DoesNotContain("alpha/OrdersDb", resultBeta.Value.Names);

        Assert.Equal(2, factory.CatalogConnectionCount);
        Assert.Equal(["alpha", "beta"], factory.OpenedCatalogServers);
    }

    [Fact]
    public async Task ListDatabasesAsync_CatalogQueryFailure_FailsWithoutFallback_ForRequestedServerOnly()
    {
        var (service, factory) = CreateService();
        factory.FailCatalogQuery = true;

        var resultAlpha = await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken);

        // The only login failed: there is no static grant list to fall back to.
        Assert.True(resultAlpha.IsFailure);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, resultAlpha.Error.Code);
        Assert.Contains("SqlToAi:Servers:alpha", resultAlpha.Error.Message);
        Assert.Equal(["alpha"], factory.OpenedCatalogServers);
    }

    [Fact]
    public async Task ListDatabasesAsync_OneLevelFails_KeepsDatabasesOfTheWorkingLevel()
    {
        var (service, factory) = CreateService(options =>
        {
            foreach (NamedServerOptions server in options.Servers.Values)
            {
                server.Logins.ReadOnly.IntegratedSecurity = true;
            }
        });
        factory.DatabasesByLogin[("alpha", AccessLevel.ReadOnly)] = ["CustomersDb"];
        factory.FailingLevels.Add(AccessLevel.ReadWrite);

        var result = await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken);

        // ReadWrite failed, so only what the ReadOnly login reaches is listed; its failure could not widen access.
        Assert.True(result.IsSuccess);
        Assert.Equal(2, factory.CatalogConnectionCount);
        Assert.Equal("alpha/CustomersDb", Assert.Single(result.Value.Names));
    }

    [Fact]
    public async Task ListDatabasesAsync_FailedMoreRestrictiveLevel_DeniesDatabasesOfTheOtherLevel()
    {
        var (service, factory) = CreateService(options =>
        {
            foreach (NamedServerOptions server in options.Servers.Values)
            {
                server.Logins.SchemaOnly.IntegratedSecurity = true;
            }
        });
        factory.FailingLevels.Add(AccessLevel.SchemaOnly);

        var result = await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken);

        // The failed SchemaOnly login might have restricted these databases further, so none is listed.
        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.Names);
    }

    [Fact]
    public async Task ListDatabasesAsync_ReadWriteAnonymizedLogin_PreservesServerAndExclusionFilters()
    {
        var (service, factory) = CreateService(
            options => options.Servers["alpha"].ExcludedDatabases = ["Orders*"],
            level: AccessLevel.ReadWriteAnonymized);

        var alpha = await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken);
        var beta = await service.ListDatabasesAsync("beta", TestContext.Current.CancellationToken);

        Assert.True(alpha.IsSuccess);
        Assert.Equal("alpha/CustomersDb", Assert.Single(alpha.Value.Names));
        Assert.True(beta.IsSuccess);
        Assert.Equal("beta/FinanceDb", Assert.Single(beta.Value.Names));
        Assert.Equal(["alpha", "beta"], factory.OpenedCatalogServers);
        Assert.All(factory.OpenedCatalogLevels, level => Assert.Equal(AccessLevel.ReadWriteAnonymized, level));
    }

    [Theory]
    [InlineData("list", "sql-timeout", SqlToAiError.TimeoutCode)]
    [InlineData("search", "nested-timeout", SqlToAiError.TimeoutCode)]
    [InlineData("list", "tls-certificate", SqlToAiError.InfrastructureErrorCode)]
    public async Task CatalogQueryTimeoutOrTlsFailure_ReturnsSafeErrorAfterOpenWithoutFallback(
        string operation, string failureKind, string expectedCode)
    {
        const string marker = "synthetic-secret-marker";
        var logger = new CapturingLogger<DatabaseAccessCatalog>();
        var (service, factory) = CreateService(logger: logger);
        factory.CatalogQueryFailure = failureKind switch
        {
            "sql-timeout" => SqlExceptionFactory.Create(-2, $"Timeout; SSL Provider Password={marker};Server=raw-marker;"),
            "nested-timeout" => new InvalidOperationException($"outer {marker}", new TimeoutException($"inner {marker}")),
            "tls-certificate" => SqlExceptionFactory.Create(unchecked((int)0x80090325), $"Certificate failure Password={marker};Server=raw-marker;"),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind))
        };

        var result = operation == "list"
            ? await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken)
            : await service.SearchDatabasesAsync("alpha", "Customer", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(expectedCode, result.Error.Code);
        Assert.Contains("SqlToAi:Servers:alpha", result.Error.Message);
        Assert.DoesNotContain(marker, result.Error.Message);
        Assert.DoesNotContain("raw-marker", result.Error.Message);
        Assert.DoesNotContain("ConnectTimeout", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, factory.CatalogConnectionCount);
        Assert.Equal(1, factory.LastCatalogConnection!.OpenCount);
        Assert.Equal(1, factory.CatalogQueryCount);
        Assert.NotEmpty(logger.Entries);
        Assert.All(logger.Entries, entry =>
        {
            Assert.Contains("SqlToAi:Servers:alpha", entry.Message);
            Assert.DoesNotContain(marker, entry.Message);
            Assert.Null(entry.Exception);
        });
    }

    [Fact]
    public async Task CatalogQueryOrdinaryFailure_FailsClosedWithoutFallbackAndWithSafeLog()
    {
        const string marker = "synthetic-secret-marker";
        var logger = new CapturingLogger<DatabaseAccessCatalog>();
        var (service, factory) = CreateService(logger: logger);
        factory.CatalogQueryFailure = new InvalidOperationException($"query failed Password={marker};Server=raw-marker;");

        var result = await service.ListDatabasesAsync("alpha", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, result.Error.Code);
        Assert.Contains("SqlToAi:Servers:alpha", result.Error.Message);
        Assert.DoesNotContain(marker, result.Error.Message);
        Assert.DoesNotContain("raw-marker", result.Error.Message);
        Assert.Equal(1, factory.LastCatalogConnection!.OpenCount);
        Assert.Equal(1, factory.CatalogQueryCount);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("SqlToAi:Servers:alpha", entry.Message);
        Assert.Contains("grants no databases", entry.Message);
        Assert.DoesNotContain(marker, entry.Message);
        Assert.DoesNotContain("raw-marker", entry.Message);
        Assert.Null(entry.Exception);
    }

    [Fact]
    public async Task CatalogReaderRequestedCancellation_PropagatesWithoutFallback()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var logger = new CapturingLogger<DatabaseAccessCatalog>();
        var (service, factory) = CreateService(logger: logger);
        factory.CatalogQueryFailure = new OperationCanceledException(cancellation.Token);
        factory.BeforeCatalogQueryFailure = () => cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ListDatabasesAsync("alpha", cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(1, factory.LastCatalogConnection!.OpenCount);
        Assert.Equal(1, factory.CatalogQueryCount);
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SearchDatabasesAsync_EmptySearchTerm_FailsBeforeConnection(string emptyTerm)
    {
        var (service, factory) = CreateService();

        var result = await service.SearchDatabasesAsync("alpha", emptyTerm, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
        Assert.Equal(0, factory.CatalogConnectionCount);
    }

    [Fact]
    public async Task SearchDatabasesAsync_CaseInsensitiveSubstringMatch_OnTargetServer()
    {
        var (service, factory) = CreateService();

        var matchOrders = await service.SearchDatabasesAsync("alpha", "ord", TestContext.Current.CancellationToken);
        Assert.True(matchOrders.IsSuccess);
        Assert.Single(matchOrders.Value.Names);
        Assert.Equal("alpha/OrdersDb", matchOrders.Value.Names[0]);

        var matchAll = await service.SearchDatabasesAsync("alpha", "db", TestContext.Current.CancellationToken);
        Assert.True(matchAll.IsSuccess);
        Assert.Equal(2, matchAll.Value.Names.Count);
        Assert.Contains("alpha/CustomersDb", matchAll.Value.Names);
        Assert.Contains("alpha/OrdersDb", matchAll.Value.Names);

        var matchNone = await service.SearchDatabasesAsync("alpha", "Finance", TestContext.Current.CancellationToken);
        Assert.True(matchNone.IsSuccess);
        Assert.Empty(matchNone.Value.Names);

        // Searching for server alias does not match because search operates on raw DB name only
        var matchAlias = await service.SearchDatabasesAsync("alpha", "alpha", TestContext.Current.CancellationToken);
        Assert.True(matchAlias.IsSuccess);
        Assert.Empty(matchAlias.Value.Names);
    }
}
