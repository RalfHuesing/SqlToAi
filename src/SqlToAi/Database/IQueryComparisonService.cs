using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IQueryComparisonService
{
    Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        QueryComparisonArgs args,
        CancellationToken cancellationToken = default);

    Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        string databaseName,
        string queryA,
        string queryB,
        CancellationToken cancellationToken = default);

    Task<Result<QueryComparisonResult>> CompareQueriesAsync(DatabaseTargetContext target, QueryComparisonArgs args, CancellationToken cancellationToken = default);
}
