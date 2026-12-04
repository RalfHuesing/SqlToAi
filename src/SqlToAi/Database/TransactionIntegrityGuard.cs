using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SqlToAi.Domain;

namespace SqlToAi.Database;

// Defense in depth independent of keyword checks: on non-write-allowed databases any @@TRANCOUNT change
// (e.g. a COMMIT hidden in dynamic SQL) is a violation, and the query's result is not trusted.
internal static class TransactionIntegrityGuard
{
    private static readonly Action<ILogger, string, Exception?> LogViolation =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(2, "TransactionIntegrityViolation"),
            "Transaction integrity violation for database {Database}: the ambient transaction's state changed unexpectedly during query execution (possible read-only guard bypass). The result was discarded and no commit was performed.");

    private static readonly Action<ILogger, string, Exception?> LogRollbackAfterViolationFailed =
        LoggerMessage.Define<string>(
            LogLevel.Debug,
            new EventId(3, "RollbackAfterIntegrityViolationFailed"),
            "Rollback after a transaction-integrity violation failed for database {Database} — expected when the ambient transaction no longer exists.");

    public static async Task<int> GetTranCountAsync(DbConnection connection, DbTransaction transaction, int commandTimeout, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@TRANCOUNT";
        command.CommandTimeout = commandTimeout;
        command.Transaction = transaction;
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public static Task<Result<QueryExecutionResult>> RejectViolationAsync(
        ILogger logger, string databaseName, DbTransaction transaction, int commandTimeout) =>
        RejectViolationAsync<QueryExecutionResult>(logger, databaseName, transaction, commandTimeout);

    public static async Task<Result<T>> RejectViolationAsync<T>(
        ILogger logger, string databaseName, DbTransaction transaction, int commandTimeout)
    {
        LogViolation(logger, databaseName, null);
        try
        {
            await DatabaseCleanup.RollbackAsync(transaction, commandTimeout, logger);
        }
        catch (Exception rollbackEx)
        {
            // Expected in this anomaly path: the ambient transaction may already be gone (e.g.
            // committed server-side by the statement itself). Logged at Debug so it never masks
            // the Error above, and deliberately not rethrown — that would replace the
            // integrity-violation error below with a confusing "no transaction" exception.
            LogRollbackAfterViolationFailed(logger, databaseName, rollbackEx);
        }

        return SqlToAiError.QueryError(
            "Transaction state was altered during query execution (a possible read-only guard bypass); the operation was rejected and no data was returned.");
    }
}
