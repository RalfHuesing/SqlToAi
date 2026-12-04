using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using Microsoft.Extensions.Options;
using Microsoft.Data.SqlClient;

namespace SqlToAi.Tests.Database;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlConnectionFactoryCollectionFixture { public const string Name = "SqlConnectionFactory"; }

[Collection("SqlConnectionFactory")]
public sealed class SqlConnectionFactoryTests
{
    private static readonly DatabaseTargetContext Target = new("primary", "MyDb");

    private static SqlToAiOptions CreateOptions(Action<NamedServerOptions>? configureServer = null)
    {
        var options = new SqlToAiOptions();
        var server = new NamedServerOptions { Server = "localhost" };
        configureServer?.Invoke(server);
        options.Servers["primary"] = server;
        return options;
    }

    private static SqlConnectionFactory CreateFactory(SqlToAiOptions options) => new(Options.Create(options));

    [Fact]
    public void CreateTargetConnection_ShouldThrow_WhenServerIsMissing()
    {
        var options = CreateOptions(server =>
        {
            server.Server = "";
            server.Logins.ReadWrite.IntegratedSecurity = true;
        });

        Assert.Throws<InvalidOperationException>(() => CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadWrite));
    }

    [Fact]
    public void CreateTargetConnection_ShouldThrow_WhenServerAliasNotFound()
    {
        var options = CreateOptions(server => server.Logins.ReadWrite.IntegratedSecurity = true);

        Assert.Throws<InvalidOperationException>(() =>
            CreateFactory(options).CreateTargetConnection(new DatabaseTargetContext("unknown", "MyDb"), AccessLevel.ReadWrite));
    }

    [Fact]
    public void CreateTargetConnection_ShouldUseTheServerLoginOfTheLevel()
    {
        var options = CreateOptions(server =>
        {
            server.Server = "localhost\\MSSQLSERVER";
            server.Logins.ReadWrite.UserId = "test-user";
            server.Logins.ReadWrite.Password = "secret";
        });

        using var connection = CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadWrite);

        Assert.Contains("Data Source=localhost\\MSSQLSERVER", connection.ConnectionString);
        Assert.Contains("Initial Catalog=MyDb", connection.ConnectionString);
        Assert.Contains("User ID=test-user", connection.ConnectionString);
        Assert.Contains("Password=secret", connection.ConnectionString);
        Assert.DoesNotContain("Application Intent=ReadOnly", connection.ConnectionString);
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
        Assert.False(builder.TrustServerCertificate);
    }

    [Fact]
    public void CreateTargetConnection_ShouldUseIntegratedSecurity_WhenEnabled()
    {
        var options = CreateOptions(server => server.Logins.ReadWrite.IntegratedSecurity = true);

        using var connection = CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadWrite);

        Assert.Contains("Integrated Security=True", connection.ConnectionString);
        Assert.Contains("Initial Catalog=MyDb", connection.ConnectionString);
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
        Assert.False(builder.TrustServerCertificate);
    }

    [Fact]
    public void CreateTargetConnection_ShouldAllowExplicitTrustException_WithoutDisablingEncryption()
    {
        var options = CreateOptions(server =>
        {
            server.Logins.ReadWrite.IntegratedSecurity = true;
            server.TrustServerCertificate = true;
        });

        using var connection = CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadWrite);

        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
        Assert.True(builder.TrustServerCertificate);
    }

    [Fact]
    public void CreateTargetConnection_ShouldUseConfiguredConnectTimeout()
    {
        var options = CreateOptions(server =>
        {
            server.Logins.ReadWrite.IntegratedSecurity = true;
            server.ConnectTimeoutSeconds = 7;
        });

        using var connection = CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadWrite);

        Assert.Contains("Connect Timeout=7", connection.ConnectionString);
    }

    [Fact]
    public void CreateTargetConnection_ShouldThrow_WhenCredentialsAreIncomplete()
    {
        var options = CreateOptions(server =>
        {
            server.Logins.ReadWrite.UserId = "test-user";
            server.Logins.ReadWrite.Password = "";
        });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadWrite));

        Assert.Contains("SqlToAi:Servers:primary:Logins:ReadWrite", exception.Message);
    }

    [Theory]
    [InlineData(AccessLevel.SchemaOnly, "schema-user")]
    [InlineData(AccessLevel.ReadOnlyAnonymized, "anon-user")]
    [InlineData(AccessLevel.ReadOnly, "ro-user")]
    [InlineData(AccessLevel.ReadWriteAnonymized, "rwa-user")]
    [InlineData(AccessLevel.ReadWrite, "rw-user")]
    public void CreateTargetConnection_ShouldUseExactlyTheLoginOfTheRequestedLevel(AccessLevel level, string expectedUser)
    {
        var options = CreateOptions(server =>
        {
            server.Logins.SchemaOnly.UserId = "schema-user";
            server.Logins.SchemaOnly.Password = "p";
            server.Logins.ReadOnlyAnonymized.UserId = "anon-user";
            server.Logins.ReadOnlyAnonymized.Password = "p";
            server.Logins.ReadOnly.UserId = "ro-user";
            server.Logins.ReadOnly.Password = "p";
            server.Logins.ReadWriteAnonymized.UserId = "rwa-user";
            server.Logins.ReadWriteAnonymized.Password = "p";
            server.Logins.ReadWrite.UserId = "rw-user";
            server.Logins.ReadWrite.Password = "p";
        });

        using var connection = CreateFactory(options).CreateTargetConnection(Target, level);

        Assert.Equal(expectedUser, new SqlConnectionStringBuilder(connection.ConnectionString).UserID);
    }

    [Fact]
    public void CreateTargetConnection_ShouldNeverFallBackToAnotherLevelsLogin()
    {
        var options = CreateOptions(server => server.Logins.ReadWrite.IntegratedSecurity = true);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadOnly));

        Assert.Contains("ReadOnly", exception.Message);
        Assert.Contains("SqlToAi:Servers:primary:Logins:ReadOnly", exception.Message);
        Assert.Contains("SqlToAi:Logins:ReadOnly", exception.Message);
    }

    [Fact]
    public void CreateTargetConnection_ShouldNeverConnectWithAccessLevelNone()
    {
        var options = CreateOptions(server => server.Logins.ReadWrite.IntegratedSecurity = true);
        options.Logins.ReadOnly.IntegratedSecurity = true;

        Assert.Throws<InvalidOperationException>(() => CreateFactory(options).CreateTargetConnection(Target, AccessLevel.None));
    }

    [Fact]
    public void CreateTargetConnection_ShouldInheritTheGlobalLogin_WhenTheServerEntryIsEmpty()
    {
        var options = CreateOptions();
        options.Logins.ReadOnly.UserId = "global-user";
        options.Logins.ReadOnly.Password = "global-secret";

        using var connection = CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadOnly);

        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal("global-user", builder.UserID);
        Assert.Equal("global-secret", builder.Password);
    }

    [Fact]
    public void CreateTargetConnection_ShouldPreferTheServerLoginOverTheGlobalOne()
    {
        var options = CreateOptions(server =>
        {
            server.Logins.ReadOnly.UserId = "server-user";
            server.Logins.ReadOnly.Password = "server-secret";
        });
        options.Logins.ReadOnly.UserId = "global-user";
        options.Logins.ReadOnly.Password = "global-secret";

        using var connection = CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadOnly);

        Assert.Equal("server-user", new SqlConnectionStringBuilder(connection.ConnectionString).UserID);
    }

    [Fact]
    public void CreateTargetConnection_ShouldThrow_WhenTheServerDisablesTheGlobalLogin()
    {
        var options = CreateOptions(server => server.Logins.ReadOnly.Enabled = false);
        options.Logins.ReadOnly.UserId = "global-user";
        options.Logins.ReadOnly.Password = "global-secret";

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CreateFactory(options).CreateTargetConnection(Target, AccessLevel.ReadOnly));

        Assert.DoesNotContain("global-secret", exception.ToString());
    }

    [Fact]
    public void CreateCatalogConnection_WithServerAlias_OmitInitialCatalog()
    {
        var options = CreateOptions(server => server.Logins.ReadOnly.IntegratedSecurity = true);

        var result = CreateFactory(options).CreateCatalogConnection("primary", AccessLevel.ReadOnly);

        Assert.True(result.IsSuccess);
        using var connection = result.Value;
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Empty(builder.InitialCatalog);
        Assert.Equal("localhost", builder.DataSource);
    }

    [Fact]
    public void CreateCatalogConnection_ShouldReturnAnErrorInsteadOfThrowing_WhenTheLevelHasNoLogin()
    {
        var options = CreateOptions(server => server.Logins.ReadWrite.IntegratedSecurity = true);

        var result = CreateFactory(options).CreateCatalogConnection("primary", AccessLevel.SchemaOnly);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, result.Error.Code);
    }
}
