using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace SqlToAi.Tests.TestSupport;

internal sealed record FakeDbConnectionOptions(
    string Database = "MockDb",
    string DataSource = "MockServer",
    string ServerVersion = "1.0",
    Exception? OpenFailure = null,
    Func<FakeDbConnection, IsolationLevel, FakeDbTransaction>? BeginTransaction = null,
    Func<Task>? OpenAsyncHook = null);

internal sealed class FakeDbConnection : DbConnection
{
    private readonly Func<FakeDbConnection, DbCommand> _commandFactory;
    private readonly FakeDbConnectionOptions _options;
    private ConnectionState _state = ConnectionState.Closed;

    public FakeDbConnection(Func<FakeDbConnection, DbCommand> commandFactory, FakeDbConnectionOptions? options = null)
    {
        _commandFactory = commandFactory;
        _options = options ?? new FakeDbConnectionOptions();
    }

    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => _options.Database;
    public override string DataSource => _options.DataSource;
    public override string ServerVersion => _options.ServerVersion;
    public override ConnectionState State => _state;

    public FakeDbTransaction? LastTransaction { get; private set; }

    // Not set automatically: incidental probe commands (SELECT @@TRANCOUNT) must not show up here,
    // so a dispatch handler sets it only for the "real" query.
    public FakeDbCommand? LastCommand { get; set; }
    public int OpenCount { get; private set; }

    public override void Open()
    {
        OpenCount++;
        if (_options.OpenFailure is not null)
        {
            throw _options.OpenFailure;
        }
        _state = ConnectionState.Open;
    }

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        OpenCount++;
        if (_options.OpenFailure is not null)
        {
            throw _options.OpenFailure;
        }
        if (_options.OpenAsyncHook is not null)
        {
            await _options.OpenAsyncHook();
        }
        _state = ConnectionState.Open;
    }

    public override void Close() => _state = ConnectionState.Closed;

    public override void ChangeDatabase(string databaseName) { }

    protected override DbCommand CreateDbCommand() => _commandFactory(this);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (_options.BeginTransaction is null)
        {
            throw new NotSupportedException();
        }
        LastTransaction = _options.BeginTransaction(this, isolationLevel);
        return LastTransaction;
    }
}
