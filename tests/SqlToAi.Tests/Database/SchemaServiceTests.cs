using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Metadata;
using SqlToAi.Security;

namespace SqlToAi.Tests.Database;

#pragma warning disable CS8765

public sealed class SchemaServiceTests
{
    private static readonly Type TargetType = typeof(SchemaService);

    [Fact]
    public async Task ListDatabasesAsync_ShouldReturnAllowedDatabases_WhenQuerySucceeds()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName, $"{TestTargets.ServerAlias}/SalesDb"];
        
        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act
        var result = await service.ListDatabasesAsync(TestTargets.ServerAlias, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value.Names.Count);
        Assert.Contains(TestConstants.QualifiedDatabaseName, result.Value.Names);
        Assert.Contains($"{TestTargets.ServerAlias}/SalesDb", result.Value.Names);
        Assert.Null(result.Value.Note);
    }

    private sealed class PartialSource(params AccessLevel[] failing) : ILevelDatabaseSource
    {
        public Task<LevelDatabases> LoadAsync(string serverAlias, AccessLevel level, CancellationToken cancellationToken) =>
            failing.Contains(level)
                ? throw new InvalidOperationException("discovery boom")
                : Task.FromResult(new LevelDatabases([TestConstants.DatabaseName], IsServerAdmin: false));
    }

    private static SchemaService CreateServiceWithSource(ILevelDatabaseSource source, params AccessLevel[] configuredLevels)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        foreach (AccessLevel level in configuredLevels)
        {
            options.Logins.Get(level)!.IntegratedSecurity = true;
        }

        var factory = new DummyConnectionFactory();
        var catalog = new DatabaseAccessCatalog(source, Options.Create(options), NullLogger<DatabaseAccessCatalog>.Instance);
        return new SchemaService(
            factory, new AccessLevelProvider(catalog), catalog,
            new MetadataProvider(factory, Options.Create(options), NullLogger<MetadataProvider>.Instance),
            new AlwaysAllowPolicyResolver(), Options.Create(options), NullLogger<SchemaService>.Instance);
    }

    [Fact]
    public async Task ListAndSearchDatabases_ShouldCarryTheNoteOfAnIncompleteDiscovery()
    {
        var service = CreateServiceWithSource(new PartialSource(AccessLevel.ReadOnly), AccessLevel.ReadWrite, AccessLevel.ReadOnly);

        var listed = await service.ListDatabasesAsync(TestTargets.ServerAlias, TestContext.Current.CancellationToken);
        var searched = await service.SearchDatabasesAsync(TestTargets.ServerAlias, "Demo", TestContext.Current.CancellationToken);

        Assert.True(listed.IsSuccess);
        Assert.Contains("ReadOnly", listed.Value.Note);
        Assert.True(searched.IsSuccess);
        Assert.Equal(listed.Value.Note, searched.Value.Note);
    }

    [Fact]
    public async Task ListDatabases_ShouldExplainTheEmptyList_WhenNoLoginIsConfigured()
    {
        var service = CreateServiceWithSource(new PartialSource());

        var listed = await service.ListDatabasesAsync(TestTargets.ServerAlias, TestContext.Current.CancellationToken);

        Assert.True(listed.IsSuccess);
        Assert.Empty(listed.Value.Names);
        Assert.Contains("No level login is configured", listed.Value.Note);
    }

    [Fact]
    public async Task GetSchemaAsync_ShouldNameTheFailedDiscovery_InsteadOfTheGenericBlock()
    {
        var service = CreateServiceWithSource(new PartialSource(AccessLevel.ReadWrite), AccessLevel.ReadWrite);

        var result = await service.GetSchemaAsync(TestConstants.QualifiedDatabaseName, "dbo.Orders", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Contains("ReadWrite", result.Error.Message);
        Assert.Contains("discovery", result.Error.Message);
        Assert.DoesNotContain("AccessLevel: None", result.Error.Message);
        Assert.DoesNotContain("boom", result.Error.Message);
    }

    [Fact]
    public async Task SearchObjectsAsync_ShouldReturnSecurityError_WhenDbBlocked()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = ["test/SalesDb"];
        
        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act
        var result = await service.SearchObjectsAsync("test/BlockedDb", "cust", null, null, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
    }

    [Fact]
    public async Task SearchObjectsAsync_ShouldReturnMarkdownTable_WhenSucceeds()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];
        
        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act
        var result = await service.SearchObjectsAsync(TestConstants.QualifiedDatabaseName, "cust", null, null, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Contains("Customers", result.Value);
        Assert.Contains("USER_TABLE", result.Value);
    }

    [Fact]
    public async Task GetSchemaAsync_ShouldReturnTableSchema_WhenObjectIsTable()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];
        
        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act
        var result = await service.GetSchemaAsync(TestConstants.QualifiedDatabaseName, "dbo.Customers", TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Contains("# Schema for Table/View: `dbo.Customers`", result.Value);
        Assert.Contains("CustomerId", result.Value);
        Assert.Contains("trg_Audit", result.Value);
        Assert.Contains("Discovery Index", result.Value);
    }

    [Fact]
    public async Task GetSchemaAsync_ShouldReturnRoutineSchema_WhenObjectIsProcedure()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];
        
        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act
        var result = await service.GetSchemaAsync(TestConstants.QualifiedDatabaseName, "dbo.GetCustomersProc", TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Contains("# DDL Definition for Stored Procedure/Function: `dbo.GetCustomersProc`", result.Value);
        Assert.Contains("CREATE PROCEDURE GetCustomers", result.Value);
    }

    [Fact]
    public async Task GetSchemaAsync_ShouldIncludeViewDefinition_WhenObjectIsView()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];

        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act
        var result = await service.GetSchemaAsync(TestConstants.QualifiedDatabaseName, "dbo.CustomersView", TestContext.Current.CancellationToken);

        // Assert — views get both the column list (like tables) and their SQL body (like routines).
        Assert.True(result.IsSuccess);
        Assert.Contains("# Schema for Table/View: `dbo.CustomersView`", result.Value);
        Assert.Contains("CustomerId", result.Value);
        Assert.Contains("## View Definition", result.Value);
        Assert.Contains("CREATE PROCEDURE GetCustomers", result.Value);
    }



    [Fact]
    public async Task SearchObjectsAsync_WithNullObjectType_ShouldReturnAllMatchingObjects()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];

        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act — no objectType filter; all types should be returned
        var result = await service.SearchObjectsAsync(TestConstants.QualifiedDatabaseName, "cust", null, null, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Contains("Customers", result.Value);
    }

    [Fact]
    public async Task SearchObjectsAsync_WithObjectTypeFilter_ShouldPassFilterToQuery()
    {
        // Arrange
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];

        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act — pass "USER_TABLE" as objectType; mock DB returns Customers (USER_TABLE),
        // so we verify the call succeeds (SQL filter correctness is tested by the mock SQL).
        var result = await service.SearchObjectsAsync(TestConstants.QualifiedDatabaseName, "cust", null, "USER_TABLE", TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Contains("Customers", result.Value);
    }



    [Fact]
    public async Task GetSchemaAsync_WithMoreThan200Columns_ShouldRenderAllColumns()
    {
        // Arrange — verifies there is no hidden column-count limit anywhere in the
        // rendering pipeline; sys.columns itself has no TOP/limit in its query.
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Databases.ReadWrite = [TestConstants.QualifiedDatabaseName];

        var mockFactory = new DummyConnectionFactory();
        var catalog = TestAccess.Catalog(options);
        var accessLevelProvider = new AccessLevelProvider(catalog);
        var metadataProvider = new MetadataProvider(mockFactory, Options.Create(options), NullLogger<MetadataProvider>.Instance);
        var policyResolver = new AlwaysAllowPolicyResolver();

        var service = new SchemaService(mockFactory, accessLevelProvider, catalog, metadataProvider, policyResolver, Options.Create(options), NullLogger<SchemaService>.Instance);

        // Act — the mock returns 250 columns for any table named "WideTable"
        var result = await service.GetSchemaAsync(TestConstants.QualifiedDatabaseName, "dbo.WideTable", TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Contains("Column1", result.Value);
        Assert.Contains("Column250", result.Value);
    }

}
