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

        public TaskCompletionSource? Entered { get; set; }

        public void Returns(string alias, AccessLevel level, bool serverAdmin = false, params string[] names) =>
            _scripts[(alias, level)] = () => new LevelDatabases(names, serverAdmin);

        public void Throws(string alias, AccessLevel level, Exception exception) =>
            _scripts[(alias, level)] = () => throw exception;

        public async Task<LevelDatabases> LoadAsync(string serverAlias, AccessLevel level, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            lock (Calls)
            {
                Calls.Add((serverAlias, level));
            }

            // The answer is read before the gate opens, like a query that has already seen the database.
            Func<LevelDatabases> script = _scripts.TryGetValue((serverAlias, level), out var found)
                ? found
                : throw new InvalidOperationException($"No script for {serverAlias}/{level}.");
            LevelDatabases? result = null;
            Exception? failure = null;
            try
            {
                result = script();
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            Entered?.TrySetResult();
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return failure is null ? result! : throw failure;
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
        Assert.Equal(["Demo"], (await catalog.ListDatabasesAsync("alpha", Token)).Value.Names);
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
        Assert.True(listed.IsSuccess);
        Assert.Empty(listed.Value.Names);
        // The empty list is explained, so the agent does not take it for a server without databases.
        Assert.Contains("No level login is configured", listed.Value.Note);
        Assert.Contains("SqlToAi:Servers:alpha:Logins", listed.Value.Note);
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
    public async Task GetAccessAsync_ShouldNameTheSettingsPathOfTheEffectiveLogin_InTheDenial()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        options.Servers["beta"].Logins.ReadOnly.UserId = "beta-reader";
        options.Servers["beta"].Logins.ReadOnly.Password = "beta-secret";
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, true, "Demo");
        source.Returns("beta", AccessLevel.ReadOnly, true, "Demo");
        var catalog = CreateCatalog(options, source);

        var alpha = await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        var beta = await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.Contains("SqlToAi:Logins:ReadOnly", alpha.Error.Message);
        Assert.Contains("SqlToAi:Servers:beta:Logins:ReadOnly", beta.Error.Message);
        Assert.DoesNotContain("beta-reader", beta.Error.Message);
        Assert.DoesNotContain("beta-secret", beta.Error.Message);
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
        Assert.Equal(["Demo"], listed.Value.Names);
        // ReadWrite is less restrictive than ReadOnly, but the agent still learns that a login is not working.
        Assert.Contains("ReadWrite", listed.Value.Note);
        Assert.Contains("SqlToAi:Logins:ReadWrite", listed.Value.Note);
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

        // The anonymized login might also reach the database and would then restrict it: fail closed, and say why.
        Assert.True(access.IsFailure);
        Assert.Equal(SqlToAiError.InfrastructureErrorCode, access.Error.Code);
        Assert.Contains("ReadOnlyAnonymized", access.Error.Message);
        Assert.Contains("alpha/Demo", access.Error.Message);
        Assert.DoesNotContain("boom", access.Error.Message);
        Assert.Empty(listed.Value.Names);
        Assert.Contains("ReadOnlyAnonymized", listed.Value.Note);
    }

    [Fact]
    public async Task Failure_ShouldNotDenyADatabaseWithAnError_WhenTheServerExcludesIt()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        options.Servers["alpha"].ExcludedDatabases = ["Private*"];
        var source = new ScriptedSource();
        source.Throws("alpha", AccessLevel.ReadWrite, new InvalidOperationException("boom"));
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("PrivateDb"), Token);

        // An excluded database is denied for its own reason; the broken login is not reported for it.
        Assert.True(access.IsSuccess);
        Assert.Equal(TargetAccess.None, access.Value);
        Assert.Equal(0, source.Loads);
    }

    [Fact]
    public async Task Failure_ShouldReturnAnErrorForADatabaseNobodyGrants_WhenAllLoginsFailed()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Throws("alpha", AccessLevel.ReadWrite, new InvalidOperationException("boom"));
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.True(access.IsFailure);
        Assert.Contains("ReadWrite", access.Error.Message);
        Assert.Contains("alpha", access.Error.Message);
    }

    [Fact]
    public async Task Failure_ShouldDenyWithoutAnError_WhenTheLoginsWork_AndNobodyGrantsTheDatabase()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Other");
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.True(access.IsSuccess);
        Assert.Equal(TargetAccess.None, access.Value);
    }

    [Fact]
    public async Task ReadOnlyAndReadWriteAnonymized_ShouldBeAnonymizedReadOnly_ThroughTheReadOnlyLogin()
    {
        var options = CreateOptions(AccessLevel.ReadOnly, AccessLevel.ReadWriteAnonymized);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Shared");
        source.Returns("alpha", AccessLevel.ReadWriteAnonymized, false, "Shared");
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Shared"), Token);

        Assert.True(access.IsSuccess);
        Assert.Equal(AccessLevel.ReadOnlyAnonymized, access.Value.Level);
        Assert.Equal(AccessLevel.ReadOnly, access.Value.LoginLevel);
    }

    [Theory]
    [InlineData(AccessLevel.ReadWrite)]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    [InlineData(AccessLevel.SchemaOnly)]
    public async Task LoginLevel_ShouldEqualTheLevel_WhenOneLoginReachesTheDatabase(AccessLevel level)
    {
        var options = CreateOptions(level);
        var source = new ScriptedSource();
        source.Returns("alpha", level, false, "Demo");
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.Equal(level, access.Value.Level);
        Assert.Equal(level, access.Value.LoginLevel);
    }

    [Fact]
    public async Task ReadOnlyAndReadWriteAnonymized_ShouldBeDenied_WhenSchemaOnlyCouldNotBeChecked()
    {
        var options = CreateOptions(AccessLevel.ReadOnly, AccessLevel.ReadWriteAnonymized, AccessLevel.SchemaOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, false, "Shared");
        source.Returns("alpha", AccessLevel.ReadWriteAnonymized, false, "Shared");
        source.Throws("alpha", AccessLevel.SchemaOnly, new InvalidOperationException("boom"));
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("Shared"), Token);

        Assert.True(access.IsFailure);
        Assert.Contains("SchemaOnly", access.Error.Message);
    }

    [Fact]
    public async Task Refresh_ShouldNotKeepTheResultOfALoadThatStartedBeforeTheInvalidation()
    {
        var options = CreateOptions(AccessLevel.ReadWrite);
        var source = new ScriptedSource
        {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        source.Returns("alpha", AccessLevel.ReadWrite, false);
        var catalog = CreateCatalog(options, source);

        var inFlight = catalog.GetAccessAsync(Target("Demo"), Token);
        await source.Entered.Task;
        source.Returns("alpha", AccessLevel.ReadWrite, false, "Demo");
        catalog.Invalidate("alpha");
        source.Gate.SetResult();
        await inFlight;

        // The load that was running during the refresh read the old grants, so the next lookup has to load again.
        var fresh = await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.Equal(AccessLevel.ReadWrite, fresh.Value.Level);
        Assert.Equal(2, source.Loads);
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
    public async Task ServerAdminLogin_ShouldFailTheLevelClosed_AndLogOnceWithoutCredentials()
    {
        var options = CreateOptions();
        options.Servers["alpha"].Logins.ReadOnly.UserId = "admin-login-name";
        options.Servers["alpha"].Logins.ReadOnly.Password = "admin-secret";
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, serverAdmin: true, "Demo");
        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);
        options.Discovery.CacheTtlSeconds = 0;

        var first = await catalog.GetAccessAsync(Target("Demo"), Token);
        var second = await catalog.GetAccessAsync(Target("Demo"), Token);
        var listed = await catalog.ListDatabasesAsync("alpha", Token);

        Assert.True(first.IsFailure);
        Assert.Equal(SqlToAiError.SafetyCheckFailedCode, first.Error.Code);
        Assert.Contains("SqlToAi:Servers:alpha:Logins:ReadOnly", first.Error.Message);
        Assert.Contains("AllowServerAdmin", first.Error.Message);
        Assert.DoesNotContain("admin-login-name", first.Error.Message);
        Assert.DoesNotContain("admin-secret", first.Error.Message);
        Assert.True(second.IsFailure);
        Assert.True(listed.IsFailure);
        Assert.Equal(3, source.Loads);

        // The rejection is logged once per server and level, not on every discovery.
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("SqlToAi:Servers:alpha:Logins:ReadOnly", entry.Message);
        Assert.DoesNotContain("admin-login-name", entry.Message);
        Assert.DoesNotContain("admin-secret", entry.Message);
    }

    [Fact]
    public async Task ServerAdminLogin_ShouldGrantNothing_WhileAnotherLevelStillWorks()
    {
        var options = CreateOptions(AccessLevel.ReadWrite, AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadWrite, serverAdmin: true, "Demo", "Other");
        source.Returns("alpha", AccessLevel.ReadOnly, serverAdmin: false, "Demo");
        var catalog = CreateCatalog(options, source);

        var listed = await catalog.ListDatabasesAsync("alpha", Token);
        var demo = await catalog.GetAccessAsync(Target("Demo"), Token);
        var other = await catalog.GetAccessAsync(Target("Other"), Token);

        // ReadWrite is the less restrictive level, so it cannot change Demo; the rejected login must not grant Other.
        Assert.Equal(AccessLevel.ReadOnly, demo.Value.Level);
        Assert.Equal(["Demo"], listed.Value.Names);
        Assert.Contains("ReadWrite", listed.Value.Note);
        Assert.True(other.IsFailure);
        Assert.Contains("SqlToAi:Logins:ReadWrite", other.Error.Message);
    }

    [Fact]
    public async Task ServerAdminLogin_ShouldBeAccepted_WhenTheEffectiveEntryAllowsIt_AndWarnOnce()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        options.Logins.ReadOnly.AllowServerAdmin = true;
        options.Discovery.CacheTtlSeconds = 0;
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, serverAdmin: true, "Demo");
        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);

        var first = await catalog.GetAccessAsync(Target("Demo"), Token);
        var second = await catalog.GetAccessAsync(Target("Demo"), Token);

        Assert.Equal(AccessLevel.ReadOnly, first.Value.Level);
        Assert.Equal(AccessLevel.ReadOnly, second.Value.Level);
        Assert.Equal(2, source.Loads);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("SqlToAi:Logins:ReadOnly", entry.Message);
        Assert.Contains("AllowServerAdmin", entry.Message);
    }

    [Fact]
    public async Task ServerAdminLogin_ShouldBeWarnedAboutOncePerServerAndLevel()
    {
        var options = CreateOptions(AccessLevel.ReadOnly, AccessLevel.ReadWrite);
        options.Logins.ReadOnly.AllowServerAdmin = true;
        options.Logins.ReadWrite.AllowServerAdmin = true;
        options.Discovery.CacheTtlSeconds = 0;
        var source = new ScriptedSource();
        foreach (string alias in new[] { "alpha", "beta" })
        {
            source.Returns(alias, AccessLevel.ReadOnly, serverAdmin: true, "Demo");
            source.Returns(alias, AccessLevel.ReadWrite, serverAdmin: true, "Demo");
        }

        var logger = new RecordingLogger();
        var catalog = CreateCatalog(options, source, logger);

        await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.Equal(4, logger.Entries.Count);
    }

    [Fact]
    public async Task AllowServerAdmin_ShouldBelongToTheEffectiveEntry_NotToTheGlobalOne()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        options.Logins.ReadOnly.AllowServerAdmin = true;
        options.Servers["beta"].Logins.ReadOnly.UserId = "own";
        options.Servers["beta"].Logins.ReadOnly.Password = "own-secret";
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, serverAdmin: true, "Demo");
        source.Returns("beta", AccessLevel.ReadOnly, serverAdmin: true, "Demo");
        var catalog = CreateCatalog(options, source);

        var inherited = await catalog.GetAccessAsync(Target("Demo", "alpha"), Token);
        var own = await catalog.GetAccessAsync(Target("Demo", "beta"), Token);

        Assert.True(inherited.IsSuccess);
        Assert.Equal(AccessLevel.ReadOnly, inherited.Value.Level);
        Assert.True(own.IsFailure);
        Assert.Contains("SqlToAi:Servers:beta:Logins:ReadOnly", own.Error.Message);
    }

    [Fact]
    public async Task ServerAdminLogin_ShouldNotBeReported_ForAnExcludedDatabase()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        options.Servers["alpha"].ExcludedDatabases = ["Private*"];
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, serverAdmin: true, "PrivateDb");
        var catalog = CreateCatalog(options, source);

        var access = await catalog.GetAccessAsync(Target("PrivateDb"), Token);

        Assert.True(access.IsSuccess);
        Assert.Equal(TargetAccess.None, access.Value);
    }

    [Fact]
    public async Task ServerAdminWarning_ShouldNotBeLogged_ForOrdinaryLogins()
    {
        var options = CreateOptions(AccessLevel.ReadOnly);
        var source = new ScriptedSource();
        source.Returns("alpha", AccessLevel.ReadOnly, serverAdmin: false, "Demo");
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
        Assert.Equal(["Alpha", "beta", "zeta"], listed.Value.Names);
        Assert.Null(listed.Value.Note);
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
