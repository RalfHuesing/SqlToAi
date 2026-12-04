using SqlToAi.Configuration;
using SqlToAi.Domain;
using Xunit;

namespace SqlToAi.Tests.Configuration;

public sealed class LevelLoginsTests
{
    private static SqlToAiOptions CreateOptions(Action<SqlToAiOptions>? configure = null, Action<NamedServerOptions>? configureServer = null)
    {
        var options = new SqlToAiOptions();
        var server = new NamedServerOptions { Server = "host" };
        configureServer?.Invoke(server);
        options.Servers["primary"] = server;
        configure?.Invoke(options);
        return options;
    }

    private static EffectiveLogin? Resolve(SqlToAiOptions options, AccessLevel level) =>
        LevelLogins.Resolve(options, "primary", options.Servers["primary"], level);

    [Theory]
    [InlineData(AccessLevel.SchemaOnly)]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    [InlineData(AccessLevel.ReadWrite)]
    public void Resolve_ShouldReturnNothing_WhenNoLoginIsConfigured(AccessLevel level)
    {
        Assert.Null(Resolve(CreateOptions(), level));
    }

    [Fact]
    public void Resolve_ShouldReturnNothing_ForAccessLevelNone()
    {
        var options = CreateOptions(o => o.Logins.ReadWrite.IntegratedSecurity = true);

        Assert.Null(Resolve(options, AccessLevel.None));
    }

    [Fact]
    public void Resolve_ShouldInheritTheGlobalLogin_WhenTheServerEntryIsEmpty()
    {
        var options = CreateOptions(o =>
        {
            o.Logins.ReadOnly.UserId = "global";
            o.Logins.ReadOnly.Password = "secret";
        });

        var login = Resolve(options, AccessLevel.ReadOnly);

        Assert.NotNull(login);
        Assert.Equal("global", login.Login.UserId);
        Assert.Equal("SqlToAi:Logins:ReadOnly", login.SettingsPath);
    }

    [Fact]
    public void Resolve_ShouldPreferAConfiguredServerLogin()
    {
        var options = CreateOptions(
            o => o.Logins.ReadOnly.IntegratedSecurity = true,
            server =>
            {
                server.Logins.ReadOnly.UserId = "server";
                server.Logins.ReadOnly.Password = "secret";
            });

        var login = Resolve(options, AccessLevel.ReadOnly);

        Assert.NotNull(login);
        Assert.Equal("server", login.Login.UserId);
        Assert.False(login.Login.IntegratedSecurity);
        Assert.Equal("SqlToAi:Servers:primary:Logins:ReadOnly", login.SettingsPath);
    }

    [Fact]
    public void Resolve_ShouldReturnNothing_WhenTheServerDisablesAGloballyConfiguredLevel()
    {
        var options = CreateOptions(
            o => o.Logins.ReadWrite.IntegratedSecurity = true,
            server => server.Logins.ReadWrite.Enabled = false);

        Assert.Null(Resolve(options, AccessLevel.ReadWrite));
    }

    [Fact]
    public void Resolve_ShouldReturnNothing_WhenTheGlobalEntryIsDisabled()
    {
        var options = CreateOptions(o =>
        {
            o.Logins.ReadWrite.IntegratedSecurity = true;
            o.Logins.ReadWrite.Enabled = false;
        });

        Assert.Null(Resolve(options, AccessLevel.ReadWrite));
    }

    [Fact]
    public void Resolve_ShouldNotUseTheLoginOfAnotherLevel()
    {
        var options = CreateOptions(o => o.Logins.ReadWrite.IntegratedSecurity = true);

        Assert.NotNull(Resolve(options, AccessLevel.ReadWrite));
        Assert.Null(Resolve(options, AccessLevel.ReadOnly));
        Assert.Null(Resolve(options, AccessLevel.SchemaOnly));
    }

    [Theory]
    [InlineData("", "", false, false)]
    [InlineData("user", "", false, true)]
    [InlineData("", "", true, true)]
    [InlineData("   ", "secret", false, false)]
    public void IsConfigured_ShouldRequireAUserOrIntegratedSecurity(string userId, string password, bool integrated, bool expected)
    {
        var login = new LevelLoginOptions { UserId = userId, Password = password, IntegratedSecurity = integrated };

        Assert.Equal(expected, login.IsConfigured);
        login.Enabled = false;
        Assert.False(login.IsConfigured);
    }

    [Fact]
    public void LevelLoginsOptions_ShouldMapEveryLevelExceptNone()
    {
        var logins = new LevelLoginsOptions();

        foreach (AccessLevel level in LevelLogins.Levels)
        {
            Assert.NotNull(logins.Get(level));
        }

        Assert.Null(logins.Get(AccessLevel.None));
        Assert.Equal(5, LevelLogins.Levels.Distinct().Count());
        Assert.Equal(
            [AccessLevel.SchemaOnly, AccessLevel.ReadOnlyAnonymized, AccessLevel.ReadOnly, AccessLevel.ReadWriteAnonymized, AccessLevel.ReadWrite],
            LevelLogins.Levels);
    }
}
