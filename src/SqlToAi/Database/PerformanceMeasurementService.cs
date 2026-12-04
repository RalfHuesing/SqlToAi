using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlToAi.Domain;

namespace SqlToAi.Database;

public sealed class PerformanceMeasurementService : IPerformanceMeasurementService
{
    private static readonly Action<ILogger, string, Exception?> LogMeasurementFailed =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(1, "MeasurementFailed"),
            "Performance measurement failed for database {Database}.");

    private readonly QueryExecutionDependencies _dependencies;
    private readonly ILogger<PerformanceMeasurementService> _logger;

    internal PerformanceMeasurementService(
        QueryExecutionDependencies dependencies,
        ILogger<PerformanceMeasurementService> logger)
    {
        _dependencies = dependencies;
        _logger = logger;
    }

    public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        string databaseName,
        string query,
        CancellationToken cancellationToken = default)
    {
        return MeasurePerformanceAsync(new QueryPerformanceArgs(databaseName, query), cancellationToken);
    }

    public Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        QueryPerformanceArgs args,
        CancellationToken cancellationToken = default)
    {
        var resolved = _dependencies.TargetResolver.Resolve(args.DatabaseName);
        return resolved.IsFailure
            ? Task.FromResult(Result<PerformanceMeasurementResult>.Failure(resolved.Error))
            : MeasurePerformanceAsync(resolved.Value, args, cancellationToken);
    }

    public async Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        DatabaseTargetContext target, QueryPerformanceArgs args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        args = args with { DatabaseName = target.QualifiedName };
        var validationError = ValidateArgs(args);
        if (validationError != null)
        {
            return validationError;
        }

        var safetyResult = await _dependencies.QuerySafetyValidator
            .ValidateTargetQuerySafetyAsync(target, args.Query, allowSchemaOnly: false, cancellationToken)
            .ConfigureAwait(false);
        if (safetyResult.IsFailure)
        {
            return safetyResult.Error;
        }

        try
        {
            await using var connection = _dependencies.ConnectionFactory.CreateTargetConnection(target, safetyResult.Value.LoginLevel);
            await PrimaryConnection.OpenTargetAsync(connection, target, safetyResult.Value.LoginLevel, cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            PerformanceMeasurementResult result;
            try
            {
                result = await ExecuteMeasurementAsync(connection, transaction, target, args, cancellationToken);
            }
            catch
            {
                await DatabaseCleanup.RollbackAsync(transaction, _dependencies.QueryExecutionOptions.CommandTimeoutSeconds,
                    _logger, preservePrimaryFailure: true);
                throw;
            }
            await DatabaseCleanup.RollbackAsync(transaction, _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, _logger);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogMeasurementFailed(_logger, target.QualifiedName, ex);
            return SqlToAiErrorMapper.MapQueryException(ex, safetyResult.Value.AccessLevel.RequiresAnonymization());
        }
    }

    private static SqlToAiError? ValidateArgs(QueryPerformanceArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Query))
        {
            return SqlToAiError.InvalidParameters("Query must not be empty.");
        }
        return null;
    }

    private async Task<PerformanceMeasurementResult> ExecuteMeasurementAsync(
        DbConnection connection,
        DbTransaction transaction,
        DatabaseTargetContext target,
        QueryPerformanceArgs args,
        CancellationToken ct)
    {
        var messages = new List<string>();
        if (connection is SqlConnection sqlConn)
        {
            sqlConn.InfoMessage += (_, e) => messages.Add(e.Message);
        }

        bool hasShowplanPermission = true;
        string? showplanNote = null;

        if (args.IncludePlanAnalysis)
        {
            try
            {
                await DatabaseCommandExecutor.ExecuteSetOptionAsync(connection, transaction, "SET STATISTICS XML ON", _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, ct);
            }
            catch (SqlException ex) when (IsPermissionError(ex, SqlServerErrorCode.ShowplanPermissionMissing, "SHOWPLAN"))
            {
                hasShowplanPermission = false;
                showplanNote = "SHOWPLAN permission missing; performance metrics captured without XML plan analysis.";
            }
        }

        await DatabaseCommandExecutor.ExecuteSetOptionAsync(connection, transaction, "SET STATISTICS IO ON", _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, ct);
        await DatabaseCommandExecutor.ExecuteSetOptionAsync(connection, transaction, "SET STATISTICS TIME ON", _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, ct);

        int warmupRuns = Math.Max(0, args.WarmupRuns);
        var runContext = new MeasurementContext
        {
            Connection = connection,
            Transaction = transaction,
            Args = args,
            Messages = messages,
            HasPermission = hasShowplanPermission,
            Note = showplanNote
        };

        await ExecuteWarmupRunsAsync(runContext, warmupRuns, ct);

        messages.Clear();
        int execRuns = Math.Clamp(args.ExecutionRuns, 1, 10);
        var (xmlPlanText, perRunMessages, clientElapsedMsPerRun) = await ExecuteMeasuredRunsAsync(runContext, execRuns, ct);
        hasShowplanPermission = runContext.HasPermission;
        showplanNote = runContext.Note;

        var (metrics, warnings) = ProcessCapturedOutput(perRunMessages, clientElapsedMsPerRun, xmlPlanText, execRuns, hasShowplanPermission);

        return new PerformanceMeasurementResult(
            Database: target.QualifiedName,
            RunsEvaluated: execRuns,
            WarmupRuns: warmupRuns,
            Metrics: metrics,
            Warnings: warnings,
            HasShowplanPermission: hasShowplanPermission,
            ShowplanNote: showplanNote);
    }

    private sealed class MeasurementContext
    {
        public required DbConnection Connection { get; init; }
        public required DbTransaction Transaction { get; init; }
        public required QueryPerformanceArgs Args { get; init; }
        public required List<string> Messages { get; init; }
        public bool HasPermission { get; set; }
        public string? Note { get; set; }
    }

    private async Task ExecuteWarmupRunsAsync(
        MeasurementContext context,
        int warmupRuns,
        CancellationToken ct)
    {
        for (int i = 0; i < warmupRuns; i++)
        {
            try
            {
                await RunQueryOnceAsync(context.Connection, context.Transaction, context.Args, ct);
            }
            catch (SqlException ex) when (context.HasPermission && IsPermissionError(ex, SqlServerErrorCode.ShowplanPermissionMissing, "SHOWPLAN"))
            {
                context.HasPermission = false;
                context.Note = "SHOWPLAN permission missing; performance metrics captured without XML plan analysis.";
                await DatabaseCommandExecutor.ExecuteSetOptionAsync(context.Connection, context.Transaction, "SET STATISTICS XML OFF", _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, ct);
                context.Messages.Clear();
                i--;
            }
        }
    }

    private async Task<(string? XmlPlanText, IReadOnlyList<IReadOnlyList<string>> PerRunMessages, IReadOnlyList<double> ClientElapsedMsPerRun)> ExecuteMeasuredRunsAsync(
        MeasurementContext context,
        int execRuns,
        CancellationToken ct)
    {
        string? xmlPlanText = null;
        var perRunMessages = new List<IReadOnlyList<string>>(execRuns);
        var clientElapsedMsPerRun = new List<double>(execRuns);
        for (int i = 0; i < execRuns; i++)
        {
            context.Messages.Clear();
            try
            {
                long started = Stopwatch.GetTimestamp();
                string? plan = await RunQueryOnceAsync(context.Connection, context.Transaction, context.Args, ct);
                clientElapsedMsPerRun.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (plan != null)
                {
                    xmlPlanText = plan;
                }
                perRunMessages.Add([.. context.Messages]);
            }
            catch (SqlException ex) when (context.HasPermission && IsPermissionError(ex, SqlServerErrorCode.ShowplanPermissionMissing, "SHOWPLAN"))
            {
                context.HasPermission = false;
                context.Note = "SHOWPLAN permission missing; performance metrics captured without XML plan analysis.";
                await DatabaseCommandExecutor.ExecuteSetOptionAsync(context.Connection, context.Transaction, "SET STATISTICS XML OFF", _dependencies.QueryExecutionOptions.CommandTimeoutSeconds, ct);
                context.Messages.Clear();
                i--;
            }
        }
        return (xmlPlanText, perRunMessages, clientElapsedMsPerRun);
    }

    internal static bool IsPermissionError(SqlException ex, int errorNumber, string keyword) =>
        ex.Number == errorNumber || ex.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private async Task<string?> RunQueryOnceAsync(DbConnection connection, DbTransaction transaction, QueryPerformanceArgs args, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = _dependencies.QueryExecutionOptions.CommandTimeoutSeconds;
        cmd.CommandText = args.Query;
        cmd.Transaction = transaction;
        SqlParameterBinder.BindParameters(cmd, args.Parameters);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        string? xmlPlanText = null;

        do
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.FieldCount == 1 && reader.GetName(0).StartsWith("Microsoft SQL Server 20", StringComparison.OrdinalIgnoreCase))
                {
                    xmlPlanText = reader.GetString(0);
                }
            }
        } while (await reader.NextResultAsync(ct));

        return xmlPlanText;
    }

    private static (PerformanceMetrics Metrics, IReadOnlyList<PerformancePlanWarning> Warnings) ProcessCapturedOutput(
        IReadOnlyList<IReadOnlyList<string>> perRunMessages, IReadOnlyList<double> clientElapsedMsPerRun, string? xmlPlanText, int execRuns, bool hasShowplanPermission)
    {
        var metrics = PerformanceMetricsCalculator.Compute(perRunMessages, execRuns, clientElapsedMsPerRun);
        var warnings = hasShowplanPermission && !string.IsNullOrWhiteSpace(xmlPlanText)
            ? ParseExecutionPlanXml(xmlPlanText)
            : Array.Empty<PerformancePlanWarning>();
        return (metrics, warnings);
    }

    public static IReadOnlyList<PerformancePlanWarning> ParseExecutionPlanXml(string xmlText)
    {
        var warnings = new List<PerformancePlanWarning>();
        try
        {
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            ExtractMissingIndexWarnings(doc, ns, warnings);
            ExtractOperatorWarnings(doc, warnings);
        }
        catch (Exception ignored)
        {
            _ = ignored;
        }

        return warnings;
    }

    private static void ExtractMissingIndexWarnings(XDocument doc, XNamespace ns, List<PerformancePlanWarning> warnings)
    {
        foreach (var mi in doc.Descendants(ns + "MissingIndex"))
        {
            string table = mi.Attribute("Table")?.Value ?? "UnknownTable";
            string impactStr = mi.Parent?.Attribute("Impact")?.Value ?? mi.Parent?.Parent?.Attribute("Impact")?.Value ?? "0";
            if (!double.TryParse(impactStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double impact))
            {
                impact = 0.0;
            }

            var equality = new List<string>();
            var inequality = new List<string>();
            var include = new List<string>();
            foreach (var cg in mi.Elements(ns + "ColumnGroup"))
            {
                string usage = cg.Attribute("Usage")?.Value ?? string.Empty;
                var cols = cg.Elements(ns + "Column")
                             .Select(c => c.Attribute("Name")?.Value)
                             .Where(n => !string.IsNullOrEmpty(n))
                             .Select(n => n!)
                             .ToList();
                switch (usage)
                {
                    case "EQUALITY":
                        equality.AddRange(WithDescendingSuffix(cg, ns, cols));
                        break;
                    case "INEQUALITY":
                        inequality.AddRange(WithDescendingSuffix(cg, ns, cols));
                        break;
                    case "INCLUDE":
                        // INCLUDE columns carry no sort direction; take the name as-is.
                        include.AddRange(cols);
                        break;
                }
            }

            string? statement = BuildCreateIndexStatement(table, equality, inequality, include);

            warnings.Add(new PerformancePlanWarning(
                Type: "MissingIndex",
                Severity: "Warning",
                Message: $"Missing index recommendation on {table} (Impact: {impact:F1}%).",
                Impact: impact,
                MissingIndexStatement: statement));
        }
    }

    private static List<string> WithDescendingSuffix(XElement columnGroup, XNamespace ns, List<string> names)
    {
        var columns = columnGroup.Elements(ns + "Column").ToList();
        var result = new List<string>(names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i];
            bool descending = i < columns.Count
                && string.Equals(
                    columns[i].Attribute("Descending")?.Value, "True",
                    StringComparison.OrdinalIgnoreCase);
            result.Add(descending ? name + " DESC" : name);
        }
        return result;
    }

    private static string? BuildCreateIndexStatement(
        string table,
        List<string> equality,
        List<string> inequality,
        List<string> include)
    {
        if (equality.Count == 0 && inequality.Count == 0)
        {
            return null;
        }

        var tableForName = table
            .Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal);
        var dotIndex = tableForName.IndexOf('.');
        if (dotIndex >= 0)
        {
            tableForName = tableForName[(dotIndex + 1)..];
        }

        var keyCols = equality.Concat(inequality).ToList();
        string nameSuffix = keyCols.Count switch
        {
            0 => string.Empty,
            1 => "_" + keyCols[0],
            _ => "_" + keyCols[0] + "__" + keyCols[1]
        };
        var indexName = "IX_" + tableForName + nameSuffix;

        var keyClause = string.Join(", ", keyCols);
        var sb = new System.Text.StringBuilder();
        sb.Append("CREATE NONCLUSTERED INDEX ").Append(indexName)
          .Append(" ON ").Append(table)
          .Append(" (").Append(keyClause).Append(')');
        if (include.Count > 0)
        {
            sb.Append(" INCLUDE (").Append(string.Join(", ", include)).Append(')');
        }
        sb.Append(';');
        return sb.ToString();
    }

    private static void ExtractOperatorWarnings(XDocument doc, List<PerformancePlanWarning> warnings)
    {
        foreach (var elem in doc.Descendants())
        {
            if (elem.Name.LocalName == "PlanAffectingConvert")
            {
                string expr = elem.Attribute("Expression")?.Value ?? "CONVERT_IMPLICIT";
                warnings.Add(new PerformancePlanWarning(
                    Type: "ImplicitConversion",
                    Severity: "Warning",
                    Message: $"Implicit conversion detected: {expr}.",
                    Impact: null));
            }
            else if (elem.Name.LocalName == "RelOp" && string.Equals(elem.Attribute("LogicalOp")?.Value, "Table Scan", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(new PerformancePlanWarning(
                    Type: "TableScan",
                    Severity: "Warning",
                    Message: "Table scan detected in execution plan.",
                    Impact: null));
            }
        }
    }
}
