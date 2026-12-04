using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public interface IAnonymizationRuleProvider
{
    // loginLevel selects the login for a rule table that is read through the target's own endpoint.
    Task<bool> IsExcludedAsync(
        DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName,
        CancellationToken cancellationToken = default);
}
