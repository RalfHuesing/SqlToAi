using SqlToAi.Domain;
using Xunit;

namespace SqlToAi.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(SqlServerCollectionFixture.Name)]
public sealed class AccessLevelProviderIntegrationTests
{
    private readonly SqlServerFixture _fx;
    private readonly string _server;
    private readonly string _db;

    public AccessLevelProviderIntegrationTests(SqlServerFixture fx)
    {
        _fx = fx;
        _server = TestTargets.ServerAlias;
        _db = TestConstants.DatabaseName;
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldReturnTheLevelOfTheLoginThatReachesTheDatabase()
    {
        var result = await _fx.AccessLevelProvider.GetTargetAccessLevelAsync(new DatabaseTargetContext(_server, _db), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Equal(AccessLevel.ReadWrite, result.Value);
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldReturnNone_ForUnknownDatabase()
    {
        var result = await _fx.AccessLevelProvider.GetTargetAccessLevelAsync(new DatabaseTargetContext(_server, "UnknownDatabase999"), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Equal(AccessLevel.None, result.Value);
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldReturnNone_ForEmptyDatabaseName()
    {
        var result = await _fx.AccessLevelProvider.GetTargetAccessLevelAsync(new DatabaseTargetContext(_server, ""), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Equal(AccessLevel.None, result.Value);
    }

    [Fact]
    public async Task ListDatabasesAsync_ShouldContainTheDemoDatabaseAndNoSystemDatabases()
    {
        var result = await _fx.Catalog.ListDatabasesAsync(_server, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.Contains(_db, result.Value.Names, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("master", result.Value.Names, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("tempdb", result.Value.Names, StringComparer.OrdinalIgnoreCase);
    }
}
