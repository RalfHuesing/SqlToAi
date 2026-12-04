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

    private sealed class Snapshot(
        IReadOnlyDictionary<string, TargetAccess> accessByName,
        IReadOnlyCollection<string> rawNames,
        IReadOnlyDictionary<AccessLevel, SqlToAiError> failures,
        int configuredLevelCount)
    {
        public IReadOnlyDictionary<string, TargetAccess> AccessByName { get; } = accessByName;

        public IReadOnlyCollection<string> RawNames { get; } = rawNames;

        public IReadOnlyDictionary<AccessLevel, SqlToAiError> Failures { get; } = failures;

        public bool HasFailures => Failures.Count > 0;

        public bool AllFailed => configuredLevelCount > 0 && Failures.Count == configuredLevelCount;

        // The most restrictive failed level first: it is the one most likely to explain a denial.
        public (AccessLevel Level, SqlToAiError Error) FirstFailure
        {
            get
            {
                AccessLevel level = LevelLogins.Levels.First(Failures.ContainsKey);
                return (level, Failures[level]);
            }
        }
    }

    private readonly SqlToAiOptions _options;
    private readonly DatabaseTargetResolver _targets;
    private readonly ILevelDatabaseSource _source;
    private readonly ILogger<DatabaseAccessCatalog> _logger;
    private readonly TtlCache<string, Snapshot> _cache = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _loadGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Alias, AccessLevel Level, string Kind), byte> _logged = new();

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
            || TargetAccessPolicy.IsExcluded(server, target.DatabaseName))
        {
            return TargetAccess.None;
        }

        var configured = ConfiguredLevels(target.ServerAlias, server);
        if (configured.Count == 0)
        {
            return TargetAccess.None;
        }

        Snapshot snapshot = await GetSnapshotAsync(target.ServerAlias, configured, cancellationToken).ConfigureAwait(false);
        if (snapshot.AccessByName.TryGetValue(target.DatabaseName, out TargetAccess? access) && access.Level != AccessLevel.None)
        {
            return access;
        }

        // A failed level may be the one that grants or restricts this database, so the denial names it instead of the generic block.
        if (snapshot.HasFailures)
        {
            (AccessLevel level, SqlToAiError error) = snapshot.FirstFailure;
            return error with
            {
                Message = $"Database '{target.QualifiedName}' is unavailable because database discovery for the {level} level on server '{target.ServerAlias}' failed. {error.Message}"
            };
        }

        return TargetAccess.None;
    }

    public async Task<Result<DatabaseListing>> ListDatabasesAsync(string serverAlias, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Result<string> alias = _targets.ResolveServerAlias(serverAlias);
        if (alias.IsFailure)
        {
            return alias.Error;
        }

        if (!_targets.TryGetServerOptions(alias.Value, out NamedServerOptions? server) || server is null)
        {
            return new DatabaseListing([], null);
        }

        var configured = ConfiguredLevels(alias.Value, server);
        if (configured.Count == 0)
        {
            return new DatabaseListing([],
                $"Note: No level login is configured for server '{alias.Value}', so no databases are available. Configure a login under SqlToAi:Servers:{alias.Value}:Logins or SqlToAi:Logins.");
        }

        Snapshot snapshot = await GetSnapshotAsync(alias.Value, configured, cancellationToken).ConfigureAwait(false);
        if (snapshot.AllFailed)
        {
            return snapshot.FirstFailure.Error;
        }

        IReadOnlyList<string> names = snapshot.RawNames
            .Where(name => !TargetAccessPolicy.IsExcluded(server, name)
                && snapshot.AccessByName.TryGetValue(name, out TargetAccess? access)
                && access.Level != AccessLevel.None)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToList();
        return new DatabaseListing(names, snapshot.HasFailures ? DescribeIncompleteList(alias.Value, configured, snapshot) : null);
    }

    public int Invalidate(string? serverAlias) => serverAlias is null
        ? _cache.Clear()
        : _cache.RemoveWhere(key => string.Equals(key, serverAlias, StringComparison.Ordinal));

    internal static TimeSpan GetSnapshotTtl(bool hasFailures, int configuredSeconds)
    {
        TimeSpan ttl = TimeSpan.FromSeconds(configuredSeconds);
        return hasFailures && ttl > FailureSnapshotTtl ? FailureSnapshotTtl : ttl;
    }

    private static string DescribeIncompleteList(
        string serverAlias, List<(AccessLevel Level, EffectiveLogin Login)> configured, Snapshot snapshot)
    {
        string failed = string.Join(", ", configured
            .Where(entry => snapshot.Failures.ContainsKey(entry.Level))
            .Select(entry => $"{entry.Level} ({entry.Login.SettingsPath})"));
        return $"Note: The list may be incomplete. Database discovery on server '{serverAlias}' failed or was rejected for: {failed}. Databases reachable through these logins are hidden until it succeeds; see the server log.";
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

    private async Task<Snapshot> GetSnapshotAsync(
        string serverAlias, List<(AccessLevel Level, EffectiveLogin Login)> configured, CancellationToken cancellationToken)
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
                token => LoadSnapshotAsync(serverAlias, configured, token),
                snapshot => GetSnapshotTtl(snapshot.HasFailures, _options.Discovery.CacheTtlSeconds),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Snapshot> LoadSnapshotAsync(
        string serverAlias, List<(AccessLevel Level, EffectiveLogin Login)> configured, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(configured.Select(entry =>
            LoadLevelAsync(serverAlias, entry.Level, entry.Login, cancellationToken))).ConfigureAwait(false);

        var failures = new Dictionary<AccessLevel, SqlToAiError>();
        var grantedByName = new Dictionary<string, HashSet<AccessLevel>>(StringComparer.OrdinalIgnoreCase);
        var rawNames = new HashSet<string>(StringComparer.Ordinal);
        foreach ((AccessLevel level, LevelDatabases? databases, SqlToAiError? failure) in results)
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
        var accessByName = new Dictionary<string, TargetAccess>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, HashSet<AccessLevel> granted) in grantedByName)
        {
            accessByName[name] = TargetAccessPolicy.Resolve(granted, failedLevels);
        }

        return new Snapshot(accessByName, rawNames, failures, configured.Count);
    }

    private async Task<(AccessLevel Level, LevelDatabases? Databases, SqlToAiError? Failure)> LoadLevelAsync(
        string serverAlias, AccessLevel level, EffectiveLogin login, CancellationToken cancellationToken)
    {
        try
        {
            LevelDatabases databases = await _source.LoadAsync(serverAlias, level, cancellationToken).ConfigureAwait(false);
            if (!databases.IsServerAdmin)
            {
                return (level, databases, null);
            }

            if (!login.Login.AllowServerAdmin)
            {
                if (_logged.TryAdd((serverAlias, level, "reject"), 0))
                {
                    _logger.LogWarning(
                        "The login at {SettingsPath} is a sysadmin or has CONTROL SERVER and is rejected: it bypasses the database permissions that define the {Level} level. Use a login with limited permissions, or set AllowServerAdmin at that path.",
                        login.SettingsPath, level);
                }

                return (level, null, SqlToAiError.SafetyCheckFailed(
                    $"The {level} login at {login.SettingsPath} is a sysadmin or has CONTROL SERVER, so it bypasses database permissions. Use a login with limited permissions, or set AllowServerAdmin to true at {login.SettingsPath}."));
            }

            if (_logged.TryAdd((serverAlias, level, "allowed"), 0))
            {
                _logger.LogWarning(
                    "The login at {SettingsPath} is a sysadmin or has CONTROL SERVER (AllowServerAdmin is set) and can access every database, regardless of the permissions granted for the {Level} level.",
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
            return (level, null, error);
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
