using SqlToAi.Domain;

namespace SqlToAi.Security;

public sealed class AccessLevelProvider(IDatabaseAccessCatalog catalog) : IAccessLevelProvider
{
    public Task<Result<TargetAccess>> GetTargetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default) =>
        catalog.GetAccessAsync(target, cancellationToken);
}
