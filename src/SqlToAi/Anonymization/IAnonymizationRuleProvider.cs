using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public interface IAnonymizationRuleProvider
{
    // The default level None has no login, so a forgotten level fails the lookup and masking stays active.
    Task<bool> IsExcludedAsync(
        DatabaseTargetContext target, string schemaName, string tableName, string columnName,
        CancellationToken cancellationToken = default, AccessLevel accessLevel = AccessLevel.None);
}
