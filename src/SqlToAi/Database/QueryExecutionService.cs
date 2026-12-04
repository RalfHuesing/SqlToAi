using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Mcp;
using SqlToAi.Security;

namespace SqlToAi.Database;

public sealed record AnonymizationDependencies(
    IAnonymizer Anonymizer,
    IAnonymizationRuleProvider? RuleProvider = null,
    IQueryTokenResolver? TokenResolver = null);

public sealed partial class QueryExecutionService : IQueryExecutionService, IQueryBatchExecutor
{
    private static readonly Action<ILogger, string, string, Exception?> LogQueryFailed =
        LoggerMessage.Define<string, string>(
            LogLevel.Error,
            new EventId(1, "QueryFailed"),
            "Query execution failed for database {Database}. Query: {Query}");

    private static readonly ReadOnlyGuard ReadOnlyClassifier = new();

    private readonly IDatabaseConnectionFactory _connectionFactory;
    private readonly IQuerySafetyValidator _querySafetyValidator;
    private readonly IAnonymizer _anonymizer;
    private readonly IAnonymizationRuleProvider? _anonymizationRuleProvider;
    private readonly IQueryTokenResolver? _queryTokenResolver;
    private readonly QueryExecutionOptions _options;
    private readonly string _anonymizationMode;
    private readonly TokenizationOptions _tokenizationOptions;
    private readonly DatabaseTargetResolver _targets;
    private readonly ILogger<QueryExecutionService> _logger;

    public QueryExecutionService(
        IDatabaseConnectionFactory connectionFactory,
        IQuerySafetyValidator querySafetyValidator,
        AnonymizationDependencies anonymization,
        IOptions<SqlToAiOptions> options,
        ILogger<QueryExecutionService> logger)
    {
        _connectionFactory = connectionFactory;
        _querySafetyValidator = querySafetyValidator;
        _anonymizer = anonymization.Anonymizer;
        _anonymizationRuleProvider = anonymization.RuleProvider;
        _queryTokenResolver = anonymization.TokenResolver;
        _options = options.Value.QueryExecution;
        _anonymizationMode = options.Value.Anonymizer.DefaultMode;
        _tokenizationOptions = options.Value.Anonymizer.Tokenization;
        _targets = new DatabaseTargetResolver(options.Value);
        _logger = logger;
    }

    public Task<Result<QueryExecutionResult>> ExecuteQueryAsync(
        string databaseName,
        string query,
        int? requestedRowLimit,
        CancellationToken cancellationToken = default)
    {
        return ExecuteQueryAsync(databaseName, query, requestedRowLimit, parameters: null, cancellationToken);
    }

    public async Task<Result<QueryExecutionResult>> ExecuteQueryAsync(
        string databaseName,
        string query,
        int? requestedRowLimit,
        object? parameters,
        CancellationToken cancellationToken = default)
    {
        var targetResult = _targets.Resolve(databaseName);
        if (targetResult.IsFailure)
        {
            return targetResult.Error;
        }
        DatabaseTargetContext target = targetResult.Value;

        var safetyResult = await _querySafetyValidator
            .ValidateTargetQuerySafetyAsync(target, query, allowSchemaOnly: false, cancellationToken)
            .ConfigureAwait(false);
        if (safetyResult.IsFailure)
        {
            return safetyResult.Error;
        }
        var accessLevel = safetyResult.Value.AccessLevel;
        var writeAllowed = safetyResult.Value.IsWriteAllowed;

        // Write-capable levels keep caller transaction control; the @@TRANCOUNT check below stays as defence in depth
        // for control flow that text analysis cannot see (dynamic SQL, procedures, triggers).
        if (!writeAllowed && SqlExecutionControlGuard.ValidateRolledBackQuery(query) is { } controlError)
        {
            return controlError;
        }

        int effectiveLimit = requestedRowLimit.HasValue
            ? Math.Min(requestedRowLimit.Value, _options.MaxRowLimit)
            : _options.DefaultRowLimit;

        bool anonymize = accessLevel.RequiresAnonymization();

        // Detokenization runs only for anonymized databases and after the safety checks above, so it
        // substitutes literal values only and never changes the query's structure.
        string effectiveQuery = anonymize && _queryTokenResolver != null
            ? _queryTokenResolver.ResolveTokens(query, target)
            : query;

        var result = await ExecuteQueryInTransactionAsync(
            target, safetyResult.Value.LoginLevel, effectiveQuery, effectiveLimit, anonymize, writeAllowed, parameters, cancellationToken);
        return result.IsSuccess ? result.Value with { AccessLevel = accessLevel } : result;
    }

