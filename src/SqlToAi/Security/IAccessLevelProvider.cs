using SqlToAi.Domain;

namespace SqlToAi.Security;

public interface IAccessLevelProvider
{
    Task<Result<TargetAccess>> GetTargetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);
}
