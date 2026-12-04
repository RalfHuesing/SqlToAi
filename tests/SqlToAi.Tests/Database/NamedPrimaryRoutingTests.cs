using System.Security.Authentication;
using Microsoft.Data.SqlClient;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;
using Options = Microsoft.Extensions.Options.Options;

namespace SqlToAi.Tests.Database;

public sealed class NamedPrimaryRoutingTests
{
    private static SqlToAiOptions CreateOptions()
    {
        var test = new NamedServerOptions
        {
            Server = "test-endpoint.invalid",
            ConnectTimeoutSeconds = 7,
            ExcludedDatabases = ["private*", "*/secret"]
        };
        test.Logins.ReadWrite.IntegratedSecurity = true;
        var prod = new NamedServerOptions
        {
            Server = "prod-endpoint.invalid",
            TrustServerCertificate = true,
            ConnectTimeoutSeconds = 19
        };
        prod.Logins.ReadOnly.UserId = "synthetic-user";
        prod.Logins.ReadOnly.Password = "synthetic-password";

        var options = new SqlToAiOptions
        {
            Servers = new(StringComparer.Ordinal) { ["TEST"] = test, ["prod"] = prod }
        };
        options.Databases.ReadWrite = ["TEST/AppDb", "test/App/Db", "test/ 数据 /Db ", "test/ ", "test/privateDb", "prod/privateDb"];
        options.Databases.ReadOnly = ["prod/AppDb"];
        return options;
    }

    private static async Task<AccessLevel> LevelAsync(SqlToAiOptions options, DatabaseTargetContext target) =>
        (await TestAccess.Provider(options).GetTargetAccessLevelAsync(target, TestContext.Current.CancellationToken)).Value;

    private static QuerySafetyValidator CreateValidator(SqlToAiOptions options) =>
        new(TestAccess.Provider(options), new ReadOnlyGuard());