    private async Task<Result<QueryExecutionResult>> ExecuteQueryInTransactionAsync(
        DatabaseTargetContext target,
        AccessLevel loginLevel,
        string query,
        int effectiveLimit,
        bool anonymize,
        bool writeAllowed,
        object? parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = _connectionFactory.CreateTargetConnection(target, loginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, loginLevel, cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            int baselineTranCount;
            Result<QueryExecutionResult> result;
            bool tranCountChanged;
            try
            {
                baselineTranCount = await TransactionIntegrityGuard.GetTranCountAsync(connection, transaction, _options.CommandTimeoutSeconds, cancellationToken);
                bool anonymizeResult = anonymize && !SqlColumnReferenceDetector.IsColumnIndependent(query);
                var execArgs = new QueryBatchExecutionArgs(
                    connection, transaction, target.QualifiedName, query, effectiveLimit, anonymizeResult, parameters, target, loginLevel);
                result = await ((IQueryBatchExecutor)this).ExecuteBatchAsync(execArgs, cancellationToken);
                int tranCountAfterExecution = await TransactionIntegrityGuard.GetTranCountAsync(connection, transaction, _options.CommandTimeoutSeconds, cancellationToken);
                tranCountChanged = tranCountAfterExecution != baselineTranCount;
            }
            catch
            {
                await DatabaseCleanup.RollbackAsync(transaction, _options.CommandTimeoutSeconds, _logger, preservePrimaryFailure: true);
                throw;
            }

            if (!writeAllowed && tranCountChanged)
            {
                return await TransactionIntegrityGuard.RejectViolationAsync(_logger, target.QualifiedName, transaction, _options.CommandTimeoutSeconds);
            }

            if (writeAllowed)
            {
                if (!tranCountChanged)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
            }
            else
            {
                await DatabaseCleanup.RollbackAsync(transaction, _options.CommandTimeoutSeconds, _logger);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogQueryFailed(_logger, target.QualifiedName, query, ex);
            return SqlToAiErrorMapper.MapQueryException(ex, anonymize);
        }
    }

    Task<Result<QueryExecutionResult>> IQueryBatchExecutor.ExecuteBatchAsync(
        QueryBatchExecutionArgs args,
        CancellationToken cancellationToken) =>
        ExecuteAndSerializeAsync(args, cancellationToken);

    private async Task EnableOptionsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        int rowLimit,
        CancellationToken cancellationToken)
    {
        await DatabaseCommandExecutor.ExecuteSetOptionAsync(connection, transaction, "SET STATISTICS IO ON", _options.CommandTimeoutSeconds, cancellationToken);
        await DatabaseCommandExecutor.ExecuteSetOptionAsync(connection, transaction, "SET STATISTICS TIME ON", _options.CommandTimeoutSeconds, cancellationToken);
        await DatabaseCommandExecutor.ExecuteSetOptionAsync(connection, transaction, $"SET ROWCOUNT {rowLimit}", _options.CommandTimeoutSeconds, cancellationToken);
    }

