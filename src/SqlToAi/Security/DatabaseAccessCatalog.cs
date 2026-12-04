using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Security;

#pragma warning disable CA1848 // Use the LoggerMessage delegates

public sealed class DatabaseAccessCatalog : IDatabaseAccessCatalog, IRefreshableCache
{
    internal static readonly TimeSpan FailureSnapshotTtl = TimeSpan.FromSeconds(10);

    private sealed record LevelFailure(SqlToAiError Error);

    private sealed class Snapshot(
        IReadOnlyDictionary<string, AccessLevel> levelsByName,
        IReadOnlyCollection<string> rawNames,
        IReadOnlyDictionary<AccessLevel, LevelFailure> failures,
        int configuredLevelCount)
    {
        public IReadOnlyDictionary<string, AccessLevel> LevelsByName { get; } = levelsByName;

        public IReadOnlyCollection<string> RawNames { get; } = rawNames;

        public IReadOnlyDictionary<AccessLevel, LevelFailure> Failures { get; } = failures;

        public bool HasFailures => Failures.Count > 0;

        public bool AllFailed => configuredLevelCount > 0 && Failures.Count == configuredLevelCount;

        public SqlToAiError FirstError => Failures.OrderBy(entry => (int)entry.Key).First().Value.Error;
    }

    private readonly SqlToAiOptions _options;
    private readonly DatabaseTargetResolver _targets;
    private readonly ILevelDatabaseSource _source;
    private readonly ILogger<DatabaseAccessCatalog> _logger;
    private readonly TtlCache<string, Snapshot> _cache = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _loadGates = new(StringComparer.Ordinal);

    public DatabaseAccessCatalog(
        IDatabaseConnectionFactory connectionFactory,
        IOptions<SqlToAiOptions> options,
        ILogger<DatabaseAccessCatalog> logger)
        : this(new SqlLevelDatabaseSource(connectionFactory, options), options, logger)
    {
    }

    internal DatabaseAccessCatalog(
        ILevelDatabaseSource source,
        IOptions<SqlToAiOptions> options,
        ILogger<DatabaseAccessCatalog> logger)
    {
        _source = source;
        _options = options.Value;
        _targets = new DatabaseTargetResolver(_options);
        _logger = logger;
    }

