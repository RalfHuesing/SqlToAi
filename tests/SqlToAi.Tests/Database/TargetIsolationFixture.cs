using System.Data.Common;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

internal sealed record TargetRowSet(string[] Columns, object?[][] Rows);

internal sealed class OwnerOverlapBarrier(string? owner1 = null, string? owner2 = null)
{
    private readonly string _owner1 = owner1 ?? TestConstants.QualifiedDatabaseName;
    private readonly string _owner2 = owner2 ?? TestConstants.AlternateQualifiedDatabaseName;
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private bool _owner1Arrived;
    private bool _owner2Arrived;

    public Task Arrive(string ownerQualifiedName)
    {
        lock (_gate)
        {
            if (string.Equals(ownerQualifiedName, _owner1, StringComparison.Ordinal))
            {
                _owner1Arrived = true;
            }
            if (string.Equals(ownerQualifiedName, _owner2, StringComparison.Ordinal))
            {
                _owner2Arrived = true;
            }
            if (_owner1Arrived && _owner2Arrived)
            {
                _release.TrySetResult();
            }
        }
        return _release.Task;
    }

    public bool CrossOwnerOverlapReached => _release.Task.IsCompleted;
}

internal sealed class TargetRowsConnectionFactory(
    Dictionary<string, TargetRowSet> rowsByTarget,
    Func<string, string[]>? columnsFromCommand = null) : IDatabaseConnectionFactory
{
    private readonly object _gate = new();
    private readonly List<DatabaseTargetContext> _createdTargets = [];

    internal OwnerOverlapBarrier? OpenBarrier { get; set; }

    public FakeDbConnection? LastConnection { get; private set; }

    public List<DatabaseTargetContext> CreatedTargets
    {
        get { lock (_gate) { return [.. _createdTargets]; } }
    }

    private readonly List<AccessLevel> _requestedLevels = [];

    public List<AccessLevel> RequestedLevels
    {
        get { lock (_gate) { return [.. _requestedLevels]; } }
    }

    public DbConnection CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true)
    {
        lock (_gate)
        {
            _requestedLevels.Add(level);
        }
        TargetRowSet rowSet = rowsByTarget[target.QualifiedName];
        Func<FakeDbConnection, DbCommand> commandFactory = conn => new FakeDbCommand(conn, new FakeDbCommandHandlers(
            ExecuteScalar: _ => 1,
            ExecuteReader: cmd =>
            {
                conn.LastCommand = cmd;
                string[] columns = columnsFromCommand?.Invoke(cmd.CommandText) ?? rowSet.Columns;
                return new FakeDbDataReader(
                    columns,
                    rowSet.Rows,
                    // Column 0 carries a real origin (ExemptValue), column 1 has none —
                    // so the rule-provider exemption decision only ever applies to ExemptValue.
                    new FakeSchemaTableOrigin("T", "ExemptValue", "dbo"));
            },
            ExecuteNonQuery: _ => 0));
        var options = new FakeDbConnectionOptions(
            Database: target.DatabaseName,
            DataSource: "mock",
            ServerVersion: "16.0",
            BeginTransaction: (transactionConnection, _) => new FakeDbTransaction(transactionConnection));
        OwnerOverlapBarrier? barrier = OpenBarrier;
        if (barrier is not null)
        {
            string owner = target.QualifiedName;
            options = options with { OpenAsyncHook = () => barrier.Arrive(owner) };
        }
        var connection = new FakeDbConnection(commandFactory, options);
        lock (_gate)
        {
            _createdTargets.Add(target);
            LastConnection = connection;
        }
        return connection;
    }

    public Result<DbConnection> CreateCatalogConnection(string? serverAlias, AccessLevel level) => throw new NotSupportedException();

    public DbConnection CreateConnection(string? databaseName = null) => throw new NotSupportedException();
}

internal sealed class TargetRuleProvider : IAnonymizationRuleProvider
{
    private readonly object _gate = new();
    private readonly List<string> _owners = [];

    public List<string> Owners { get { lock (_gate) { return [.. _owners]; } } }

    private readonly List<AccessLevel> _levels = [];

    public List<AccessLevel> Levels { get { lock (_gate) { return [.. _levels]; } } }

    public Task<bool> IsExcludedAsync(DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _owners.Add(target.QualifiedName);
            _levels.Add(loginLevel);
        }
        return Task.FromResult(
            target.QualifiedName == TestConstants.QualifiedDatabaseName
            && string.Equals(columnName, "ExemptValue", StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed class GrantsAccessLevelProvider(SqlToAiOptions options) : IAccessLevelProvider
{
    private readonly AccessLevelProvider _inner = TestAccess.Provider(options);

    public Task<Result<TargetAccess>> GetTargetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default) =>
        _inner.GetTargetAccessAsync(target, cancellationToken);
}