    private async Task<Result<QueryExecutionResult>> ExecuteAndSerializeAsync(
        QueryBatchExecutionArgs args,
        CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        var transaction = args.Transaction;
        var sqlConn = args.Connection as SqlConnection;
        SqlInfoMessageEventHandler infoMessageHandler = (_, e) => messages.Add(e.Message);
        if (sqlConn is not null)
        {
            sqlConn.InfoMessage += infoMessageHandler;
        }
        try
        {
            // One row beyond the limit proves truncation without returning it. Statements that may modify data keep the
            // exact limit: SET ROWCOUNT also caps the rows they affect, so probing would change what they write.
            bool probeTruncation = args.RowLimit < int.MaxValue && ReadOnlyClassifier.IsQuerySafe(args.Query);
            await EnableOptionsAsync(args.Connection, transaction, probeTruncation ? args.RowLimit + 1 : args.RowLimit, cancellationToken);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            await using var command = args.Connection.CreateCommand();
            command.CommandText = args.Query;
            command.Transaction = transaction;
            command.CommandTimeout = _options.CommandTimeoutSeconds;
            SqlParameterBinder.BindParameters(command, args.Parameters);

            var sb = new StringBuilder();
            int rowCount = 0;
            bool hasResultSet = false;
            int recordsAffected;
            var tracker = new RowAnonymizationTracker();
            bool executionFailed = false;
            bool truncated = false;

            try
            {
                CommandBehavior behavior = args.Anonymize
                    ? CommandBehavior.SequentialAccess | CommandBehavior.KeyInfo
                    : CommandBehavior.SequentialAccess;

                var reader = await command.ExecuteReaderAsync(behavior, cancellationToken);
                await using (reader)
                {
                    do
                    {
                        hasResultSet |= reader.FieldCount > 0;
                        var columns = GetColumnNames(reader);
                        var anonCtx = await ResolveAnonymizationContextAsync(
                            reader, columns, args.Anonymize, args.Target, args.LoginLevel, cancellationToken);

                        while ((rowCount < args.RowLimit || probeTruncation) && await reader.ReadAsync(cancellationToken))
                        {
                            if (rowCount >= args.RowLimit)
                            {
                                truncated = true;
                                break;
                            }
                            AppendSerializedRow(sb, reader, columns, anonCtx, tracker);
                            rowCount++;
                        }
                    }
                    while (!truncated && (probeTruncation || rowCount < args.RowLimit || !hasResultSet) && await reader.NextResultAsync(cancellationToken));
                }
                // ADO.NET exposes the final affected count on the reader, after disposal.
                recordsAffected = reader.RecordsAffected;
            }
            catch
            {
                executionFailed = true;
                throw;
            }
            finally
            {
                await DatabaseCleanup.ResetRowCountAsync(args.Connection, transaction, _options.CommandTimeoutSeconds, _logger, executionFailed);
            }
            cancellationToken.ThrowIfCancellationRequested();

            stopwatch.Stop();

            var (cpu, _, logical, _, _, _) = PerformanceMetricsCalculator.ParseRunMessages(messages);

            string effectiveMode = args.Anonymize && _tokenizationOptions.IsUsable
                ? AnonymizationMode.Tokenization
                : _anonymizationMode;

            if (rowCount == 0)
            {
                return new QueryExecutionResult("[]", false, Array.Empty<string>(), effectiveMode, ElapsedMs: stopwatch.ElapsedMilliseconds, RowCount: 0, CpuTimeMs: cpu, LogicalReads: logical)
                { HasResultSet = hasResultSet, RecordsAffected = recordsAffected, Truncated = truncated, RowLimit = args.RowLimit };
            }

            return new QueryExecutionResult(
                sb.ToString().TrimEnd(), tracker.WasAnonymized, tracker.AnonymizedColumns, effectiveMode, tracker.SearchableTokenColumns,
                ElapsedMs: stopwatch.ElapsedMilliseconds, RowCount: rowCount, CpuTimeMs: cpu, LogicalReads: logical)
            { HasResultSet = hasResultSet, RecordsAffected = recordsAffected, Truncated = truncated, RowLimit = args.RowLimit };
        }
        finally
        {
            if (sqlConn is not null)
            {
                sqlConn.InfoMessage -= infoMessageHandler;
            }
        }
    }

}