    public async Task<Result<TargetAccess>> GetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_targets.TryGetServerOptions(target.ServerAlias, out NamedServerOptions? server)
            || server is null
            || TargetAccessPolicy.IsExcluded(server, target.DatabaseName)
            || ConfiguredLevels(target.ServerAlias, server).Count == 0)
        {
            return new TargetAccess(AccessLevel.None, null);
        }

        Snapshot snapshot = await GetSnapshotAsync(target.ServerAlias, server, cancellationToken).ConfigureAwait(false);
        if (snapshot.AllFailed)
        {
            return snapshot.FirstError;
        }

        if (!snapshot.LevelsByName.TryGetValue(target.DatabaseName, out AccessLevel level) || level == AccessLevel.None)
        {
            return new TargetAccess(AccessLevel.None, null);
        }

        EffectiveLogin? login = LevelLogins.Resolve(_options, target.ServerAlias, server, level);
        return new TargetAccess(level, login?.SettingsPath);
    }

    public async Task<Result<IReadOnlyList<string>>> ListDatabasesAsync(string serverAlias, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Result<string> alias = _targets.ResolveServerAlias(serverAlias);
        if (alias.IsFailure)
        {
            return alias.Error;
        }

        if (!_targets.TryGetServerOptions(alias.Value, out NamedServerOptions? server)
            || server is null
            || ConfiguredLevels(alias.Value, server).Count == 0)
        {
            return Result<IReadOnlyList<string>>.Success([]);
        }

        Snapshot snapshot = await GetSnapshotAsync(alias.Value, server, cancellationToken).ConfigureAwait(false);
        if (snapshot.AllFailed)
        {
            return snapshot.FirstError;
        }

        IReadOnlyList<string> names = snapshot.RawNames
            .Where(name => !TargetAccessPolicy.IsExcluded(server, name)
                && snapshot.LevelsByName.TryGetValue(name, out AccessLevel level)
                && level != AccessLevel.None)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToList();
        return Result<IReadOnlyList<string>>.Success(names);
    }

    public int Invalidate(string? serverAlias) => serverAlias is null
        ? _cache.Clear()
        : _cache.RemoveWhere(key => string.Equals(key, serverAlias, StringComparison.Ordinal));

    internal static TimeSpan GetSnapshotTtl(bool hasFailures, int configuredSeconds)
    {
        TimeSpan ttl = TimeSpan.FromSeconds(configuredSeconds);
        return hasFailures && ttl > FailureSnapshotTtl ? FailureSnapshotTtl : ttl;
    }

    private List<(AccessLevel Level, EffectiveLogin Login)> ConfiguredLevels(string serverAlias, NamedServerOptions server)
    {
        var levels = new List<(AccessLevel, EffectiveLogin)>();
        foreach (AccessLevel level in LevelLogins.Levels)
        {
            if (LevelLogins.Resolve(_options, serverAlias, server, level) is { } login)
            {
                levels.Add((level, login));
            }
        }

        return levels;
    }

    private async Task<Snapshot> GetSnapshotAsync(string serverAlias, NamedServerOptions server, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(serverAlias, out Snapshot? cached))
        {
            return cached;
        }

        // One load per server: concurrent callers wait for it and then read the cached snapshot.
        SemaphoreSlim gate = _loadGates.GetOrAdd(serverAlias, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _cache.GetOrLoadAsync(
                serverAlias,
                token => LoadSnapshotAsync(serverAlias, server, token),
                snapshot => GetSnapshotTtl(snapshot.HasFailures, _options.Discovery.CacheTtlSeconds),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Snapshot> LoadSnapshotAsync(string serverAlias, NamedServerOptions server, CancellationToken cancellationToken)
    {
        var configured = ConfiguredLevels(serverAlias, server);
        var results = await Task.WhenAll(configured.Select(entry =>
            LoadLevelAsync(serverAlias, entry.Level, entry.Login, cancellationToken))).ConfigureAwait(false);

        var failures = new Dictionary<AccessLevel, LevelFailure>();
        var grantedByName = new Dictionary<string, HashSet<AccessLevel>>(StringComparer.OrdinalIgnoreCase);
        var rawNames = new HashSet<string>(StringComparer.Ordinal);
        foreach ((AccessLevel level, LevelDatabases? databases, LevelFailure? failure) in results)
        {
            if (failure is not null || databases is null)
            {
                failures[level] = failure!;
                continue;
            }

            foreach (string name in databases.Names)
            {
                rawNames.Add(name);
                if (!grantedByName.TryGetValue(name, out HashSet<AccessLevel>? granted))
                {
                    grantedByName[name] = granted = [];
                }

                granted.Add(level);
            }
        }

        AccessLevel[] failedLevels = [.. failures.Keys];
        var levelsByName = new Dictionary<string, AccessLevel>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, HashSet<AccessLevel> granted) in grantedByName)
        {
            levelsByName[name] = TargetAccessPolicy.Combine(granted, failedLevels);
        }

        return new Snapshot(levelsByName, rawNames, failures, configured.Count);
    }

    private async Task<(AccessLevel Level, LevelDatabases? Databases, LevelFailure? Failure)> LoadLevelAsync(
        string serverAlias, AccessLevel level, EffectiveLogin login, CancellationToken cancellationToken)
    {
        try
        {
            LevelDatabases databases = await _source.LoadAsync(serverAlias, level, cancellationToken).ConfigureAwait(false);
            if (databases.IsSysAdmin)
            {
                _logger.LogWarning(
                    "The login at {SettingsPath} is a member of the sysadmin server role and can access every database, regardless of the permissions granted for the {Level} level. Use a dedicated login with limited permissions.",
                    login.SettingsPath, level);
            }

            return (level, databases, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            (SqlToAiError error, string failureType) = MapFailure(exception, serverAlias, level);
            _logger.LogWarning(
                "Database discovery failed for the login at {SettingsPath} ({FailureType}); the {Level} level grants no databases until it succeeds.",
                login.SettingsPath, failureType, level);
            return (level, null, new LevelFailure(error));
        }
    }

    private static (SqlToAiError Error, string FailureType) MapFailure(Exception exception, string serverAlias, AccessLevel level)
    {
        string serverPath = $"SqlToAi:Servers:{serverAlias}";
        if (exception is PrimaryConnectionException connectionException)
        {
            string type = connectionException.IsTlsFailure
                ? "TLS/certificate connection failure"
                : connectionException.Error.Code == SqlToAiError.TimeoutCode
                    ? "SQL connection timeout"
                    : "SQL connection failure";
            return (connectionException.Error, type);
        }

        if (SqlToAiErrorMapper.IsTimeoutException(exception) || SqlToAiErrorMapper.IsTlsException(exception))
        {
            SqlToAiError mapped = SqlToAiErrorMapper.MapException(exception);
            string type = mapped.Code == SqlToAiError.TimeoutCode ? "SQL catalog query timeout" : "TLS/certificate failure";
            return (mapped with { Message = $"{mapped.Message} Settings: {serverPath}." }, type);
        }

        string category = SqlToAiErrorMapper.GetSafeConnectionFailureCategory(exception);
        return (
            SqlToAiError.InfrastructureError(
                $"{serverPath} database discovery failed for the {level} login. Check that the login can query sys.databases."),
            category);
    }
}
