using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IShowplanExecutionService
{
    Task<Result<string>> ExecuteShowplanAsync(
        DatabaseTargetContext target,
        AccessLevel accessLevel,
        string query,
        object? parameters = null,
        CancellationToken cancellationToken = default);
}
