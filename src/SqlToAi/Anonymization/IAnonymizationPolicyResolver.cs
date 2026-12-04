using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public interface IAnonymizationPolicyResolver
{
    Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, AccessLevel accessLevel, SchemaObjectIdentity identity, string columnName, CancellationToken cancellationToken = default)
        => WillAnonymizeAsync(target, accessLevel, identity.DisplayName, columnName, cancellationToken);

    Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, AccessLevel accessLevel, string tableName, string columnName, CancellationToken cancellationToken = default);

    bool IsTokenizationActive { get; }
}
