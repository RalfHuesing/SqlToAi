using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IShowplanExecutionService
{
    Task<Result<string>> ExecuteShowplanAsync(
        DatabaseTargetContext target,
        AccessLevel loginLevel,
        string query,
        object? parameters = null,
        CancellationToken cancellationToken = default);
}
