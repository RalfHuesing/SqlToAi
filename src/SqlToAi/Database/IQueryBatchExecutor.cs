using System.Data.Common;
using SqlToAi.Domain;

namespace SqlToAi.Database;

// Every caller resolves the qualified target once and passes the immutable context here, so token and rule operations
// always use the scoped target-aware APIs. LoginLevel is the login of the executing connection; rule lookups reuse it.
internal sealed record QueryBatchExecutionArgs(
    DbConnection Connection,
    DbTransaction? Transaction,
    string DatabaseName,
    string Query,
    int RowLimit,
    bool Anonymize,
    object? Parameters,
    DatabaseTargetContext Target,
    AccessLevel LoginLevel);

internal interface IQueryBatchExecutor
{
    Task<Result<QueryExecutionResult>> ExecuteBatchAsync(
        QueryBatchExecutionArgs args,
        CancellationToken cancellationToken = default);
}
