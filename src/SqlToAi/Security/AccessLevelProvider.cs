using SqlToAi.Domain;

namespace SqlToAi.Security;

public sealed class AccessLevelProvider(IDatabaseAccessCatalog catalog) : IAccessLevelProvider
{
    public async Task<Result<AccessLevel>> GetTargetAccessLevelAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
    {
        Result<TargetAccess> access = await catalog.GetAccessAsync(target, cancellationToken).ConfigureAwait(false);
        return access.IsFailure ? access.Error : access.Value.Level;
    }
}
