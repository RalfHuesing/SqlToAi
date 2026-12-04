using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Anonymization;

// The level in access decides whether anonymization applies; its login level is the login used for the rule lookup.
public interface IAnonymizationPolicyResolver
{
    Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, TargetAccess access, SchemaObjectIdentity identity, string columnName, CancellationToken cancellationToken = default)
        => WillAnonymizeAsync(target, access, identity.DisplayName, columnName, cancellationToken);

    Task<bool> WillAnonymizeAsync(DatabaseTargetContext target, TargetAccess access, string tableName, string columnName, CancellationToken cancellationToken = default);

    bool IsTokenizationActive { get; }
}
