using System.Data.Common;
using Microsoft.Extensions.Logging;
using SqlToAi.Anonymization;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

internal sealed class AlwaysExcludeRuleProvider : IAnonymizationRuleProvider
{
    public Task<bool> IsExcludedAsync(SqlToAi.Domain.DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default)
        => Task.FromResult(true);
}

internal sealed class ColumnNameRuleProvider(string excludedColumn) : IAnonymizationRuleProvider
{
    public List<(string Schema, string Table, string Column)> Lookups { get; } = [];

    public List<AccessLevel> Levels { get; } = [];

    public Task<bool> IsExcludedAsync(SqlToAi.Domain.DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default)
    {
        Lookups.Add((schemaName, tableName, columnName));
        Levels.Add(loginLevel);
        return Task.FromResult(string.Equals(columnName, excludedColumn, StringComparison.OrdinalIgnoreCase));
    }
}

// Excludes by schema only, so tests can prove the resolved base schema reaches the rule provider.
internal sealed class SchemaScopedRuleProvider(string excludedSchema) : IAnonymizationRuleProvider
{
    public Task<bool> IsExcludedAsync(SqlToAi.Domain.DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default)
        => Task.FromResult(string.Equals(schemaName, excludedSchema, StringComparison.OrdinalIgnoreCase));
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(string Message, Exception? Exception)> Entries { get; } = [];
    public string? LastMessage { get; private set; }
    public Exception? LastException { get; private set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        LastMessage = formatter(state, exception);
        LastException = exception;
        Entries.Add((LastMessage, exception));
    }
}

internal sealed class FakeQuerySafetyValidator : IQuerySafetyValidator
{
    public Task<SqlToAi.Domain.Result<QuerySafetyCheckResult>> ValidateTargetQuerySafetyAsync(SqlToAi.Domain.DatabaseTargetContext target, string query, bool allowSchemaOnly = false, CancellationToken cancellationToken = default)
    {
        if (_fixedFailure != null)
        {
            return Task.FromResult(_fixedFailure);
        }
        return _delegate!.ValidateTargetQuerySafetyAsync(target, query, allowSchemaOnly, cancellationToken);
    }

    public Task<SqlToAi.Domain.Result<QuerySafetyCheckResult>> ValidateTargetBatchSafetyAsync(SqlToAi.Domain.DatabaseTargetContext target, string query, CancellationToken cancellationToken = default)
    {
        if (_fixedFailure != null)
        {
            return Task.FromResult(_fixedFailure);
        }
        return _delegate!.ValidateTargetBatchSafetyAsync(target, query, cancellationToken);
    }

    private readonly Result<QuerySafetyCheckResult>? _fixedFailure;
    private readonly IQuerySafetyValidator? _delegate;

    // Delegates to the real QuerySafetyValidator so service tests do not re-implement its checks.
    public FakeQuerySafetyValidator(
        IAccessLevelProvider accessLevelProvider,
        IReadOnlyGuard readOnlyGuard)
    {
        _delegate = new QuerySafetyValidator(accessLevelProvider, readOnlyGuard);
    }

    // Returns the configured result for any input that passes the query checks, so tests of post-pipeline
    // behaviour (commit/rollback, row limits, anonymization) do not depend on access-level semantics.
    public FakeQuerySafetyValidator(QuerySafetyCheckResult result)
    {
        _delegate = new BypassReadOnlyGuardValidator(result);
    }

    public FakeQuerySafetyValidator(SqlToAiError error)
    {
        _fixedFailure = error;
    }

    public static FakeQuerySafetyValidator Create(
        bool isAllowed = true,
        AccessLevel accessLevel = AccessLevel.ReadOnly,
        SqlToAiError? error = null)
    {
        return error != null
            ? new FakeQuerySafetyValidator(error)
            : new FakeQuerySafetyValidator(
                new FakeAccessLevelProvider(isAllowed ? accessLevel : AccessLevel.None),
                new ReadOnlyGuard());
    }

    // Runs the input-only checks (empty query, multi-statement) but treats the read-only guard as a no-op;
    // the access level and read-only outcome come from the configured result.
    private sealed class BypassReadOnlyGuardValidator(QuerySafetyCheckResult result) : IQuerySafetyValidator
    {
        public Task<SqlToAi.Domain.Result<QuerySafetyCheckResult>> ValidateTargetQuerySafetyAsync(SqlToAi.Domain.DatabaseTargetContext target, string query, bool allowSchemaOnly = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(target);
            return Task.FromResult(ValidateTargetInput(target, query, rejectMultipleStatements: true));
        }

        public Task<SqlToAi.Domain.Result<QuerySafetyCheckResult>> ValidateTargetBatchSafetyAsync(SqlToAi.Domain.DatabaseTargetContext target, string query, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(target);
            return Task.FromResult(ValidateTargetInput(target, query, rejectMultipleStatements: false));
        }

        private Result<QuerySafetyCheckResult> ValidateTargetInput(DatabaseTargetContext target, string query, bool rejectMultipleStatements)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return SqlToAiError.InvalidParameters("Query must not be empty.");
            }
            if (rejectMultipleStatements && SqlMultiStatementDetector.ContainsMultipleStatements(query))
            {
                return SqlToAiError.MultipleStatementsForbidden();
            }
            return Result<QuerySafetyCheckResult>.Success(result with { Target = target });
        }
    }
}

