using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace SqlToAi.Tests.TestSupport;

internal sealed record FakeDbCommandHandlers(
    Func<FakeDbCommand, DbDataReader>? ExecuteReader = null,
    Func<FakeDbCommand, object?>? ExecuteScalar = null,
    Func<FakeDbCommand, int>? ExecuteNonQuery = null,
    Func<FakeDbCommand, CancellationToken, Task<int>>? ExecuteNonQueryAsync = null,
    Func<FakeDbCommand, CancellationToken, Task<DbDataReader>>? ExecuteReaderAsync = null);

internal class FakeDbCommand(DbConnection? connection, FakeDbCommandHandlers? handlers = null) : DbCommand
{
    private readonly FakeDbCommandHandlers _handlers = handlers ?? new FakeDbCommandHandlers();
    private readonly FakeDbParameterCollection _parameters = new();

    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;

    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }

    [AllowNull]
    protected override DbConnection? DbConnection { get; set; } = connection;

    protected override DbParameterCollection DbParameterCollection => _parameters;
    protected override DbTransaction? DbTransaction { get; set; }

    public override void Cancel() { }
    public override void Prepare() { }

    public override int ExecuteNonQuery() => _handlers.ExecuteNonQuery?.Invoke(this) ?? 0;

    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
        _handlers.ExecuteNonQueryAsync?.Invoke(this, cancellationToken) ?? base.ExecuteNonQueryAsync(cancellationToken);

    public override object? ExecuteScalar() => _handlers.ExecuteScalar?.Invoke(this);

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        _handlers.ExecuteReader?.Invoke(this)
        ?? throw new NotSupportedException("This fake command has no ExecuteReader handler configured.");

    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
        _handlers.ExecuteReaderAsync?.Invoke(this, cancellationToken) ?? base.ExecuteDbDataReaderAsync(behavior, cancellationToken);

    protected override DbParameter CreateDbParameter() => new FakeDbParameter();
}
