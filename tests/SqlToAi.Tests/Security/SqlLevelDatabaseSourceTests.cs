using System.Data.Common;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;
using Xunit;

namespace SqlToAi.Tests.Security;

public sealed class SqlLevelDatabaseSourceTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    private sealed class RecordingFactory(Func<AccessLevel, Result<DbConnection>> create) : IDatabaseConnectionFactory
    {
        public List<(string? Alias, AccessLevel Level)> CatalogRequests { get; } = [];

        public DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true) =>
            throw new NotSupportedException();

        public Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level)
        {
            CatalogRequests.Add((serverAlias, level));
            return create(level);
        }
    }

    private static FakeDbConnection CreateConnection(List<string> commands, object?[][] rows, FakeDbConnectionOptions? options = null) =>
        new(connection => new FakeDbCommand(connection, new FakeDbCommandHandlers(ExecuteReader: command =>
        {
            commands.Add(command.CommandText);
            return new FakeDbDataReader(["name", "IsServerAdmin"], rows);
        })), options);

    private static SqlLevelDatabaseSource CreateSource(IDatabaseConnectionFactory factory) =>
        new(factory, Options.Create(new SqlToAiOptions()));

    [Fact]
    public async Task LoadAsync_ShouldQueryHasDbAccessThroughTheLoginOfTheLevel()
    {
        var commands = new List<string>();
        using var connection = CreateConnection(commands, [["AppDb", 0], ["Archive", 0]]);
        var factory = new RecordingFactory(_ => Result<DbConnection>.Success(connection));

        var databases = await CreateSource(factory).LoadAsync("alpha", AccessLevel.ReadOnly, Token);

        Assert.Equal(["AppDb", "Archive"], databases.Names);
        Assert.False(databases.IsServerAdmin);
        Assert.Equal([("alpha", AccessLevel.ReadOnly)], factory.CatalogRequests);
        Assert.Equal(SqlLevelDatabaseSource.DiscoverySql, Assert.Single(commands));
        Assert.Contains("HAS_DBACCESS", SqlLevelDatabaseSource.DiscoverySql);
        Assert.Equal(1, connection.OpenCount);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(7)]
    public async Task LoadAsync_ShouldRunTheDiscoveryQueryWithTheConfiguredCommandTimeout(int seconds)
    {
        int? observed = null;
        using var connection = new FakeDbConnection(owner => new FakeDbCommand(owner, new FakeDbCommandHandlers(ExecuteReader: command =>
        {
            observed = command.CommandTimeout;
            return new FakeDbDataReader(["name", "IsServerAdmin"], [["AppDb", 0]]);
        })));
        var factory = new RecordingFactory(_ => Result<DbConnection>.Success(connection));
        var options = new SqlToAiOptions();
        options.Discovery.CommandTimeoutSeconds = seconds;

        await new SqlLevelDatabaseSource(factory, Options.Create(options)).LoadAsync("alpha", AccessLevel.ReadOnly, Token);

        Assert.Equal(seconds, observed);
    }

    [Fact]
    public async Task LoadAsync_ShouldReportAServerAdminLogin()
    {
        using var connection = CreateConnection([], [["AppDb", 1], ["Other", 1]]);
        var factory = new RecordingFactory(_ => Result<DbConnection>.Success(connection));

        var databases = await CreateSource(factory).LoadAsync("alpha", AccessLevel.ReadWrite, Token);

        Assert.True(databases.IsServerAdmin);
        Assert.Equal(2, databases.Names.Count);
    }

    [Fact]
    public async Task LoadAsync_ShouldReturnNoDatabases_WhenTheLoginReachesNone()
    {
        using var connection = CreateConnection([], []);
        var factory = new RecordingFactory(_ => Result<DbConnection>.Success(connection));

        var databases = await CreateSource(factory).LoadAsync("alpha", AccessLevel.SchemaOnly, Token);

        Assert.Empty(databases.Names);
        Assert.False(databases.IsServerAdmin);
    }

    [Fact]
    public async Task LoadAsync_ShouldThrowAPrimaryConnectionException_WhenNoLoginIsConfigured()
    {
        var error = SqlToAiError.InfrastructureError("No login is configured for access level ReadOnly.");
        var factory = new RecordingFactory(_ => error);

        var exception = await Assert.ThrowsAsync<PrimaryConnectionException>(() =>
            CreateSource(factory).LoadAsync("alpha", AccessLevel.ReadOnly, Token));

        Assert.Equal(error, exception.Error);
    }

    [Fact]
    public async Task LoadAsync_ShouldNotLeakTheRawOpenFailure()
    {
        const string secret = "Server=secret-host;Password=secret-password;";
        using var connection = CreateConnection([], [], new FakeDbConnectionOptions(OpenFailure: new InvalidOperationException(secret)));
        var factory = new RecordingFactory(_ => Result<DbConnection>.Success(connection));

        var exception = await Assert.ThrowsAsync<PrimaryConnectionException>(() =>
            CreateSource(factory).LoadAsync("alpha", AccessLevel.ReadWrite, Token));

        Assert.Contains("SqlToAi:Servers:alpha", exception.Message);
        Assert.DoesNotContain("secret", exception.ToString());
    }

    [Fact]
    public async Task LoadAsync_ShouldPropagateCancellation()
    {
        using var connection = CreateConnection([], []);
        var factory = new RecordingFactory(_ => Result<DbConnection>.Success(connection));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateSource(factory).LoadAsync("alpha", AccessLevel.ReadWrite, cancellation.Token));
    }
}
