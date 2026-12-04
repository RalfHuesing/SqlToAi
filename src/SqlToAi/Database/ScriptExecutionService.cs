using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Domain;

namespace SqlToAi.Database;

internal sealed class ScriptExecutionService : IScriptExecutionService
{
    private static readonly Action<ILogger, string, Exception?> LogScriptFailed =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(4, "ScriptExecutionFailed"),
            "Script execution failed for database {Database}.");

    private readonly IDatabaseConnectionFactory _connectionFactory;
    private readonly IQuerySafetyValidator _querySafetyValidator;
    private readonly IQueryBatchExecutor _batchExecutor;
    private readonly IQueryTokenResolver? _tokenResolver;
    private readonly DatabaseTargetResolver _targets;
    private readonly QueryExecutionOptions _options;
    private readonly ILogger<ScriptExecutionService> _logger;

    public ScriptExecutionService(
        IDatabaseConnectionFactory connectionFactory,
        IQuerySafetyValidator querySafetyValidator,
        IQueryBatchExecutor batchExecutor,
        IOptions<SqlToAiOptions> options,
        ILogger<ScriptExecutionService> logger,
        IQueryTokenResolver? tokenResolver = null)
    {
        _connectionFactory = connectionFactory;
        _querySafetyValidator = querySafetyValidator;
        _batchExecutor = batchExecutor;
        _tokenResolver = tokenResolver;
        _targets = new DatabaseTargetResolver(options.Value);
        _options = options.Value.QueryExecution;
        _logger = logger;
    }

    public async Task<ScriptExecutionReport> ExecuteAsync(
        ScriptExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        // Resolved before any other work, even for an empty script, so a bad target never opens a connection.
        var targetResult = _targets.Resolve(request.DatabaseName);
        if (targetResult.IsFailure)
        {
            return BuildTargetResolutionFailureReport(request, targetResult.Error);
        }
        DatabaseTargetContext target = targetResult.Value;

        IReadOnlyList<SqlBatch> batches = SqlScriptBatchSplitter.Split(request.ScriptFile.Text);
        if (batches.Count == 0)
        {
            return BuildEmptyScriptReport(request, target);
        }

        ScriptTransactionMode mode = ScriptTransactionMode.NotStarted;
        bool anonymized = false;
        try
        {
            ScriptPreflightResult preflight = await PreflightAsync(
                target,
                batches,
                request.UseTransaction,
                cancellationToken).ConfigureAwait(false);
            if (preflight.Error is not null)
            {
                return BuildPreflightFailureReport(request, target, batches, preflight);
            }

            QuerySafetyCheckResult safety = preflight.Safety!;
            anonymized = safety.AccessLevel.RequiresAnonymization();
            mode = ResolveTransactionMode(safety, request.UseTransaction);
            ScriptExecutionOutcome outcome = mode == ScriptTransactionMode.ReadWriteProviderAutocommit
                ? await ExecuteWithoutTransactionAsync(request, target, batches, safety, cancellationToken)
                    .ConfigureAwait(false)
                : await ExecuteWithTransactionAsync(request, target, batches, safety, cancellationToken)
                    .ConfigureAwait(false);

            return ScriptExecutionReportFactory.BuildReport(new ScriptExecutionReportInput(
                request.ScriptFile,
                target.QualifiedName,
                mode,
                outcome.Batches,
                outcome.Error));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildUnexpectedFailureReport(request, target, batches, mode, anonymized, ex);
        }
    }

    private static ScriptExecutionReport BuildTargetResolutionFailureReport(
        ScriptExecutionRequest request,
        SqlToAiError error)
    {
        return ScriptExecutionReportFactory.BuildReport(new ScriptExecutionReportInput(
            request.ScriptFile,
            request.DatabaseName,
            ScriptTransactionMode.NotStarted,
            [],
            error));
    }

    private static ScriptExecutionReport BuildEmptyScriptReport(
        ScriptExecutionRequest request,
        DatabaseTargetContext target)
    {
        return ScriptExecutionReportFactory.BuildReport(new ScriptExecutionReportInput(
            request.ScriptFile,
            target.QualifiedName,
            ScriptTransactionMode.NotStarted,
            [],
            SqlToAiError.InvalidParameters("SQL script must contain at least one batch.")));
    }

    private static ScriptExecutionReport BuildPreflightFailureReport(
        ScriptExecutionRequest request,
        DatabaseTargetContext target,
        IReadOnlyList<SqlBatch> batches,
        ScriptPreflightResult preflight)
    {
        SqlToAiError error = preflight.Error!;
        return ScriptExecutionReportFactory.BuildReport(new ScriptExecutionReportInput(
            request.ScriptFile,
            target.QualifiedName,
            ScriptTransactionMode.NotStarted,
            ScriptExecutionReportFactory.BuildFailureBatches(batches, preflight.FailedBatchNumber, error),
            error));
    }

    private ScriptExecutionReport BuildUnexpectedFailureReport(
        ScriptExecutionRequest request,
        DatabaseTargetContext target,
        IReadOnlyList<SqlBatch> batches,
        ScriptTransactionMode mode,
        bool anonymized,
        Exception exception)
    {
        LogScriptFailed(_logger, target.QualifiedName, exception);
        SqlToAiError error = SqlToAiErrorMapper.MapQueryException(exception, anonymized);
        return ScriptExecutionReportFactory.BuildReport(new ScriptExecutionReportInput(
            request.ScriptFile,
            target.QualifiedName,
            mode,
            ScriptExecutionReportFactory.BuildFailureBatches(batches, null, error),
            error));
    }

    private async Task<ScriptExecutionOutcome> ExecuteWithoutTransactionAsync(
        ScriptExecutionRequest request,
        DatabaseTargetContext target,
        IReadOnlyList<SqlBatch> batches,
        QuerySafetyCheckResult safety,
        CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateTargetConnection(target, safety.LoginLevel);
        await PrimaryConnection.OpenTargetAsync(connection, target, safety.LoginLevel, cancellationToken).ConfigureAwait(false);
        var args = new QueryBatchExecutionArgs(
            connection,
            null,
            target.QualifiedName,
            string.Empty,
            ResolveRowLimit(request.RequestedRowLimit),
            safety.AccessLevel.RequiresAnonymization(),
            request.Parameters,
            target,
            safety.LoginLevel);
        var context = new ScriptTransactionContext(args, safety.IsWriteAllowed, false, 0);
        return await ExecuteBatchesAsync(batches, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScriptPreflightResult> PreflightAsync(
        DatabaseTargetContext target,
        IReadOnlyList<SqlBatch> batches,
        bool useTransaction,
        CancellationToken cancellationToken)
    {
        QuerySafetyCheckResult? firstOutcome = null;
        var validatedBatches = new HashSet<SqlBatch>();
        for (int index = 0; index < batches.Count; index++)
        {
            SqlBatch batch = batches[index];
            if (!validatedBatches.Add(batch))
            {
                continue;
            }

            var safetyResult = await _querySafetyValidator
                .ValidateTargetBatchSafetyAsync(target, batch.Text, cancellationToken)
                .ConfigureAwait(false);
            if (safetyResult.IsFailure)
            {
                return new ScriptPreflightResult(null, index + 1, safetyResult.Error);
            }

            if ((useTransaction || !safetyResult.Value.IsWriteAllowed)
                && SqlExecutionControlGuard.Validate(batch.Text, validationOnly: false) is { } controlError)
            {
                return new ScriptPreflightResult(null, index + 1, controlError);
            }

            // Every batch runs on one connection, so all batches must be validated at the same level.
            if (firstOutcome is not null
                && (safetyResult.Value.AccessLevel != firstOutcome.AccessLevel || safetyResult.Value.LoginLevel != firstOutcome.LoginLevel))
            {
                return new ScriptPreflightResult(
                    null,
                    index + 1,
                    SqlToAiError.SafetyCheckFailed(
                        $"The access level of '{target.QualifiedName}' changed while the script was validated. Retry the request."));
            }

            firstOutcome ??= safetyResult.Value;
        }

        return firstOutcome is null
            ? new ScriptPreflightResult(
                null,
                null,
                SqlToAiError.InvalidParameters("SQL script must contain at least one batch."))
            : new ScriptPreflightResult(firstOutcome, null, null);
    }

    private async Task<ScriptExecutionOutcome> ExecuteWithTransactionAsync(
        ScriptExecutionRequest request,
        DatabaseTargetContext target,
        IReadOnlyList<SqlBatch> batches,
        QuerySafetyCheckResult safety,
        CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateTargetConnection(target, safety.LoginLevel);
        await PrimaryConnection.OpenTargetAsync(connection, target, safety.LoginLevel, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        ScriptExecutionOutcome? outcome = null;
        bool rollbackAttempted = false;

        try
        {
            int baselineTranCount = await TransactionIntegrityGuard
                .GetTranCountAsync(connection, transaction, _options.CommandTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            var args = new QueryBatchExecutionArgs(
                connection,
                transaction,
                target.QualifiedName,
                string.Empty,
                ResolveRowLimit(request.RequestedRowLimit),
                safety.AccessLevel.RequiresAnonymization(),
                request.Parameters,
                target,
                safety.LoginLevel);
            var context = new ScriptTransactionContext(args, safety.IsWriteAllowed, true, baselineTranCount);
            outcome = await ExecuteBatchesAsync(batches, context, cancellationToken).ConfigureAwait(false);
            if (outcome.Error is not null)
            {
                return outcome;
            }

            if (context.WriteAllowed)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                rollbackAttempted = true;
                await DatabaseCleanup.RollbackAsync(transaction, _options.CommandTimeoutSeconds, _logger).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return outcome;
        }
        catch (OperationCanceledException)
        {
            if (!rollbackAttempted)
                await DatabaseCleanup.RollbackAsync(transaction, _options.CommandTimeoutSeconds, _logger, preservePrimaryFailure: true).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            if (!rollbackAttempted)
                await DatabaseCleanup.RollbackAsync(transaction, _options.CommandTimeoutSeconds, _logger, preservePrimaryFailure: true).ConfigureAwait(false);
            LogScriptFailed(_logger, target.QualifiedName, ex);
            SqlToAiError mapped = SqlToAiErrorMapper.MapQueryException(ex, safety.AccessLevel.RequiresAnonymization());
            IReadOnlyList<ScriptBatchReport> reports = outcome?.Batches
                ?? ScriptExecutionReportFactory.BuildFailureBatches(
                    batches, null, safety.AccessLevel.RequiresAnonymization() ? mapped : SqlToAiError.QueryError(ex.Message));
            return new ScriptExecutionOutcome(reports, mapped);
        }
    }

    private async Task<ScriptExecutionOutcome> ExecuteBatchesAsync(
        IReadOnlyList<SqlBatch> batches,
        ScriptTransactionContext context,
        CancellationToken cancellationToken)
    {
        var reports = new List<ScriptBatchReport>(batches.Count);
        for (int index = 0; index < batches.Count; index++)
        {
            SqlBatch batch = batches[index];
            BatchExecutionOutcome batchOutcome = await ExecuteBatchRepetitionsAsync(
                batch,
                context,
                cancellationToken).ConfigureAwait(false);
            if (batchOutcome.Error is not null)
            {
                reports.Add(ScriptExecutionReportFactory.BuildFailedBatch(
                    index + 1,
                    batch,
                    batchOutcome.Executions,
                    batchOutcome.Error));
                AppendNotExecutedBatches(reports, batches, index + 1);
                return new ScriptExecutionOutcome(reports, batchOutcome.Error);
            }

            reports.Add(ScriptExecutionReportFactory.BuildSucceededBatch(
                index + 1,
                batch,
                batchOutcome.Executions));
        }

        return new ScriptExecutionOutcome(reports, null);
    }

    private static void AppendNotExecutedBatches(
        List<ScriptBatchReport> reports,
        IReadOnlyList<SqlBatch> batches,
        int failedBatchNumber)
    {
        for (int index = failedBatchNumber; index < batches.Count; index++)
        {
            reports.Add(ScriptExecutionReportFactory.BuildNotExecutedBatch(index + 1, batches[index]));
        }
    }

    private async Task<BatchExecutionOutcome> ExecuteBatchRepetitionsAsync(
        SqlBatch batch,
        ScriptTransactionContext context,
        CancellationToken cancellationToken)
    {
        var executions = new List<QueryExecutionResult>(batch.RepeatCount);
        // Same order as the single-query path: tokens are resolved after the safety preflight and only on anonymized
        // targets; the report keeps the original batch text so resolved values never reach the response.
        string executableText = context.ExecutionArgs.Anonymize && _tokenResolver is not null
            ? _tokenResolver.ResolveTokens(batch.Text, context.ExecutionArgs.Target)
            : batch.Text;
        QueryBatchExecutionArgs args = context.ExecutionArgs with
        {
            Query = executableText,
            Anonymize = context.ExecutionArgs.Anonymize && !SqlColumnReferenceDetector.IsColumnIndependent(executableText)
        };
        try
        {
            for (int repetition = 0; repetition < batch.RepeatCount; repetition++)
            {
                var executionResult = await _batchExecutor
                    .ExecuteBatchAsync(args, cancellationToken)
                    .ConfigureAwait(false);
                if (executionResult.IsFailure)
                {
                    await RollbackFailedBatchAsync(context).ConfigureAwait(false);
                    return new BatchExecutionOutcome(executions, executionResult.Error);
                }

                if (context.CheckTransactionIntegrity)
                {
                    DbTransaction transaction = args.Transaction
                        ?? throw new InvalidOperationException("An explicit transaction is required for integrity checks.");
                    if (await HasTransactionChangedAsync(context, transaction, cancellationToken).ConfigureAwait(false))
                    {
                        var violation = await TransactionIntegrityGuard
                            .RejectViolationAsync(_logger, args.Target.QualifiedName, transaction, _options.CommandTimeoutSeconds)
                            .ConfigureAwait(false);
                        return new BatchExecutionOutcome(executions, violation.Error);
                    }
                }

                executions.Add(executionResult.Value);
            }

            return new BatchExecutionOutcome(executions, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RollbackFailedBatchAsync(context).ConfigureAwait(false);
            LogScriptFailed(_logger, context.ExecutionArgs.Target.QualifiedName, ex);
            return new BatchExecutionOutcome(executions, SqlToAiErrorMapper.MapQueryException(ex, context.ExecutionArgs.Anonymize));
        }
    }

    private async Task RollbackFailedBatchAsync(ScriptTransactionContext context)
    {
        if (context.ExecutionArgs.Transaction is { } transaction)
        {
            await DatabaseCleanup.RollbackAsync(transaction, _options.CommandTimeoutSeconds, _logger, preservePrimaryFailure: true).ConfigureAwait(false);
        }
    }

    private async Task<bool> HasTransactionChangedAsync(
        ScriptTransactionContext context,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        int currentTranCount = await TransactionIntegrityGuard
            .GetTranCountAsync(
                context.ExecutionArgs.Connection,
                transaction,
                _options.CommandTimeoutSeconds,
                cancellationToken)
            .ConfigureAwait(false);
        return currentTranCount != context.BaselineTranCount;
    }

    private static ScriptTransactionMode ResolveTransactionMode(
        QuerySafetyCheckResult safety,
        bool useTransaction)
    {
        if (safety.AccessLevel.IsWriteAllowed())
        {
            return useTransaction
                ? ScriptTransactionMode.ReadWriteAtomic
                : ScriptTransactionMode.ReadWriteProviderAutocommit;
        }

        return safety.AccessLevel.RequiresAnonymization()
            ? ScriptTransactionMode.ReadOnlyAnonymizedRollback
            : ScriptTransactionMode.ReadOnlyRollback;
    }

    private int ResolveRowLimit(int? requestedRowLimit) => requestedRowLimit.HasValue
        ? Math.Min(requestedRowLimit.Value, _options.MaxRowLimit)
        : _options.DefaultRowLimit;

    private sealed record ScriptPreflightResult(
        QuerySafetyCheckResult? Safety,
        int? FailedBatchNumber,
        SqlToAiError? Error);

    private sealed record BatchExecutionOutcome(
        IReadOnlyList<QueryExecutionResult> Executions,
        SqlToAiError? Error);

    private sealed record ScriptExecutionOutcome(
        IReadOnlyList<ScriptBatchReport> Batches,
        SqlToAiError? Error);

    private sealed record ScriptTransactionContext(
        QueryBatchExecutionArgs ExecutionArgs,
        bool WriteAllowed,
        bool CheckTransactionIntegrity,
        int BaselineTranCount);
}
