using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IEnvironmentService
{
    Task<Result<DatabaseEnvironmentResult>> GetEnvironmentAsync(string databaseName, CancellationToken cancellationToken = default);

    Task<Result<DatabaseEnvironmentResult>> GetEnvironmentAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);
}
