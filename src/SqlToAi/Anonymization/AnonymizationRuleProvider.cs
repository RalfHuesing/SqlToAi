using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

#pragma warning disable CA1848 // Use the LoggerMessage delegates

public sealed class AnonymizationRuleProvider : IAnonymizationRuleProvider, IRefreshableCache
{
    // Caches are partitioned by canonical server alias plus effective source, so aliases stay distinct owners even on
    // the same endpoint and owners never borrow foreign cached exemptions.
    private sealed record RuleCacheKey(string PolicyOwner, string Endpoint, string SourceDatabase, string RulesTable);

    private readonly IDatabaseConnectionFactory _connectionFactory;
    private readonly SqlToAiOptions _options;
    private readonly ILogger<AnonymizationRuleProvider> _logger;
    private readonly Func<DbConnection>? _dedicatedConnectionFactory;
    private readonly TtlCache<RuleCacheKey, IReadOnlyList<AnonymizationRule>> _cache = new();
    private DatabaseTargetResolver? _targets;

    public AnonymizationRuleProvider(
        IDatabaseConnectionFactory connectionFactory,
        IOptions<SqlToAiOptions> options,
        ILogger<AnonymizationRuleProvider> logger)
        : this(connectionFactory, options, logger, dedicatedConnectionFactory: null)
    {
    }

    // Test seam: replaces the physical connection for dedicated secondary sources.
    internal AnonymizationRuleProvider(
        IDatabaseConnectionFactory connectionFactory,
        IOptions<SqlToAiOptions> options,
        ILogger<AnonymizationRuleProvider> logger,
        Func<DbConnection>? dedicatedConnectionFactory)
    {
        _connectionFactory = connectionFactory;
        _options = options.Value;
        _logger = logger;
        _dedicatedConnectionFactory = dedicatedConnectionFactory;
    }

    public async Task<bool> IsExcludedAsync(
        DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        if (!TryGetOwnerOptions(target.ServerAlias, out NamedServerOptions? ownerServer, out AnonymizationRulesOptions? rules))
        {
            // Unknown owner or absent provider settings: no central-rule exemptions, default masking.
            return false;
        }

        if (!rules.Enabled)
        {
            return false;
        }

        string settingsPath = $"SqlToAi:Servers:{target.ServerAlias}:AnonymizationRules";
        RuleCacheKey cacheKey;
        try
        {
            cacheKey = BuildCacheKey(target, ownerServer, rules);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            // Misconfigured source (e.g. dedicated server without an explicit database):
            // fail-safe to default masking instead of surfacing configuration details.
            string failureType = SqlToAiErrorMapper.GetSafeConnectionFailureCategory(ex);
            _logger.LogError("AnonymizationRules {FailureType} at {SettingsPath} while resolving the rule source; default masking remains active.",
                failureType, settingsPath);
            return false;
        }

        Func<DbConnection> createConnection = () => SecondaryConnectionBuilder.CreateForOwner(
            target, loginLevel, ownerServer, rules, SecondaryConnectionBuilder.AnonymizationRulesApplicationName, _connectionFactory, _dedicatedConnectionFactory);

        IReadOnlyList<AnonymizationRule> activeRules = await _cache.GetOrLoadAsync(
            cacheKey,
            token => LoadRulesFromAsync(createConnection, rules, settingsPath, token),
            TimeSpan.FromSeconds(rules.CacheTtlSeconds),
            cancellationToken);

        AnonymizationRule? match = FindMostSpecificMatch(
            activeRules, target.DatabaseName, schemaName ?? string.Empty, tableName ?? string.Empty, columnName);
        return match is not null && !match.Anonymize;
    }

    public int Invalidate(string? serverAlias) => serverAlias is null
        ? _cache.Clear()
        : _cache.RemoveWhere(key => string.Equals(key.PolicyOwner, serverAlias, StringComparison.Ordinal));

    private async Task<IReadOnlyList<AnonymizationRule>> LoadRulesFromAsync(
        Func<DbConnection> createConnection,
        AnonymizationRulesOptions rules,
        string settingsPath,
        CancellationToken cancellationToken)
    {
        string tableName = rules.TableName;
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return [];
        }

