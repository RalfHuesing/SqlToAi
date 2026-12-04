using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;
using Xunit;

namespace SqlToAi.Tests.Security;

public sealed class DatabaseExclusionTests
{
    private static async Task<bool> IsAllowedAsync(SqlToAiOptions options, string alias, string database)
    {
        var result = await TestAccess.Provider(options).GetTargetAccessLevelAsync(
            new DatabaseTargetContext(alias, database), TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        return result.Value != AccessLevel.None;
    }

    [Fact]
    public async Task Access_ShouldFollowTheDiscoveredLevels()
    {
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions { Server = "localhost" };
        options.Databases.ReadWrite = ["primary/DemoDB"];
        options.Databases.ReadOnly = ["primary/ReportingDB"];

        Assert.True(await IsAllowedAsync(options, "primary", "DemoDB"));
        Assert.True(await IsAllowedAsync(options, "primary", "ReportingDB"));
        Assert.False(await IsAllowedAsync(options, "primary", "UnknownDB"));
        Assert.False(await IsAllowedAsync(options, "other", "DemoDB"));
    }

    [Fact]
    public async Task Access_ShouldBeDenied_WhenTheTargetIsExcluded()
    {
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions
        {
            Server = "localhost",
            ExcludedDatabases = ["HR_Payroll", "master*"]
        };
        options.Databases.ReadWrite = ["primary/DemoDB", "primary/HR_Payroll"];

        Assert.True(await IsAllowedAsync(options, "primary", "DemoDB"));
        Assert.False(await IsAllowedAsync(options, "primary", "HR_Payroll"));
    }

    [Fact]
    public async Task Access_ShouldKeepReadWriteAnonymizedDenied_WhenTheServerExcludesTheTarget()
    {
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions
        {
            Server = "localhost",
            ExcludedDatabases = ["Private*"]
        };
        options.Databases.ReadWriteAnonymized = ["primary/PrivateReporting", "primary/PublicReporting"];

        Assert.False(await IsAllowedAsync(options, "primary", "PrivateReporting"));
        Assert.True(await IsAllowedAsync(options, "primary", "PublicReporting"));
        Assert.False(await IsAllowedAsync(options, "primary", "Unlisted"));
    }

    [Fact]
    public async Task Access_ShouldFailClosed_WhenAnExclusionPatternTimesOut()
    {
        // Many wildcards against a name that cannot match make the pattern evaluation time out.
        string database = new string('a', 60) + "c";
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions
        {
            Server = "localhost",
            ExcludedDatabases = ["*a*a*a*a*a*a*a*a*a*a*a*a*b"]
        };
        options.Databases.ReadWrite = [$"primary/{database}", "primary/Other"];

        Assert.False(await IsAllowedAsync(options, "primary", database));
        var listed = await TestAccess.Catalog(options).ListDatabasesAsync("primary", TestContext.Current.CancellationToken);
        Assert.DoesNotContain(database, listed.Value.Names);
    }

    [Fact]
    public async Task Access_ShouldMatchExclusionsOfADatabaseNameWithLineBreaks()
    {
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions { Server = "localhost", ExcludedDatabases = ["Private*"] };
        options.Databases.ReadWrite = ["primary/Private\nDb"];

        Assert.False(await IsAllowedAsync(options, "primary", "Private\nDb"));
    }

    [Theory]
    [InlineData("master")]
    [InlineData("model")]
    [InlineData("MSDB")]
    [InlineData("tempdb")]
    public async Task Access_ShouldDenySystemDatabases_ByDefault(string database)
    {
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions { Server = "localhost" };
        options.Databases.ReadWrite = [$"primary/{database}"];

        Assert.False(await IsAllowedAsync(options, "primary", database));
    }

    [Theory]
    [InlineData("Demo_A", "Demo_?", true)]
    [InlineData("Demo_App", "Demo_??", false)]
    [InlineData("MyServer.1", "MyServer.1", true)]
    [InlineData("MyServer.", "MyServer?", true)]
    [InlineData("MyServer.1", "MyServer.1*", true)]
    [InlineData("MyServerX1", "MyServer.1", false)]
    [InlineData("demo_a", "DEMO_?", true)]
    [InlineData("Demo_App", "Demo_App?", false)]
    [InlineData("Demo_App", "Demo_App*", true)]
    public void MatchesPattern_ShouldEvaluateGlobWildcardsCaseInsensitively(string text, string pattern, bool expected)
    {
        Assert.Equal(expected, GlobMatcher.IsMatch(text, pattern, matchOnTimeout: true));
    }

    [Theory]
    [InlineData("", "Demo_*")]
    [InlineData("Demo_App", "")]
    [InlineData("", "")]
    public void MatchesPattern_ShouldReturnFalse_OnEmptyInput(string text, string pattern)
    {
        Assert.False(GlobMatcher.IsMatch(text, pattern, matchOnTimeout: true));
    }
}
