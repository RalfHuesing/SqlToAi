using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class QueryValidationServiceTests
{
    [Theory]
    [InlineData("SET NOEXEC OFF; THROW 51000, 'fictional-validation-executed', 1;")]
    [InlineData("SET NOEXEC ON; SELECT 1;")]
    [InlineData("BEGIN IF 1 = 0 SET NOEXEC OFF; END;")]
    [InlineData("SET PARSEONLY OFF; SELECT 1;")]
    [InlineData("SET PARSEONLY ON; SELECT 1;")]
    [InlineData("SET FMTONLY OFF; SELECT 1;")]
    [InlineData("SET FMTONLY ON; SELECT 1;")]
    [InlineData("SET NOCOUNT, NOEXEC OFF; SELECT 1;")]
    public async Task ValidateQueryAsync_RejectsExecutionControlBeforeOpeningConnection(string sql)
    {
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(factory: factory, accessLevel: AccessLevel.ReadWrite);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, sql, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, result.Error.Code);
        Assert.Null(factory.LastConnection);
    }

    [Theory]
    [InlineData("SELECT N'SET NOEXEC OFF; COMMIT' AS [NOEXEC]; -- SET NOEXEC OFF")]
    [InlineData("SET NOCOUNT ON; SELECT 1;")]
    [InlineData("DECLARE @n int = 1; SELECT @n;")]
    [InlineData("UPDATE dbo.FictionalTable SET Value = 1;")]
    public async Task ValidateQueryAsync_AllowsNormalSqlAndControlTextInLiterals(string sql)
    {
        var factory = new ValidationMockConnectionFactory();
        var result = await BuildService(factory: factory, accessLevel: AccessLevel.ReadWrite)
            .ValidateQueryAsync(TestConstants.QualifiedDatabaseName, sql, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : string.Empty);
        Assert.NotNull(factory.LastConnection);
        Assert.Equal(1, factory.LastConnection.LastTransaction?.RollbackCount);
    }

    [Fact]
    public async Task ValidateQueryAsync_RejectsUnparseableSqlBeforeOpeningConnection()
    {
        var factory = new ValidationMockConnectionFactory();
        var result = await BuildService(factory: factory, accessLevel: AccessLevel.ReadWrite)
            .ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT FROM", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
        Assert.Null(factory.LastConnection);
    }

    private static QueryValidationService BuildService(
        IDatabaseConnectionFactory? factory = null,
        bool isAllowed = true,
        AccessLevel accessLevel = AccessLevel.ReadOnly,
        SqlToAiOptions? options = null,
        SqlToAiError? error = null)
    {
        options ??= new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        factory ??= new ValidationMockConnectionFactory();

        IQuerySafetyValidator safetyValidator = error != null
            ? new FakeQuerySafetyValidator(error)
            : new FakeQuerySafetyValidator(
                new FakeAccessLevelProvider(isAllowed ? accessLevel : AccessLevel.None),
                new ReadOnlyGuard());

        return new QueryValidationService(
            factory,
            safetyValidator,
            Options.Create(options),
            NullLogger<QueryValidationService>.Instance);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldFail_WhenQueryIsMutating_AndAccessLevelIsNotReadWrite()
    {
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(
            factory: factory,
            accessLevel: AccessLevel.ReadOnly,
            error: SqlToAiError.WriteOperationBlocked("The query contains mutating SQL keywords and was rejected."));

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "DELETE FROM Foo", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.WriteOperationBlockedCode, result.Error.Code);
        // The guard must reject before ever touching the database — no connection was created.
        Assert.Null(factory.LastConnection);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldNotBlock_MutatingQuery_WhenAccessLevelIsReadWrite()
    {
        // ReadWrite permits mutation syntax while validation retains NOEXEC and rollback.
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(factory: factory, accessLevel: AccessLevel.ReadWrite);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "DELETE FROM Foo", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : string.Empty);
        Assert.NotNull(factory.LastConnection);
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
        Assert.Equal(0, factory.LastConnection?.LastTransaction?.CommitCount);
    }

    [Theory]
    [InlineData("sp_executesql N'DELETE FROM Foo'")]
    [InlineData("EXEC sp_executesql N'DELETE FROM dbo.Foo; COMMIT'")]
    [InlineData("sys.sp_executesql N'DELETE FROM Foo'")]
    public async Task ValidateQueryAsync_ShouldReject_SpExecuteSql_BeforeTouchingDatabase(string query)
    {
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(
            factory: factory,
            accessLevel: AccessLevel.ReadOnly,
            error: SqlToAiError.WriteOperationBlocked("The query contains mutating SQL keywords and was rejected."));

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, query, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.WriteOperationBlockedCode, result.Error.Code);
        Assert.Null(factory.LastConnection);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadWrite)]
    public async Task ValidateQueryAsync_ShouldFail_WhenMultipleStatements_RegardlessOfAccessLevel(AccessLevel accessLevel)
    {
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(
            factory: factory,
            accessLevel: accessLevel,
            error: SqlToAiError.MultipleStatementsForbidden());

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1; SELECT 2", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.MultipleStatementsForbiddenCode, result.Error.Code);
        Assert.Null(factory.LastConnection);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldRollBack_NeverCommit_WhenValidationSucceeds()
    {
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(factory: factory);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
        Assert.Equal(0, factory.LastConnection?.LastTransaction?.CommitCount);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldFail_AndStillRollBack_WhenExecutionThrows()
    {
        var executionException = new InvalidOperationException("Fictional provider failure.");
        var factory = new ValidationMockConnectionFactory(throwOnExecute: executionException);
        var service = BuildService(factory: factory);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
        Assert.Equal(0, factory.LastConnection?.LastTransaction?.CommitCount);
    }

    [Theory]
    [InlineData(AccessLevel.ReadOnlyAnonymized, false)]
    [InlineData(AccessLevel.ReadWriteAnonymized, false)]
    [InlineData(AccessLevel.ReadOnly, true)]
    [InlineData(AccessLevel.ReadWrite, true)]
    [InlineData(AccessLevel.SchemaOnly, true)]
    public async Task ValidateQueryAsync_EchoesRawServerMessageOnlyOnLevelsWithoutAnonymization(AccessLevel level, bool rawMessage)
    {
        const string serverText = "Ungültiger Spaltenname 'Secret-Column-42'.";
        var factory = new ValidationMockConnectionFactory(throwOnExecute: SqlExceptionFactory.Create(207, serverText));
        var service = BuildService(factory: factory, accessLevel: level);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT x FROM t", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.QueryErrorCode, result.Error.Code);
        Assert.Equal(rawMessage, result.Error.Message.Contains(serverText, StringComparison.Ordinal));
        if (!rawMessage)
        {
            Assert.Contains("(SQL error 207)", result.Error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(1, factory.LastConnection?.LastTransaction?.RollbackCount);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldReturnTimeout_WhenExecutionTimesOut()
    {
        var timeoutException = new TimeoutException("Operation timed out.");
        var factory = new ValidationMockConnectionFactory(throwOnExecute: timeoutException);
        var service = BuildService(factory: factory);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.TimeoutCode, result.Error.Code);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldReturnInfrastructureError_WhenSocketExceptionOccurs()
    {
        var socketException = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
        var factory = new ValidationMockConnectionFactory(throwOnExecute: socketException);
        var service = BuildService(factory: factory);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, result.Error.Code);
    }

    [Fact]
    public async Task ValidateQueryAsync_ShouldUseQueryExecutionCommandTimeout_NotConnectTimeout()
    {
        // The default appsettings give both timeouts the same value, so they differ here to make a
        // regression to the wrong source visible.
        var options = new SqlToAiOptions
        {
            QueryExecution = new QueryExecutionOptions { CommandTimeoutSeconds = 42 },
        }.WithNamedServers(TestTargets.ServerAlias);
        options.Servers[TestTargets.ServerAlias].ConnectTimeoutSeconds = 99;
        var factory = new ValidationMockConnectionFactory();
        var service = BuildService(factory: factory, options: options);

        var result = await service.ValidateQueryAsync(TestConstants.QualifiedDatabaseName, "SELECT 1", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : string.Empty);
        Assert.Equal(3, factory.ObservedCommandTimeouts.Count);
        Assert.All(factory.ObservedCommandTimeouts, timeout => Assert.Equal(42, timeout));
    }
}

internal sealed class ValidationMockConnectionFactory(Exception? throwOnExecute = null) : IDatabaseConnectionFactory
{
    public System.Data.Common.DbConnection CreateTargetConnection(SqlToAi.Domain.DatabaseTargetContext target, SqlToAi.Domain.AccessLevel level, bool pooling = true) => CreateConnection(target.DatabaseName);
    public SqlToAi.Domain.Result<System.Data.Common.DbConnection> CreateCatalogConnection(string? serverAlias, SqlToAi.Domain.AccessLevel level) => throw new NotSupportedException();

    public FakeDbConnection? LastConnection { get; private set; }

    public List<int> ObservedCommandTimeouts { get; } = [];

    public DbConnection CreateConnection(string? databaseName)
    {
        LastConnection = BuildConnection(throwOnExecute);
        return LastConnection;
    }

    public DbConnection CreateConnection() => CreateConnection(null);

    private FakeDbConnection BuildConnection(Exception? executeException) =>
        new(
            conn => new FakeDbCommand(conn, new FakeDbCommandHandlers(ExecuteNonQuery: cmd => ExecuteNonQuery(cmd, executeException))),
            new FakeDbConnectionOptions(
                Database: TestConstants.DatabaseName,
                DataSource: "mock",
                ServerVersion: "16.0",
                BeginTransaction: (transactionConnection, _) => new FakeDbTransaction(transactionConnection)));

    private int ExecuteNonQuery(FakeDbCommand cmd, Exception? executeException)
    {
        ObservedCommandTimeouts.Add(cmd.CommandTimeout);
        if (executeException != null)
        {
            throw executeException;
        }
        return 0;
    }
}
