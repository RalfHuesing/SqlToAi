using SqlToAi.Domain;

namespace SqlToAi.Security;

public interface IAccessLevelProvider
{
    Task<Result<AccessLevel>> GetTargetAccessLevelAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);
}
