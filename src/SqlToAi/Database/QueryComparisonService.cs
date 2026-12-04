using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SqlToAi.Domain;

namespace SqlToAi.Database;

public sealed class QueryComparisonService : IQueryComparisonService
{
    private static readonly Action<ILogger, string, Exception?> LogComparisonFailed =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(1, "ComparisonFailed"),
            "Query comparison failed for database {Database}.");

    private readonly QueryExecutionDependencies _dependencies;
    private readonly AnonymizationDependencies _anonymization;
    private readonly ILogger<QueryComparisonService> _logger;

    internal QueryComparisonService(
        QueryExecutionDependencies dependencies,
        AnonymizationDependencies anonymization,
        ILogger<QueryComparisonService> logger)
    {
        _dependencies = dependencies;
        _anonymization = anonymization;
        _logger = logger;
    }

    private sealed record DiffMasking(bool Anonymize, DatabaseTargetContext Target, AccessLevel LoginLevel);

    private sealed record SourceColumns(List<(string Name, string Type)> Columns, QueryExecutionService.ColumnOrigin?[] Origins);

    public Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        string databaseName,
        string queryA,
        string queryB,
        CancellationToken cancellationToken = default)
    {
        return CompareQueriesAsync(new QueryComparisonArgs(databaseName, queryA, queryB), cancellationToken);
    }

    public Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        QueryComparisonArgs args,
        CancellationToken cancellationToken = default)
    {
        var resolved = _dependencies.TargetResolver.Resolve(args.DatabaseName);
        return resolved.IsFailure
            ? Task.FromResult(Result<QueryComparisonResult>.Failure(resolved.Error))
            : CompareQueriesAsync(resolved.Value, args, cancellationToken);
    }

    public async Task<Result<QueryComparisonResult>> CompareQueriesAsync(
        DatabaseTargetContext target, QueryComparisonArgs args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        args = args with { DatabaseName = target.QualifiedName };
        var validationError = ValidateArgs(args);
        if (validationError != null)
        {
            return validationError;
        }

        object? effectiveParamsA = args.ParametersA ?? args.SharedParameters;
        object? effectiveParamsB = args.ParametersB ?? args.SharedParameters;
        try
        {
            IReadOnlyList<string> parameterNamesA = SqlParameterBinder.GetNormalizedParameterNames(effectiveParamsA);
            if (!ReferenceEquals(effectiveParamsA, effectiveParamsB))
            {
                var parameterNamesASet = new HashSet<string>(parameterNamesA, StringComparer.OrdinalIgnoreCase);
                string? conflict = SqlParameterBinder.GetNormalizedParameterNames(effectiveParamsB)
                    .FirstOrDefault(parameterNamesASet.Contains);
                if (conflict != null)
                {
                    return SqlToAiError.InvalidParameters(
                        $"Parameters A and B both define '{conflict}'. Use distinct parameter names for each query.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SqlToAiErrorMapper.MapException(ex);
        }

        var safetyResultA = await _dependencies.QuerySafetyValidator
            .ValidateTargetQuerySafetyAsync(target, args.QueryA, allowSchemaOnly: false, cancellationToken)
            .ConfigureAwait(false);
        if (safetyResultA.IsFailure)
        {
            return safetyResultA.Error;
        }

        var safetyResultB = await _dependencies.QuerySafetyValidator
            .ValidateTargetQuerySafetyAsync(target, args.QueryB, allowSchemaOnly: false, cancellationToken)
            .ConfigureAwait(false);
        if (safetyResultB.IsFailure)
        {
            return safetyResultB.Error;
        }

        // Both queries run on one connection, so they must have been validated at the same level.
        AccessLevel loginLevel = safetyResultA.Value.LoginLevel;
        if (safetyResultB.Value.AccessLevel != safetyResultA.Value.AccessLevel || safetyResultB.Value.LoginLevel != loginLevel)
        {
            return SqlToAiError.SafetyCheckFailed(
                $"The access level of '{target.QualifiedName}' changed while the comparison was prepared. Retry the request.");
        }

        int effectiveMaxDiff = Math.Clamp(args.MaxDiffRows, 1, _dependencies.QueryExecutionOptions.MaxRowLimit);
        var masking = new DiffMasking(safetyResultA.Value.AccessLevel.RequiresAnonymization(), target, loginLevel);

        try
        {
            await using var connection = _dependencies.ConnectionFactory.CreateTargetConnection(target, loginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, loginLevel, cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            QueryComparisonResult comparisonResult;
            try
            {
                comparisonResult = await PerformComparisonAsync(
                    connection, transaction, args, effectiveParamsA, effectiveParamsB, effectiveMaxDiff, masking, cancellationToken);
            }
            catch
            {
                await DatabaseCleanup.RollbackAsync(transaction, _dependencies.QueryExecutionOptions.CommandTimeoutSeconds,
                    _logger, preservePrimaryFailure: true);
                throw;
            }
            await DatabaseCleanup.RollbackAsync(transaction, _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, _logger);
            cancellationToken.ThrowIfCancellationRequested();
            return comparisonResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogComparisonFailed(_logger, target.QualifiedName, ex);
            return SqlToAiErrorMapper.MapQueryException(ex, masking.Anonymize);
        }
    }

    private static SqlToAiError? ValidateArgs(QueryComparisonArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.QueryA) || string.IsNullOrWhiteSpace(args.QueryB))
        {
            return SqlToAiError.InvalidParameters("Both Query A and Query B must be specified.");
        }
        return null;
    }

    private async Task<QueryComparisonResult> PerformComparisonAsync(
        DbConnection connection,
        DbTransaction transaction,
        QueryComparisonArgs args,
        object? paramsA,
        object? paramsB,
        int maxDiffRows,
        DiffMasking masking,
        CancellationToken ct)
    {
        var sourceA = await GetSchemaColumnsAsync(connection, transaction, args.QueryA, paramsA, masking.Anonymize, ct);
        var sourceB = await GetSchemaColumnsAsync(connection, transaction, args.QueryB, paramsB, masking.Anonymize, ct);
        var (schemaMatch, schemaDiffs) = CompareSchemas(sourceA.Columns, sourceB.Columns);

        long countA = await ExecuteCountAsync(connection, transaction, args.QueryA, paramsA, ct);
        long countB = await ExecuteCountAsync(connection, transaction, args.QueryB, paramsB, ct);
        bool countMatch = countA == countB;

        if (!schemaMatch)
        {
            return new QueryComparisonResult(
                IsEqual: false,
                SchemaMatch: false,
                CountMatch: countMatch,
                RowCountA: countA,
                RowCountB: countB,
                SchemaDifferences: schemaDiffs,
                RowsInANotInB: "[]",
                RowsInBNotInA: "[]");
        }

        var tracker = new QueryExecutionService.RowAnonymizationTracker();
        var (rowsInANotB, rowsInBNotA) = await ExecuteExceptDiffsAsync(
            connection, transaction, args, paramsA, paramsB, maxDiffRows, (sourceA.Origins, sourceB.Origins), masking, tracker, ct);

        bool isEqual = countMatch && rowsInANotB == "[]" && rowsInBNotA == "[]";

        return new QueryComparisonResult(
            IsEqual: isEqual,
            SchemaMatch: true,
            CountMatch: countMatch,
            RowCountA: countA,
            RowCountB: countB,
            SchemaDifferences: Array.Empty<string>(),
            RowsInANotInB: rowsInANotB,
            RowsInBNotInA: rowsInBNotA)
        {
            WasAnonymized = tracker.WasAnonymized,
            AnonymizedColumns = tracker.AnonymizedColumns
        };
    }

    private static (bool Match, List<string> Diffs) CompareSchemas(
        List<(string Name, string Type)> colsA,
        List<(string Name, string Type)> colsB)
    {
        var diffs = new List<string>();

        if (colsA.Count != colsB.Count)
        {
            diffs.Add($"Column count mismatch: Query A has {colsA.Count} columns, Query B has {colsB.Count} columns.");
            return (false, diffs);
        }

        for (int i = 0; i < colsA.Count; i++)
        {
            var (nameA, typeA) = colsA[i];
            var (nameB, typeB) = colsB[i];

            if (!string.Equals(nameA, nameB, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add($"Column {i + 1} name mismatch: Query A='{nameA}', Query B='{nameB}'.");
            }
            if (!string.Equals(typeA, typeB, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add($"Column {i + 1} type mismatch: Query A='{typeA}', Query B='{typeB}'.");
            }
        }

        return (diffs.Count == 0, diffs);
    }

    // On anonymized targets the base column of each output column is read here, from the source query itself: the
    // EXCEPT queries that return the sample rows have no resolvable base columns.
    private async Task<SourceColumns> GetSchemaColumnsAsync(
        DbConnection connection,
        DbTransaction transaction,
        string query,
        object? parameters,
        bool resolveOrigins,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = _dependencies.QueryExecutionOptions.CommandTimeoutSeconds;
        cmd.CommandText = query;
        cmd.Transaction = transaction;
        SqlParameterBinder.BindParameters(cmd, parameters);

        CommandBehavior behavior = resolveOrigins ? CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo : CommandBehavior.SchemaOnly;
        await using var reader = await cmd.ExecuteReaderAsync(behavior, ct);
        if (!resolveOrigins)
        {
            var all = new List<(string Name, string Type)>(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                all.Add((reader.GetName(i), reader.GetDataTypeName(i)));
            }
            return new SourceColumns(all, []);
        }

        var visible = QueryExecutionService.GetColumnNames(reader);
        var readerOrigins = QueryExecutionService.GetColumnOrigins(reader);
        var list = new List<(string Name, string Type)>(visible.Length);
        var origins = new QueryExecutionService.ColumnOrigin?[visible.Length];
        for (int i = 0; i < visible.Length; i++)
        {
            list.Add((visible[i].Name, reader.GetDataTypeName(visible[i].Ordinal)));
            origins[i] = readerOrigins[visible[i].Ordinal];
        }
        return new SourceColumns(list, origins);
    }

    private async Task<long> ExecuteCountAsync(
        DbConnection connection,
        DbTransaction transaction,
        string query,
        object? parameters,
        CancellationToken ct)
    {
        var d = QueryDeconstructor.Deconstruct(query);
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(d.Preamble))
        {
            sb.AppendLine(d.Preamble);
        }
        if (!string.IsNullOrEmpty(d.Ctes))
        {
            sb.AppendLine(";" + d.Ctes);
        }
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"SELECT COUNT_BIG(*) FROM ({d.MainSelect}) AS SqlToAiCountSubQuery"));

        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = _dependencies.QueryExecutionOptions.CommandTimeoutSeconds;
        cmd.CommandText = sb.ToString();
        cmd.Transaction = transaction;
        SqlParameterBinder.BindParameters(cmd, parameters);

        object? result = await cmd.ExecuteScalarAsync(ct);
        return result is long l ? l : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task<(string RowsInANotB, string RowsInBNotA)> ExecuteExceptDiffsAsync(
        DbConnection connection,
        DbTransaction transaction,
        QueryComparisonArgs args,
        object? paramsA,
        object? paramsB,
        int maxDiffRows,
        (QueryExecutionService.ColumnOrigin?[] A, QueryExecutionService.ColumnOrigin?[] B) origins,
        DiffMasking masking,
        QueryExecutionService.RowAnonymizationTracker tracker,
        CancellationToken ct)
    {
        var dA = QueryDeconstructor.Deconstruct(args.QueryA);
        var dB = QueryDeconstructor.Deconstruct(args.QueryB);

        string preamble = QueryDeconstructor.CombinePreambles(dA.Preamble, dB.Preamble);
        string ctes = QueryDeconstructor.CombineCtes(dA.Ctes, dB.Ctes);

        var prefixSb = new StringBuilder();
        if (!string.IsNullOrEmpty(preamble))
        {
            prefixSb.AppendLine(preamble);
        }
        if (!string.IsNullOrEmpty(ctes))
        {
            prefixSb.AppendLine(";" + ctes);
        }
        string prefix = prefixSb.ToString();

        string sqlExceptAnotB = $"{prefix}SELECT * FROM ({dA.MainSelect}) AS QA EXCEPT SELECT * FROM ({dB.MainSelect}) AS QB";
        string sqlExceptBnotA = $"{prefix}SELECT * FROM ({dB.MainSelect}) AS QB EXCEPT SELECT * FROM ({dA.MainSelect}) AS QA";

        // Each direction is judged by the source query its rows come from, exactly as sql_execute_query judges that query.
        var maskingA = masking with { Anonymize = masking.Anonymize && !SqlColumnReferenceDetector.IsColumnIndependent(args.QueryA) };
        var maskingB = masking with { Anonymize = masking.Anonymize && !SqlColumnReferenceDetector.IsColumnIndependent(args.QueryB) };
        string diffAnotB = await ExecuteDiffQueryAsync(
            connection, transaction, new DiffQuery(sqlExceptAnotB, paramsA, paramsB, maxDiffRows, origins.A, maskingA, tracker), ct);
        string diffBnotA = await ExecuteDiffQueryAsync(
            connection, transaction, new DiffQuery(sqlExceptBnotA, paramsB, paramsA, maxDiffRows, origins.B, maskingB, tracker), ct);

        return (diffAnotB, diffBnotA);
    }

    private sealed record DiffQuery(
        string Sql,
        object? PrimaryParams,
        object? SecondaryParams,
        int MaxRows,
        QueryExecutionService.ColumnOrigin?[] Origins,
        DiffMasking Masking,
        QueryExecutionService.RowAnonymizationTracker Tracker);

    private async Task<string> ExecuteDiffQueryAsync(
        DbConnection connection,
        DbTransaction transaction,
        DiffQuery diff,
        CancellationToken ct)
    {
        string exceptQuery = diff.Sql;
        object? primaryParams = diff.PrimaryParams;
        object? secondaryParams = diff.SecondaryParams;
        int maxDiffRows = diff.MaxRows;
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = _dependencies.QueryExecutionOptions.CommandTimeoutSeconds;
        cmd.CommandText = exceptQuery;
        cmd.Transaction = transaction;

        SqlParameterBinder.BindParameters(cmd, primaryParams);
        if (secondaryParams != null && secondaryParams != primaryParams)
        {
            SqlParameterBinder.BindParameters(cmd, secondaryParams);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var names = new string[reader.FieldCount];
        for (int i = 0; i < reader.FieldCount; i++)
        {
            names[i] = reader.GetName(i);
        }

        var anonCtx = await ResolveDiffAnonymizationAsync(diff, names, ct);

        var sb = new StringBuilder();
        int count = 0;

        while (count < maxDiffRows && await reader.ReadAsync(ct))
        {
            var rowDict = new Dictionary<string, object?>(names.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Length; i++)
            {
                object? raw = await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i);
                rowDict[names[i]] = QueryExecutionService.AnonymizeCell(_anonymization.Anonymizer, names[i], raw, anonCtx, i, diff.Tracker);
            }
            sb.AppendLine(JsonSerializer.Serialize(rowDict, typeof(Dictionary<string, object?>), SqlToAi.Mcp.McpJsonContext.Default));
            count++;
        }

        return count == 0 ? "[]" : sb.ToString().TrimEnd();
    }

    private async Task<QueryExecutionService.AnonymizationContext> ResolveDiffAnonymizationAsync(
        DiffQuery diff, string[] names, CancellationToken ct)
    {
        if (!diff.Masking.Anonymize)
        {
            return new QueryExecutionService.AnonymizationContext(false, null, null, false, diff.Masking.Target);
        }

        // Unknown origins stay fail-safe masked; a count mismatch cannot happen after a matching schema comparison.
        var origins = diff.Origins.Length == names.Length ? diff.Origins : new QueryExecutionService.ColumnOrigin?[names.Length];
        var columns = names.Select((name, ordinal) => new QueryExecutionService.ResultColumn(ordinal, name)).ToArray();
        return await QueryExecutionService.ResolveAnonymizationContextAsync(
            origins, columns, diff.Masking.Target, diff.Masking.LoginLevel,
            _anonymization.RuleProvider, _dependencies.TokenizationOptions.IsUsable, ct);
    }
}