    [Fact]
    public async Task SameNameTargets_KeepIndependentPolicyAndConnectionsInParallel()
    {
        var options = CreateOptions();
        var resolver = new DatabaseTargetResolver(options);
        var factory = new SqlConnectionFactory(Options.Create(options));
        var access = TestAccess.Provider(options);
        IQuerySafetyValidator validator = new QuerySafetyValidator(access, new ReadOnlyGuard());
        var originalServers = options.Servers.ToArray();
        var originalGrants = options.Databases.ReadWrite.ToArray();

        await Task.WhenAll(Enumerable.Range(0, 200).Select(index => Task.Run(async () =>
        {
            bool test = index % 2 == 0;
            var target = resolver.Resolve(test ? "TEST/AppDb" : "PROD/appdb").Value;
            var level = (await access.GetTargetAccessLevelAsync(target, TestContext.Current.CancellationToken)).Value;
            Assert.Equal(test ? AccessLevel.ReadWrite : AccessLevel.ReadOnly, level);
            var safety = await validator.ValidateTargetQuerySafetyAsync(target, "SELECT 1",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(safety.IsSuccess);
            Assert.Same(target, safety.Value.Target);
            Assert.Equal(test, safety.Value.IsWriteAllowed);

            await using var connection = factory.CreateTargetConnection(target, level);
            var connectionString = new SqlConnectionStringBuilder(connection.ConnectionString);
            Assert.Equal(test ? "test-endpoint.invalid" : "prod-endpoint.invalid", connectionString.DataSource);
            Assert.Equal(target.DatabaseName, connectionString.InitialCatalog);
            Assert.Equal(test, connectionString.IntegratedSecurity);
            Assert.Equal(test ? "" : "synthetic-user", connectionString.UserID);
            Assert.Equal(test ? "" : "synthetic-password", connectionString.Password);
            Assert.Equal(!test, connectionString.TrustServerCertificate);
            Assert.Equal(test ? 7 : 19, connectionString.ConnectTimeout);
            Assert.Equal(SqlConnectionEncryptOption.Mandatory, connectionString.Encrypt);
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(originalServers, options.Servers.ToArray());
        Assert.Equal(originalGrants, options.Databases.ReadWrite);
        Assert.Equal("test-endpoint.invalid", options.Servers["TEST"].Server);
        Assert.True(options.Servers["TEST"].Logins.ReadWrite.IntegratedSecurity);
        Assert.False(options.Servers["TEST"].TrustServerCertificate);
        Assert.Equal(7, options.Servers["TEST"].ConnectTimeoutSeconds);
        Assert.Equal("prod-endpoint.invalid", options.Servers["prod"].Server);
        Assert.Equal("synthetic-password", options.Servers["prod"].Logins.ReadOnly.Password);
    }

    [Theory]
    [InlineData("test/App/Db", "App/Db")]
    [InlineData("TEST/ 数据 /Db ", " 数据 /Db ")]
    [InlineData("test/ ", " ")]
    public async Task RawDatabaseCharacters_SurvivePolicyAndSqlClient(string input, string rawDatabase)
    {
        var options = CreateOptions();
        var target = new DatabaseTargetResolver(options).Resolve(input).Value;
        AccessLevel level = await LevelAsync(options, target);
        Assert.Equal(AccessLevel.ReadWrite, level);
        await using var connection = new SqlConnectionFactory(Options.Create(options)).CreateTargetConnection(target, level);
        Assert.Equal(rawDatabase, new SqlConnectionStringBuilder(connection.ConnectionString).InitialCatalog);
    }

    [Theory]
    [InlineData("SchemaOnly", AccessLevel.SchemaOnly)]
    [InlineData("ReadOnlyAnonymized", AccessLevel.ReadOnlyAnonymized)]
    [InlineData("ReadOnly", AccessLevel.ReadOnly)]
    public async Task OverlappingQualifiedGrants_ChooseRestrictiveLevel(string restrictiveList, AccessLevel expected)
    {
        var options = CreateOptions();
        switch (restrictiveList)
        {
            case "SchemaOnly": options.Databases.SchemaOnly.Add("TeSt/aPPdB"); goto case "ReadOnlyAnonymized";
            case "ReadOnlyAnonymized": options.Databases.ReadOnlyAnonymized.Add("test/AppDb"); goto case "ReadOnly";
            case "ReadOnly": options.Databases.ReadOnly.Add("TEST/APPDB"); break;
        }
        var resolver = new DatabaseTargetResolver(options);
        Assert.Equal(expected, await LevelAsync(options, resolver.Resolve("test/AppDb").Value));
        Assert.Equal(AccessLevel.ReadOnly, await LevelAsync(options, resolver.Resolve("prod/AppDb").Value));
    }

    [Theory]
    [InlineData("test/privateDb")]
    [InlineData("test/area/secret")]
    [InlineData("test/Denied")]
    [InlineData("prod/App/Db")]
    [InlineData("test/数据 /Db")]
    public async Task DeniedOrLocallyExcludedTarget_FailsBeforeConnection(string input)
    {
        var options = CreateOptions();
        options.Databases.ReadWrite.Add("test/area/secret");
        var target = new DatabaseTargetResolver(options).Resolve(input).Value;
        Assert.Equal(AccessLevel.None, await LevelAsync(options, target));
        var safety = await CreateValidator(options)
            .ValidateTargetQuerySafetyAsync(target, "SELECT 1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, safety.Error.Code);
        // The level lookup has only options and target dependencies: no connection can be opened.
        // The exclusion is per server: the same database name stays reachable on the other owner.
        var otherOwner = new DatabaseTargetResolver(options).Resolve("prod/privateDb").Value;
        Assert.NotEqual(AccessLevel.None, await LevelAsync(options, otherOwner));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AppDb")]
    [InlineData("test/")]
    [InlineData("bad.alias/AppDb")]
    [InlineData("unknown/AppDb")]
    public void InvalidTarget_FailsResolutionBeforeRouting(string? input)
    {
        var result = new DatabaseTargetResolver(CreateOptions()).Resolve(input);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
    }

    [Fact]
    public async Task NewEndpointAndUnqualifiedGrants_NeverGrantAccess()
    {
        var options = CreateOptions();
        var other = new NamedServerOptions { Server = "test-endpoint.invalid" };
        other.Logins.ReadWrite.IntegratedSecurity = true;
        options.Servers.Add("other", other);
        options.Databases.ReadWrite.Add("AppDb");
        var target = new DatabaseTargetResolver(options).Resolve("other/AppDb").Value;
        Assert.Equal(AccessLevel.None, await LevelAsync(options, target));
    }

    [Theory]
    [InlineData("SELECT 1", false, false, true, null)]
    [InlineData("DELETE FROM dbo.T", false, false, true, null)]
    [InlineData("USE OtherDb; SELECT 1", false, false, false, "SQL-AI-0104")]
    [InlineData("SELECT 1; SELECT 2", false, false, false, "SQL-AI-0101")]
    [InlineData("SELECT 1; SELECT 2", true, false, true, null)]
    [InlineData("SELECT 1", false, true, true, null)]
    public async Task TargetPipeline_PreservesQueryGuards(string query, bool batch, bool schemaOnly,
        bool succeeds, string? code)
    {
        var options = CreateOptions();
        if (schemaOnly) options.Databases.SchemaOnly.Add("test/AppDb");
        var target = new DatabaseTargetResolver(options).Resolve("test/AppDb").Value;
        var validator = CreateValidator(options);
        var result = batch
            ? await validator.ValidateTargetBatchSafetyAsync(target, query, TestContext.Current.CancellationToken)
            : await validator.ValidateTargetQuerySafetyAsync(target, query, allowSchemaOnly: schemaOnly,
                cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(succeeds, result.IsSuccess);
        if (succeeds) Assert.Same(target, result.Value.Target);
        else Assert.Equal(code, result.Error.Code);
    }

    [Theory]
    [InlineData("SELECT 1", "SQL-AI-0107")]
    [InlineData("DELETE FROM dbo.T", "SQL-AI-0107")]
    public async Task SchemaOnlyTarget_BlocksDataAndMutations(string query, string code)
    {
        var options = CreateOptions();
        options.Databases.SchemaOnly.Add("test/AppDb");
        var target = new DatabaseTargetResolver(options).Resolve("test/AppDb").Value;
        var validator = CreateValidator(options);
        Assert.Equal(code, (await validator.ValidateTargetQuerySafetyAsync(target, query,
            cancellationToken: TestContext.Current.CancellationToken)).Error.Code);
        if (query.StartsWith("DELETE", StringComparison.Ordinal))
        {
            Assert.Equal(code, (await validator.ValidateTargetQuerySafetyAsync(target, query, allowSchemaOnly: true,
                cancellationToken: TestContext.Current.CancellationToken)).Error.Code);
        }
    }

    [Fact]
    public void CatalogConnection_RequiresSelectedAliasAndNeverCreatesDatabaseTarget()
    {
        var options = CreateOptions();
        var factory = new SqlConnectionFactory(Options.Create(options));
        var result = factory.CreateCatalogConnection("PROD", AccessLevel.ReadOnly);
        Assert.True(result.IsSuccess);
        using var connection = result.Value;
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal("prod-endpoint.invalid", builder.DataSource);
        Assert.Equal("", builder.InitialCatalog);
        Assert.Equal("synthetic-user", builder.UserID);
        Assert.True(builder.TrustServerCertificate);
        Assert.Equal(19, builder.ConnectTimeout);
        Assert.True(new DatabaseTargetResolver(options).Resolve("PROD").IsFailure);
    }

    [Fact]
    public void CatalogConnection_UsesTheLoginOfTheRequestedLevelOnly()
    {
        var options = CreateOptions();
        var factory = new SqlConnectionFactory(Options.Create(options));

        // prod has a ReadOnly login but none for ReadWrite: there is no fallback to the other level.
        var missing = factory.CreateCatalogConnection("prod", AccessLevel.ReadWrite);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, missing.Error.Code);
        Assert.Contains("ReadWrite", missing.Error.Message);
        Assert.DoesNotContain("synthetic-password", missing.Error.Message);

        var none = factory.CreateCatalogConnection("prod", AccessLevel.None);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, none.Error.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("test/AppDb")]
    [InlineData("bad.alias")]
    public void InvalidCatalogAlias_ReturnsInvalidParameters(string? alias)
    {
        var result = new SqlConnectionFactory(Options.Create(CreateOptions())).CreateCatalogConnection(alias, AccessLevel.ReadWrite);
        Assert.Equal(SqlToAiError.InvalidParametersCode, result.Error.Code);
    }

    [Fact]
    public async Task ContextFromUnknownOwner_CannotFallBackToAnotherEndpoint()
    {
        var target = new DatabaseTargetResolver(new SqlToAiOptions
        {
            Servers = new() { ["other"] = new() }
        }).Resolve("other/AppDb").Value;
        var options = CreateOptions();
        Assert.Equal(AccessLevel.None, await LevelAsync(options, target));
        Assert.Throws<InvalidOperationException>(() =>
            new SqlConnectionFactory(Options.Create(options)).CreateTargetConnection(target, AccessLevel.ReadWrite));
    }

    [Theory]
    [InlineData("server")]
    [InlineData("user")]
    [InlineData("password")]
    public void MissingNamedSettings_CannotFallBackOrExposeCredentials(string missing)
    {
        var options = CreateOptions();
        switch (missing)
        {
            case "server": options.Servers["prod"].Server = ""; break;
            case "user": options.Servers["prod"].Logins.ReadOnly.UserId = ""; break;
            case "password": options.Servers["prod"].Logins.ReadOnly.Password = ""; break;
        }
        var factory = new SqlConnectionFactory(Options.Create(options));
        var target = new DatabaseTargetResolver(options).Resolve("prod/AppDb").Value;
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateTargetConnection(target, AccessLevel.ReadOnly));
        Assert.Contains("SqlToAi:Servers:prod", exception.Message);
        Assert.DoesNotContain("synthetic-password", exception.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyTarget_BlocksMutatingQueriesAndBatches(bool batch)
    {
        var options = CreateOptions();
        var target = new DatabaseTargetResolver(options).Resolve("prod/AppDb").Value;
        var validator = CreateValidator(options);
        var result = batch
            ? await validator.ValidateTargetBatchSafetyAsync(target, "SELECT 1; DELETE FROM dbo.T", TestContext.Current.CancellationToken)
            : await validator.ValidateTargetQuerySafetyAsync(target, "DELETE FROM dbo.T",
                cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(SqlToAiError.WriteOperationBlockedCode, result.Error.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrimaryOpenErrors_IdentifyOwnerAndDiscardRawException(bool catalog)
    {
        const string secret = "Server=secret-host;User ID=secret-user;Password=secret-password;";
        Exception[] failures =
        [
            new AuthenticationException(secret, new InvalidOperationException(secret)),
            new TimeoutException(secret, new AuthenticationException(secret)),
            SqlExceptionFactory.Create(-2, "Timeout during TLS handshake. " + secret),
            new InvalidOperationException(secret)
        ];
        var target = new DatabaseTargetResolver(CreateOptions()).Resolve("PROD/AppDb").Value;
        foreach (var failure in failures)
        {
            using var connection = new FakeDbConnection(_ => throw new InvalidOperationException("No commands expected"),
                new FakeDbConnectionOptions(OpenFailure: failure));
            var exception = await Assert.ThrowsAsync<PrimaryConnectionException>(() => catalog
                ? PrimaryConnection.OpenCatalogAsync(connection, "PROD", AccessLevel.ReadOnly, TestContext.Current.CancellationToken)
                : PrimaryConnection.OpenTargetAsync(connection, target, AccessLevel.ReadOnly, TestContext.Current.CancellationToken));
            Assert.Equal(failure is TimeoutException || SqlToAiErrorMapper.IsTimeoutException(failure)
                ? SqlToAiError.TimeoutCode : SqlToAiError.InfrastructureErrorCode, exception.Error.Code);
            Assert.Contains("SqlToAi:Servers:prod", exception.Message);
            Assert.DoesNotContain("test", exception.Message);
            Assert.DoesNotContain("secret", exception.ToString());
            Assert.Null(exception.InnerException);
            Assert.Empty(exception.Data.Keys);
            Assert.Equal(exception.Error, SqlToAiErrorMapper.MapException(exception));
            Assert.Equal(failure is AuthenticationException, exception.IsTlsFailure);
            Assert.Equal(1, connection.OpenCount);
        }
    }

    [Fact]
    public async Task PrimaryOpenCancellation_PropagatesUnchanged()
    {
        var cancellation = new OperationCanceledException();
        using var connection = new FakeDbConnection(_ => throw new InvalidOperationException(),
            new FakeDbConnectionOptions(OpenFailure: cancellation));
        var target = new DatabaseTargetResolver(CreateOptions()).Resolve("test/AppDb").Value;
        Assert.Same(cancellation, await Assert.ThrowsAsync<OperationCanceledException>(() =>
            PrimaryConnection.OpenTargetAsync(connection, target, AccessLevel.ReadWrite, TestContext.Current.CancellationToken)));
    }
}
