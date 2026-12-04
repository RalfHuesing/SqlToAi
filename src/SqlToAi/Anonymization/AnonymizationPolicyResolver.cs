using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

/// <summary>
/// Implements <see cref="IAnonymizationPolicyResolver"/> by composing database access level requirements,
/// global configuration, and the central rule exclusions that <see cref="Anonymizer"/> and
/// <see cref="Database.QueryExecutionService"/> apply at query time, so schema tools can annotate
/// columns identically before a query is ever run.
/// </summary>
public sealed class AnonymizationPolicyResolver : IAnonymizationPolicyResolver
{
    private readonly SqlToAiOptions _options;
    private readonly IAnonymizationRuleProvider _ruleProvider;

    /// <summary>Initializes a new instance of the <see cref="AnonymizationPolicyResolver"/> class.</summary>
    public AnonymizationPolicyResolver(
        IOptions<SqlToAiOptions> options,
        IAnonymizationRuleProvider ruleProvider)
    {
        _options = options.Value;
        _ruleProvider = ruleProvider;
    }

    /// <inheritdoc/>
    public async Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, AccessLevel accessLevel, string tableName, string columnName, CancellationToken cancellationToken = default)
    {
        if (!_options.Anonymizer.Enabled || !accessLevel.RequiresAnonymization())
        {
            return false;
        }

        return !await _ruleProvider.IsExcludedAsync(target, string.Empty, tableName, columnName, cancellationToken, accessLevel);
    }

    /// <inheritdoc/>
    public async Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, AccessLevel accessLevel, SchemaObjectIdentity identity, string columnName, CancellationToken cancellationToken = default)
    {
        if (!_options.Anonymizer.Enabled || !accessLevel.RequiresAnonymization())
        {
            return false;
        }

        return !await _ruleProvider.IsExcludedAsync(
            target, identity.SchemaName, identity.ObjectName, columnName, cancellationToken, accessLevel);
    }

    /// <inheritdoc/>
    public bool IsTokenizationActive => _options.Anonymizer.Tokenization.IsUsable;
}
