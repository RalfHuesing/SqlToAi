using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IQueryExecutionService
{
    Task<Result<QueryExecutionResult>> ExecuteQueryAsync(
        string databaseName,
        string query,
        int? requestedRowLimit,
        CancellationToken cancellationToken = default);

    Task<Result<QueryExecutionResult>> ExecuteQueryAsync(
        string databaseName,
        string query,
        int? requestedRowLimit,
        object? parameters,
        CancellationToken cancellationToken = default);
}
