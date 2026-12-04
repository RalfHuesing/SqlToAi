using SqlToAi.Domain;

namespace SqlToAi.Security;

public sealed record TargetAccess(AccessLevel Level, string? LoginSettingsPath);

public interface IDatabaseAccessCatalog
{
    Task<Result<TargetAccess>> GetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<string>>> ListDatabasesAsync(string serverAlias, CancellationToken cancellationToken = default);
}
