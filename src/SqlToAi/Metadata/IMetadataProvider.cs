using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Metadata;

public interface IMetadataProvider
{
    // The default level None has no login, so a forgotten level fails the lookup and returns no descriptions.
    Task<string?> GetTableDescriptionAsync(DatabaseTargetContext target, SchemaObjectIdentity identity, CancellationToken cancellationToken = default, AccessLevel accessLevel = AccessLevel.None);

    Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsAsync(DatabaseTargetContext target, SchemaObjectIdentity identity, CancellationToken cancellationToken = default, AccessLevel accessLevel = AccessLevel.None);

    Task<string?> GetTableDescriptionAsync(DatabaseTargetContext target, string tableName, CancellationToken cancellationToken = default, AccessLevel accessLevel = AccessLevel.None)
        => GetTableDescriptionAsync(target, new SchemaObjectIdentity(0, "dbo", tableName, SchemaObjectKind.Table), cancellationToken, accessLevel);

    Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsAsync(DatabaseTargetContext target, string tableName, CancellationToken cancellationToken = default, AccessLevel accessLevel = AccessLevel.None)
        => GetColumnDescriptionsAsync(target, new SchemaObjectIdentity(0, "dbo", tableName, SchemaObjectKind.Table), cancellationToken, accessLevel);
}