        try
        {
            await using var connection = createConnection();
            await connection.OpenAsync(cancellationToken);

            string? safeTableName = await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<string?>(
                connection, "SELECT QUOTENAME(OBJECT_SCHEMA_NAME(OBJECT_ID(@TableName, 'U'))) + '.' + QUOTENAME(OBJECT_NAME(OBJECT_ID(@TableName, 'U')))",
                static row => row.GetStringOrNull(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(tableName, DbType.String) },
                commandTimeout: rules.CommandTimeoutSeconds);

            if (string.IsNullOrEmpty(safeTableName))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Anonymization rule table {TableName} does not exist.", tableName);
                }
                return [];
            }

            bool hasSchemaPattern = await HasSchemaPatternColumnAsync(connection, rules, cancellationToken);
            string columnList = hasSchemaPattern
                ? "[DatabasePattern], [SchemaPattern], [TablePattern], [ColumnPattern], [Anonymize]"
                : "[DatabasePattern], [TablePattern], [ColumnPattern], [Anonymize]";
            string sql = $"SELECT {columnList} FROM {safeTableName} WHERE [IsActive] = 1";
            var rows = await DatabaseCommandExecutor.QueryAsync<RuleRow>(
                connection, sql,
                ReadRuleRow, cancellationToken, commandTimeout: rules.CommandTimeoutSeconds);

            return rows.Select(r => new AnonymizationRule(r.DatabasePattern, r.SchemaPattern, r.TablePattern, r.ColumnPattern, r.Anonymize)).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string failureType = SqlToAiErrorMapper.GetSafeConnectionFailureCategory(ex);
            _logger.LogError("AnonymizationRules {FailureType} at {SettingsPath} while loading central rules; default masking remains active.",
                failureType, settingsPath);
            return [];
        }
    }

    private RuleCacheKey BuildCacheKey(DatabaseTargetContext target, NamedServerOptions ownerServer, AnonymizationRulesOptions rules)
    {
        ProviderSourceResolution source = SecondaryConnectionBuilder.ResolveSource(
            ownerServer, rules, target.DatabaseName, SecondaryConnectionBuilder.AnonymizationRulesApplicationName);
        return new RuleCacheKey(target.ServerAlias, source.Endpoint, source.SourceDatabase, rules.TableName);
    }

    private bool TryGetOwnerOptions(string serverAlias, out NamedServerOptions ownerServer, out AnonymizationRulesOptions rules)
    {
        ownerServer = new NamedServerOptions();
        rules = new AnonymizationRulesOptions();
        if (DatabaseTargetParser.IsValidAlias(serverAlias)
            && Targets().TryGetServerOptions(serverAlias, out NamedServerOptions? resolved)
            && resolved is not null)
        {
            ownerServer = resolved;
            rules = resolved.AnonymizationRules;
            return true;
        }

        return false;
    }

    private DatabaseTargetResolver Targets() => _targets ??= new DatabaseTargetResolver(_options);

    private async Task<bool> HasSchemaPatternColumnAsync(DbConnection connection, AnonymizationRulesOptions rules, CancellationToken cancellationToken)
    {
        const string checkSql = "SELECT CASE WHEN COL_LENGTH(@TableName, 'SchemaPattern') IS NOT NULL THEN 1 ELSE 0 END";
        return await DatabaseCommandExecutor.QueryFirstOrDefaultAsync<bool>(
            connection, checkSql,
                static row => row.GetBoolean(0), cancellationToken,
                parameters: new Dictionary<string, object?> { ["TableName"] = new SqlParameterValue(rules.TableName, DbType.String) },
                commandTimeout: rules.CommandTimeoutSeconds);
    }

    // A rule dominates another when it is at least as specific in all four dimensions and more specific in one. Among
    // non-dominated rules, protective rules win; weighted specificity is the deterministic final tie-break.
    private static AnonymizationRule? FindMostSpecificMatch(
        IReadOnlyList<AnonymizationRule> rules, string databaseName, string schemaName, string tableName, string columnName)
    {
        var matches = GetMatchingRulesWithScores(rules, databaseName, schemaName, tableName, columnName);
        if (matches.Count == 0)
        {
            return null;
        }

        var nonDominated = GetNonDominated(matches);
        if (nonDominated.Count == 1)
        {
            return nonDominated[0].Rule;
        }

        var protectiveCandidates = nonDominated.Where(m => m.Rule.Anonymize).ToList();
        var tieBreakCandidates = protectiveCandidates.Count > 0 ? protectiveCandidates : nonDominated;

        return tieBreakCandidates.Count == 1
            ? tieBreakCandidates[0].Rule
            : tieBreakCandidates.OrderByDescending(m => WeightedScore(m.Scores)).First().Rule;
    }

    private static List<(AnonymizationRule Rule, int[] Scores)> GetMatchingRulesWithScores(
        IReadOnlyList<AnonymizationRule> rules, string databaseName, string schemaName, string tableName, string columnName)
    {
        var matches = new List<(AnonymizationRule Rule, int[] Scores)>();

        foreach (var rule in rules)
        {
            if (!IsFullMatch(rule, databaseName, schemaName, tableName, columnName))
            {
                continue;
            }

            int[] scores =
            [
                LikePatternMatcher.SpecificityScore(rule.DatabasePattern),
                LikePatternMatcher.SpecificityScore(rule.SchemaPattern),
                LikePatternMatcher.SpecificityScore(rule.TablePattern),
                LikePatternMatcher.SpecificityScore(rule.ColumnPattern),
            ];
            matches.Add((rule, scores));
        }

        return matches;
    }

    private static bool IsFullMatch(AnonymizationRule rule, string databaseName, string schemaName, string tableName, string columnName) =>
        LikePatternMatcher.IsMatch(databaseName, rule.DatabasePattern) &&
        LikePatternMatcher.IsMatch(schemaName, rule.SchemaPattern) &&
        LikePatternMatcher.IsMatch(tableName, rule.TablePattern) &&
        LikePatternMatcher.IsMatch(columnName, rule.ColumnPattern);

    private static List<(AnonymizationRule Rule, int[] Scores)> GetNonDominated(
        List<(AnonymizationRule Rule, int[] Scores)> matches)
    {
        var nonDominated = new List<(AnonymizationRule Rule, int[] Scores)>();
        for (int i = 0; i < matches.Count; i++)
        {
            if (!IsDominatedByAnother(matches, i))
            {
                nonDominated.Add(matches[i]);
            }
        }

        return nonDominated;
    }

    private static bool IsDominatedByAnother(List<(AnonymizationRule Rule, int[] Scores)> matches, int index)
    {
        for (int j = 0; j < matches.Count; j++)
        {
            if (j != index && Dominates(matches[j].Scores, matches[index].Scores))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Dominates(int[] x, int[] y)
    {
        bool strictlyGreaterInSomeDimension = false;
        for (int i = 0; i < x.Length; i++)
        {
            if (x[i] < y[i])
            {
                return false;
            }
            if (x[i] > y[i])
            {
                strictlyGreaterInSomeDimension = true;
            }
        }
        return strictlyGreaterInSomeDimension;
    }

    // Weights apply only to the final tie-break between equally protective, non-dominated rules.
    private const int DatabaseDimensionWeight = 1000;
    private const int SchemaDimensionWeight = 100;
    private const int TableDimensionWeight = 10;

    private static int WeightedScore(int[] scores) =>
        (scores[0] * DatabaseDimensionWeight)
        + (scores[1] * SchemaDimensionWeight)
        + (scores[2] * TableDimensionWeight)
        + scores[3];

    private sealed class RuleRow
    {
        public string DatabasePattern { get; init; } = "%";
        public string SchemaPattern { get; init; } = "%";
        public string TablePattern { get; init; } = "%";
        public string ColumnPattern { get; init; } = string.Empty;
        public bool Anonymize { get; init; }
    }

    private static RuleRow ReadRuleRow(DatabaseRow row) => new()
    {
        DatabasePattern = row.GetString("DatabasePattern", "%"),
        SchemaPattern = row.GetString("SchemaPattern", "%"),
        TablePattern = row.GetString("TablePattern", "%"),
        ColumnPattern = row.GetString("ColumnPattern"),
        Anonymize = row.GetBoolean("Anonymize")
    };
}
