using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Tests.Mcp;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Domain;

public sealed class CacheRefreshServiceTests
{
    private static IOptions<SqlToAiOptions> BuildOptions() =>
        Options.Create(new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias, TestTargets.AlternateServerAlias));

    [Fact]
    public void Refresh_WithoutServer_InvalidatesEveryCacheForAllServers()
    {
        var first = new CountingCache(2);
        var second = new CountingCache(3);
        var service = new CacheRefreshService([first, second], BuildOptions());

        Result<CacheRefreshResult> result = service.Refresh(null);

        Assert.True(result.IsSuccess);
        Assert.Null(result.Value.Server);
        Assert.Equal(5, result.Value.ClearedEntries);
        Assert.Equal([null], first.Servers);
        Assert.Equal([null], second.Servers);
    }

    [Fact]
    public void Refresh_WithAlias_PassesCanonicalAliasToEveryCache()
    {
        var first = new CountingCache();
        var second = new CountingCache();
        var service = new CacheRefreshService([first, second], BuildOptions());

        Result<CacheRefreshResult> result = service.Refresh("TEST");

        Assert.True(result.IsSuccess);
        Assert.Equal(TestTargets.ServerAlias, result.Value.Server);
        Assert.Equal(2, result.Value.ClearedEntries);
        Assert.Equal([TestTargets.ServerAlias], first.Servers);
        Assert.Equal([TestTargets.ServerAlias], second.Servers);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad alias!")]
    public void Refresh_InvalidOrUnknownAlias_FailsWithInvalidParametersAndInvalidatesNothing(string server)
    {
        var cache = new CountingCache();
        var service = new CacheRefreshService([cache], BuildOptions());

        Result<CacheRefreshResult> result = service.Refresh(server);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
        Assert.Equal(0, cache.InvalidateCalls);
    }

    [Fact]
    public void Refresh_WithoutRegisteredCaches_ReturnsZero()
    {
        var service = new CacheRefreshService([], BuildOptions());

        Result<CacheRefreshResult> result = service.Refresh(null);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.Value.ClearedEntries);
    }
}
