using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Metadata;

// loginLevel selects the login for a metadata source that is read through the target's own endpoint.
public interface IMetadataProvider
{
    Task<string?> GetTableDescriptionAsync(DatabaseTargetContext target, AccessLevel loginLevel, SchemaObjectIdentity identity, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsAsync(DatabaseTargetContext target, AccessLevel loginLevel, SchemaObjectIdentity identity, CancellationToken cancellationToken = default);

    Task<string?> GetTableDescriptionAsync(DatabaseTargetContext target, AccessLevel loginLevel, string tableName, CancellationToken cancellationToken = default)
        => GetTableDescriptionAsync(target, loginLevel, new SchemaObjectIdentity(0, "dbo", tableName, SchemaObjectKind.Table), cancellationToken);

    Task<IReadOnlyDictionary<string, string>> GetColumnDescriptionsAsync(DatabaseTargetContext target, AccessLevel loginLevel, string tableName, CancellationToken cancellationToken = default)
        => GetColumnDescriptionsAsync(target, loginLevel, new SchemaObjectIdentity(0, "dbo", tableName, SchemaObjectKind.Table), cancellationToken);
}
