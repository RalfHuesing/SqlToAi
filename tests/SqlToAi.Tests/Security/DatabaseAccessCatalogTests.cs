using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;
using Xunit;

namespace SqlToAi.Tests.Security;

public sealed class DatabaseAccessCatalogTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    private sealed class ScriptedSource : ILevelDatabaseSource
    {
        private readonly Dictionary<(string Alias, AccessLevel Level), Func<LevelDatabases>> _scripts = [];
        private int _loads;

        public int Loads => Volatile.Read(ref _loads);

        public List<(string Alias, AccessLevel Level)> Calls { get; } = [];

        public TaskCompletionSource? Gate { get; set; }

        public void Returns(string alias, AccessLevel level, bool sysAdmin = false, params string[] names) =>
            _scripts[(alias, level)] = () => new LevelDatabases(names, sysAdmin);

        public void Throws(string alias, AccessLevel level, Exception exception) =>
            _scripts[(alias, level)] = () => throw exception;

        public async Task<LevelDatabases> LoadAsync(string serverAlias, AccessLevel level, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            lock (Calls)
            {
                Calls.Add((serverAlias, level));
            }

            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return _scripts.TryGetValue((serverAlias, level), out var script)
                ? script()
                : throw new InvalidOperationException($"No script for {serverAlias}/{level}.");
        }
    }

    private sealed class RecordingLogger : ILogger<DatabaseAccessCatalog>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static SqlToAiOptions CreateOptions(params AccessLevel[] globalLevels)
    {
        var options = new SqlToAiOptions();
        options.Servers["alpha"] = new NamedServerOptions { Server = "alpha.invalid" };
        options.Servers["beta"] = new NamedServerOptions { Server = "beta.invalid" };
        foreach (AccessLevel level in globalLevels)
        {
            options.Logins.Get(level)!.IntegratedSecurity = true;
        }

        return options;
    }

    private static DatabaseAccessCatalog CreateCatalog(SqlToAiOptions options, ScriptedSource source, RecordingLogger? logger = null) =>
        new(source, Options.Create(options), logger ?? new RecordingLogger());

    private static DatabaseTargetContext Target(string database, string alias = "alpha") => new(alias, database);

    [Fact]
    public async Task GetAccessAsync_ShouldCombineTheLevelsThatReachTheDatabase()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Both", "WriteOnly");
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Both", "ReadOnlyOnly");
        var catalog = CreateCatalog(options, source);

        Assert.Equal(AccessLevel.ReadOnly, (await catalog.GetAccessAsync(Target("Both"), Token)).Value.Level);
        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("WriteOnly"), Token)).Value.Level);
        Assert.Equal(AccessLevel.ReadOnly, (await catalog.GetAccessAsync(Target("ReadOnlyOnly"), Token)).Value.Level);
        Assert.Equal(AccessLevel.None, (await catalog.GetAccessAsync(Target("Nobody"), Token)).Value.Level);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldMatchDatabaseNamesCaseInsensitively()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "DemoDB");
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("demodb"), Token);

        Assert.Equal(AccessLevel.ReadWrite, access.Value.Level);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldKeepTheMostRestrictiveLevel_WhenNamesDifferOnlyInCase()
    {
        // A case-sensitive server can hold "Sales" and "sales"; the name match is case-insensitive, so both
        // spellings resolve to the same entry and the more restrictive level wins instead of the broader one.
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Sales");
        source.Returns("alpha", AccessLevel.ReadOnly, false, "sales");
        var catalog = CreateCatalog(options, source);

        Assert.Equal(AccessLevel.ReadOnly, (await catalog.GetAccessAsync(Target("Sales"), Token)).Value.Level);
        Assert.Equal(AccessLevel.ReadOnly, (await catalog.GetAccessAsync(Target("sales"), Token)).Value.Level);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("MODEL")]
    [InlineData("msdb")]
    [InlineData("tempdb")]
    public async Task GetAccessAsync_ShouldDenySystemDatabases_EvenWhenTheLoginReachesThem(string database)
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, database, "Demo");
        var catalog = CreateCatalog(options, source);

        Assert.Equal(AccessLevel.None, (await catalog.GetAccessAsync(Target(database), Token)).Value.Level);
        Assert.Equal(["Demo"], (await catalog.ListDatabasesAsync("alpha", Token)).Value);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldDenyWithoutDiscovery_WhenNoLoginIsConfigured()
    {
        var options = CreateOptions();
        var source = new ScriptedSource();
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);
        var listed = await catalog.ListDatabasesAsync("alpha", Token);

        Assert.True(access.IsSuccess);
        Assert.Equal(AccessLevel.None, access.Value.Level);
        Assert.Null(access.Value.LoginSettingsPath);
        Assert.True(listed.IsSuccess);
        Assert.Empty(listed.Value);
        Assert.Equal(0, source.Loads);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldDeny_ForAnUnknownServerAlias()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo", "unknown"), Token);

        Assert.Equal(AccessLevel.None, access.Value.Level);
        Assert.Equal(0, source.Loads);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldNotQueryALevel_WhenTheServerDisablesIt()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        options.Servers["alpha"].Logins.ReadWrite.Enabled = false;
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Demo");
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.Equal(AccessLevel.ReadOnly, access.Value.Level);
        Assert.Equal([("alpha", AccessLevel.ReadOnly)], source.Calls);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldReportTheSettingsPathOfTheEffectiveLogin()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        options.Servers["beta"].Logins.ReadOnly.UserId = "beta-reader";
        options.Servers["beta"].Logins.ReadOnly.Password = "beta-secret";
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Demo");
        source.Returns("beta", AccessLevel.ReadOnly, false, "Demo");
        var catalog = CreateCatalog(options, source);

        var alpha = await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        var beta = await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.Equal("SqlToAi:Logins:ReadOnly", alpha.Value.LoginSettingsPath);
        Assert.Equal("SqlToAi:Servers:beta:Logins:ReadOnly", beta.Value.LoginSettingsPath);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldDiscoverEachServerSeparately()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "AlphaDb");
        source.Returns("beta", AccessLevel.ReadWrite, false, "BetaDb");
        var catalog = CreateCatalog(options, source);

        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("AlphaDb", "alpha"), Token)).Value.Level);
        Assert.Equal(AccessLevel.None, (await catalog.GetAccessAsync(Target("AlphaDb", "beta"), Token)).Value.Level);
        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("BetaDb", "beta"), Token)).Value.Level);
    }

    [Fact]
    public async Task Snapshot_ShouldBeCachedPerAlias_AndLoadEachLevelOnce()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Demo");
        var catalog = CreateCatalog(options, source);

        await catalog.GetAccessAsync(Target("Demo"), Token);
        await catalog.GetAccessAsync(Target("Other"), Token);
        await catalog.ListDatabasesAsync("alpha", Token);

        Assert.Equal(2, source.Loads);
    }

    [Fact]
    public async Task Snapshot_ShouldBeReloaded_WhenTheTtlIsZero()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        options.Discovery.CacheTtlSeconds = 0;
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        var catalog = CreateCatalog(options, source);

        await catalog.GetAccessAsync(Target("Demo"), Token);
        await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.Equal(2, source.Loads);
    }

    [Fact]
    public async Task Snapshot_ShouldLoadOnce_ForConcurrentFirstLookups()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        var catalog = CreateCatalog(options, source);

        var lookups = Enumerable.Range(0, 20)
            .Select(_ => catalog.GetAccessAsync(Target("Demo"), Token))
            .ToArray();
        source.Gate.SetResult();
        var results = await Task.WhenAll(lookups);

        Assert.All(results, result => Assert.Equal(AccessLevel.ReadWrite, result.Value.Level));
        Assert.Equal(1, source.Loads);
    }

    [Fact]
    public async Task Invalidate_ShouldDropOnlyTheNamedServer_AndCountSnapshots()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        source.Returns("beta", AccessLevel.ReadWrite, false, "Demo");
        var catalog = CreateCatalog(options, source);
        await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.Equal(1, catalog.Invalidate("alpha"));
        await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.Equal(3, source.Loads);
        Assert.Equal(0, catalog.Invalidate("unknown"));
    }

    [Fact]
    public async Task Invalidate_WithoutAlias_ShouldDropEverySnapshot()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        source.Returns("beta", AccessLevel.ReadWrite, false, "Demo");
        var catalog = CreateCatalog(options, source);
        await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.Equal(2, ((IRefreshableCache)catalog).Invalidate(null));
        await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);

        Assert.Equal(3, source.Loads);
    }

    [Fact]
    public async Task Invalidate_ShouldMakeAGrantChangeVisible()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false);
        var catalog = CreateCatalog(options, source);
        Assert.Equal(AccessLevel.None, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);

        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        Assert.Equal(AccessLevel.None, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);
        catalog.Invalidate("alpha");

        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);
    }

    [Theory]
    [InlineData(true, 60, 10)]
    [InlineData(true, 5, 5)]
    [InlineData(true, 0, 0)]
    [InlineData(false, 60, 60)]
    [InlineData(false, 0, 0)]
    public void GetSnapshotTtl_ShouldCapSnapshotsWithFailuresAtTenSeconds(bool hasFailures, int configuredSeconds, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), DatabaseAccessCatalog.GetSnapshotTtl(hasFailures, configuredSeconds));
        Assert.Equal(TimeSpan.FromSeconds(10), DatabaseAccessCatalog.FailureSnapshotTtl);
    }

    [Fact]
    public async Task Failure_ShouldReturnTheErrorOfTheLogin_WhenEveryLevelFails()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Throws("alpha", AccessLevel.ReadWrite, new InvalidOperationException("Password=marker"));
        source.Throws("alpha", AccessLevel.ReadOnly, new InvalidOperationException("Password=marker"));
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);
        var listed = await catalog.ListDatabasesAsync("alpha", Token);

        Assert.True(access.IsFailure);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, access.Error.Code);
        Assert.Contains("SqlToAi:Servers:alpha", access.Error.Message);
        Assert.DoesNotContain("marker", access.Error.Message);
        Assert.True(listed.IsFailure);
    }

    [Fact]
    public async Task Failure_ShouldKeepTheDatabasesOfTheWorkingLevels()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Demo");
        source.Throws("alpha", AccessLevel.ReadWrite, new InvalidOperationException("boom"));
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);
        var listed = await catalog.ListDatabasesAsync("alpha", Token);

        // The failed ReadWrite login is less restrictive than ReadOnly, so it cannot change the outcome.
        Assert.Equal(AccessLevel.ReadOnly, access.Value.Level);
        Assert.Equal(["Demo"], listed.Value);
    }

    [Fact]
    public async Task Failure_ShouldDenyTheDatabase_WhenAMoreRestrictiveLevelCouldNotBeChecked()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnlyAnonymized);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        source.Throws("alpha", AccessLevel.ReadOnlyAnonymized, new InvalidOperationException("boom"));
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);
        var listed = await catalog.ListDatabasesAsync("alpha", Token);

        // The anonymized login might also reach the database and would then restrict it: fail closed.
        Assert.True(access.IsSuccess);
        Assert.Equal(AccessLevel.None, access.Value.Level);
        Assert.Empty(listed.Value);
    }

    [Fact]
    public async Task Failure_ShouldHeal_AfterTheFailureTtlOrAnInvalidation()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Throws("alpha", AccessLevel.ReadWrite, new InvalidOperationException("boom"));
        var catalog = CreateCatalog(options, source);
        Assert.True((await catalog.GetAccessAsync(Target("Demo"), Token)).IsFailure);
        Assert.True((await catalog.GetAccessAsync(Target("Demo"), Token)).IsFailure);
        Assert.Equal(1, source.Loads);

        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        catalog.Invalidate("alpha");

        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);
    }

    [Fact]
    public async Task Failure_ShouldLogTheSettingsPathWithoutCredentials()
    {
        var options = CreateOptions();
        options.Servers["alpha"].Logins.ReadWrite.UserId = "svc-user";
        options.Servers["alpha"].Logins.ReadWrite.Password = "svc-secret";
        var source = new ScriptedSource();
        source.Throws("alpha", AccessLevel.ReadWrite, new InvalidOperationException("Password=svc-secret;User ID=svc-user"));
        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);

        await catalog.GetAccessAsync(Target("Demo"), Token);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("SqlToAi:Servers:alpha:Logins:ReadWrite", entry.Message);
        Assert.DoesNotContain("svc-secret", entry.Message);
        Assert.DoesNotContain("svc-user", entry.Message);
    }

    [Fact]
    public async Task Cancellation_ShouldPropagateWithoutCachingOrLogging()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var pending = catalog.GetAccessAsync(Target("Demo"), cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(logger.Entries);

        source.Gate.SetResult();
        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);
        Assert.Equal(2, source.Loads);
    }

    [Fact]
    public async Task SysAdminLogin_ShouldLogAWarningWithoutCredentials()
    {
        var options = CreateOptions();
        options.Servers["alpha"].Logins.ReadOnly.UserId = "admin-login-name";
        options.Servers["alpha"].Logins.ReadOnly.Password = "admin-secret";
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, sysAdmin: true, "Demo");
        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);

        await catalog.GetAccessAsync(Target("Demo"), Token);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("sysadmin", entry.Message);
        Assert.Contains("SqlToAi:Servers:alpha:Logins:ReadOnly", entry.Message);
        Assert.DoesNotContain("admin-login-name", entry.Message);
        Assert.DoesNotContain("admin-secret", entry.Message);
    }

    [Fact]
    public async Task SysAdminWarning_ShouldNotBeLogged_ForOrdinaryLogins()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, sysAdmin: false, "Demo");
        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);

        await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task SqlRefresh_ShouldDropTheDiscoverySnapshots()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false);
        var catalog = CreateCatalog(options, source);
        var refresh = new CacheRefreshService([catalog], Options.Create(options));
        Assert.Equal(AccessLevel.None, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);

        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        var refreshed = refresh.Refresh("alpha");

        Assert.True(refreshed.IsSuccess);
        Assert.Equal(1, refreshed.Value.ClearedEntries);
        Assert.Equal(AccessLevel.ReadWrite, (await catalog.GetAccessAsync(Target("Demo"), Token)).Value.Level);
    }

    [Fact]
    public void Registration_ShouldExposeOneCatalogAsAccessCatalogAndRefreshableCache()
    {
        using var temp = TestTempDirectory.Create();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SqlToAi:Servers:primary:Server"] = "host",
                ["SqlToAi:Servers:primary:Logins:ReadOnly:IntegratedSecurity"] = "true"
            }).Build();
        var bound = configuration.GetSection("SqlToAi").Get<SqlToAiOptions>()!;
        using var services = Program.BuildServiceProvider(configuration, bound, temp.DirectoryPath);

        var catalog = services.GetRequiredService<IDatabaseAccessCatalog>();

        Assert.IsType<DatabaseAccessCatalog>(catalog);
        Assert.Contains(services.GetServices<IRefreshableCache>(), cache => ReferenceEquals(cache, catalog));
    }

    [Fact]
    public async Task ListDatabasesAsync_ShouldReturnSortedRawNames_AfterExclusions()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        options.Servers["alpha"].ExcludedDatabases = ["Private*"];
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "zeta", "Alpha", "PrivateDb", "beta");
        var catalog = CreateCatalog(options, source);

        var listed = await catalog.ListDatabasesAsync("ALPHA", Token);

        Assert.True(listed.IsSuccess);
        Assert.Equal(["Alpha", "beta", "zeta"], listed.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("bad alias!")]
    public async Task ListDatabasesAsync_ShouldRejectAnInvalidOrUnknownAlias(string alias)
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        var catalog = CreateCatalog(options, source);

        var listed = await catalog.ListDatabasesAsync(alias, Token);

        Assert.True(listed.IsFailure);
        Assert.Equal(SqlToAiError.InvalidParametersCode, listed.Error.Code);
        Assert.Equal(0, source.Loads);
    }
}
