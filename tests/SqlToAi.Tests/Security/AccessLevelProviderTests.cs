using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;
using Xunit;

namespace SqlToAi.Tests.Security;

public sealed class AccessLevelProviderTests
{
    private static readonly DatabaseTargetContext Target = new("primary", "DemoDB");

    private static async Task<AccessLevel> LevelAsync(SqlToAiOptions options, DatabaseTargetContext target)
    {
        var result = await TestAccess.Provider(options).GetTargetAccessLevelAsync(target, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        return result.Value;
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldReturnNone_WhenServerNotConfigured()
    {
        Assert.Equal(AccessLevel.None, await LevelAsync(new SqlToAiOptions(), Target));
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldReturnNone_WhenTargetIsNotDiscoveredForAnyLevel()
    {
        var options = new SqlToAiOptions().WithNamedServers("primary");
        options.Databases.ReadWrite = ["primary/AllowedDB"];

        Assert.Equal(AccessLevel.None, await LevelAsync(options, new DatabaseTargetContext("primary", "UnknownDB")));
    }

    [Theory]
    [InlineData("ReadWrite", "DemoDB", AccessLevel.ReadWrite)]
    [InlineData("ReadWriteAnonymized", "WritableMaskedDB", AccessLevel.ReadWriteAnonymized)]
    [InlineData("ReadOnly", "ArchiveDB", AccessLevel.ReadOnly)]
    [InlineData("ReadOnlyAnonymized", "CustomerDB", AccessLevel.ReadOnlyAnonymized)]
    [InlineData("SchemaOnly", "SystemDB", AccessLevel.SchemaOnly)]
    public async Task GetTargetAccessLevelAsync_ShouldReturnCorrectLevel_WhenDiscoveredForOneLevel(
        string levelName, string dbName, AccessLevel expectedLevel)
    {
        var options = new SqlToAiOptions().WithNamedServers("primary");
        options.Databases.For(Enum.Parse<AccessLevel>(levelName)).Add($"primary/{dbName}");

        Assert.Equal(expectedLevel,
            await LevelAsync(options, new DatabaseTargetContext("primary", dbName.ToLowerInvariant())));
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldResolveConflictsUsingMostRestrictiveLevel()
    {
        var options = new SqlToAiOptions().WithNamedServers("primary");
        foreach (AccessLevel level in LevelLogins.Levels)
        {
            options.Databases.For(level).Add("primary/ConflictedDB");
        }

        Assert.Equal(AccessLevel.SchemaOnly, await LevelAsync(options, new DatabaseTargetContext("primary", "ConflictedDB")));
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly, AccessLevel.ReadOnlyAnonymized)]
    [InlineData(AccessLevel.ReadOnlyAnonymized, AccessLevel.ReadOnlyAnonymized)]
    [InlineData(AccessLevel.ReadWrite, AccessLevel.ReadWriteAnonymized)]
    [InlineData(AccessLevel.SchemaOnly, AccessLevel.SchemaOnly)]
    public async Task GetTargetAccessLevelAsync_ReadWriteAnonymizedOverlapKeepsMoreRestrictiveGrant(
        AccessLevel overlappingLevel, AccessLevel expectedLevel)
    {
        var options = new SqlToAiOptions().WithNamedServers("primary");
        const string qualified = "primary/SharedDB";
        options.Databases.ReadWriteAnonymized = [qualified];
        options.Databases.For(overlappingLevel).Add(qualified);

        Assert.Equal(expectedLevel, await LevelAsync(options, new DatabaseTargetContext("primary", "SharedDB")));
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldPreferReadOnlyOverReadWrite_WhenInBothLists()
    {
        var options = new SqlToAiOptions().WithNamedServers("primary");
        options.Databases.ReadWrite = ["primary/SharedDB"];
        options.Databases.ReadOnly = ["primary/SharedDB"];

        Assert.Equal(AccessLevel.ReadOnly, await LevelAsync(options, new DatabaseTargetContext("primary", "SharedDB")));
    }

    [Fact]
    public async Task GetTargetAccessLevelAsync_ShouldReturnTheCatalogError_WhenDiscoveryFailed()
    {
        var error = SqlToAiError.InfrastructureError("discovery failed");
        var provider = new AccessLevelProvider(new FailingCatalog(error));

        var result = await provider.GetTargetAccessLevelAsync(Target, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(error, result.Error);
    }

    private sealed class FailingCatalog(SqlToAiError error) : IDatabaseAccessCatalog
    {
        public Task<Result<TargetAccess>> GetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default) =>
            Task.FromResult<Result<TargetAccess>>(error);

        public Task<Result<IReadOnlyList<string>>> ListDatabasesAsync(string serverAlias, CancellationToken cancellationToken = default) =>
            Task.FromResult<Result<IReadOnlyList<string>>>(error);
    }
}
