using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Anonymization;

// Composes the access level, the global setting and the central rule exclusions the same way query execution does, so
// schema tools annotate columns identically before a query is run.
public sealed class AnonymizationPolicyResolver : IAnonymizationPolicyResolver
{
    private readonly SqlToAiOptions _options;
    private readonly IAnonymizationRuleProvider _ruleProvider;

    public AnonymizationPolicyResolver(
        IOptions<SqlToAiOptions> options,
        IAnonymizationRuleProvider ruleProvider)
    {
        _options = options.Value;
        _ruleProvider = ruleProvider;
    }

    public async Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, TargetAccess access, string tableName, string columnName, CancellationToken cancellationToken = default)
    {
        if (!_options.Anonymizer.Enabled || !access.Level.RequiresAnonymization())
        {
            return false;
        }

        return !await _ruleProvider.IsExcludedAsync(target, access.LoginLevel, string.Empty, tableName, columnName, cancellationToken);
    }

    public async Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, TargetAccess access, SchemaObjectIdentity identity, string columnName, CancellationToken cancellationToken = default)
    {
        if (!_options.Anonymizer.Enabled || !access.Level.RequiresAnonymization())
        {
            return false;
        }

        return !await _ruleProvider.IsExcludedAsync(
            target, access.LoginLevel, identity.SchemaName, identity.ObjectName, columnName, cancellationToken);
    }

    public bool IsTokenizationActive => _options.Anonymizer.Tokenization.IsUsable;
}
