using System.Data;
using System.Data.Common;

namespace SqlToAi.Tests.TestSupport;

internal sealed class FakeDbTransaction(DbConnection connection, Action? onRollback = null,
    Func<CancellationToken, Task>? onRollbackAsync = null) : DbTransaction
{
    public int CommitCount { get; private set; }
    public int RollbackCount { get; private set; }

    protected override DbConnection DbConnection => connection;

    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    public override void Commit() => CommitCount++;

    public override void Rollback()
    {
        RollbackCount++;
        onRollback?.Invoke();
    }

    public override async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RollbackCount++;
        onRollback?.Invoke();
        if (onRollbackAsync is not null) await onRollbackAsync(cancellationToken);
    }
}
