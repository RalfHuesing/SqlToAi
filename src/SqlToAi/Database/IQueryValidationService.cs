using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IQueryValidationService
{
    Task<Result<string>> ValidateQueryAsync(
        string databaseName,
        string query,
        CancellationToken cancellationToken = default);

    Task<Result<string>> ValidateQueryAsync(
        string databaseName,
        string query,
        object? parameters,
        CancellationToken cancellationToken = default);
}