// Available = false simulates a provider without schema-table support.
internal sealed record MockSchemaOrigin(string? BaseTableName = null, string? BaseColumnName = null, bool Available = true, string? BaseSchemaName = null);

internal sealed record MockQueryRowConfig(
    string? StringValue = null,
    int RowCount = 1,
    string ColumnName = "Name",
    MockSchemaOrigin? Origin = null,
    MockTranCountSequence? TranCountSequence = null,
    bool ThrowOnRollback = false,
    Exception? ThrowOnExecute = null);

// Simulates the @@TRANCOUNT probe results for the transaction-tampering detection without a mutating keyword.
internal sealed class MockTranCountSequence(params int[] values)
{
    private int _index;

    public int Next()
    {
        int value = values[Math.Min(_index, values.Length - 1)];
        _index++;
        return value;
    }
}

internal sealed class MockQueryConnectionFactory(MockQueryRowConfig? config = null) : IDatabaseConnectionFactory
{
    private readonly MockQueryRowConfig _config = config ?? new MockQueryRowConfig();

    public List<SqlToAi.Domain.DatabaseTargetContext> CreatedTargets { get; } = [];

    public List<bool> RequestedPoolings { get; } = [];

    public List<AccessLevel> RequestedLevels { get; } = [];

    public System.Data.Common.DbConnection CreateTargetConnection(SqlToAi.Domain.DatabaseTargetContext target, AccessLevel level, bool pooling = true)
    {
        CreatedTargets.Add(target);
        RequestedPoolings.Add(pooling);
        RequestedLevels.Add(level);
        // The mock emulates the physical endpoint: the connection's Database is the raw
        // physical database name, never the qualified caller target.
        LastConnection = BuildConnection(_config, target.DatabaseName);
        return LastConnection;
    }

    public SqlToAi.Domain.Result<System.Data.Common.DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level)
        => SqlToAi.Domain.Result<System.Data.Common.DbConnection>.Failure(
            SqlToAiError.InvalidParameters("Catalog connections are not supported by this mock."));

    public FakeDbConnection? LastConnection { get; private set; }

    public List<string> ExecutedNonQueryCommands { get; } = [];

    public List<FakeDbCommand> ExecutedReaderCommands { get; } = [];

    public List<FakeDbCommand> ExecutedCommands { get; } = [];

    public DbConnection CreateConnection(string? databaseName)
    {
        LastConnection = BuildConnection(_config, databaseName ?? TestConstants.DatabaseName);
        return LastConnection;
    }

    public DbConnection CreateConnection() => CreateConnection((string?)null);

    private FakeDbConnection BuildConnection(MockQueryRowConfig config, string physicalDatabase) =>
        new(
            conn => new FakeDbCommand(conn, new FakeDbCommandHandlers(
                ExecuteScalar: cmd => ExecuteScalar(cmd, config),
                ExecuteReader: cmd => ExecuteReader(cmd, conn, config),
                ExecuteNonQuery: cmd => RecordNonQuery(cmd))),
            new FakeDbConnectionOptions(
                Database: physicalDatabase,
                DataSource: "mock",
                ServerVersion: "16.0",
                BeginTransaction: (transactionConnection, _) => new FakeDbTransaction(
                    transactionConnection,
                    config.ThrowOnRollback ? ThrowTransactionAlreadyCompleted : null)));

    // Simulates a transaction already completed server-side before the defensive rollback.
    private static void ThrowTransactionAlreadyCompleted() =>
        throw new InvalidOperationException("This transaction has already completed; it is no longer usable.");

    private int ExecuteScalar(FakeDbCommand cmd, MockQueryRowConfig config)
    {
        ExecutedCommands.Add(cmd);
        return config.TranCountSequence != null && cmd.CommandText.Contains("@@TRANCOUNT", StringComparison.OrdinalIgnoreCase)
            ? config.TranCountSequence.Next()
            : 1;
    }

    private int RecordNonQuery(FakeDbCommand cmd)
    {
        ExecutedCommands.Add(cmd);
        ExecutedNonQueryCommands.Add(cmd.CommandText);
        return 0;
    }

    // Only reader commands set LastCommand, so the @@TRANCOUNT probe (ExecuteScalar) never overwrites the real query.
    private FakeDbDataReader ExecuteReader(FakeDbCommand cmd, FakeDbConnection conn, MockQueryRowConfig config)
    {
        conn.LastCommand = cmd;
        ExecutedCommands.Add(cmd);
        ExecutedReaderCommands.Add(cmd);
        if (config.ThrowOnExecute != null)
        {
            throw config.ThrowOnExecute;
        }
        return BuildReader(config);
    }

    private static FakeDbDataReader BuildReader(MockQueryRowConfig config)
    {
        var rows = Enumerable.Repeat<object?[]>([config.StringValue], config.RowCount).ToList();
        MockSchemaOrigin origin = config.Origin ?? new MockSchemaOrigin();
        bool hasOrigin = origin.Available
            && (origin.BaseTableName != null || origin.BaseColumnName != null || origin.BaseSchemaName != null);
        FakeSchemaTableOrigin? schemaOrigin = hasOrigin
            ? new FakeSchemaTableOrigin(origin.BaseTableName, origin.BaseColumnName, origin.BaseSchemaName)
            : null;
        return new FakeDbDataReader([config.ColumnName], rows, schemaOrigin);
    }
}

