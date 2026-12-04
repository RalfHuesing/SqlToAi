namespace SqlToAi.Database;

public interface IDataRowWriter : IAsyncDisposable
{
    Task WriteHeaderAsync(IReadOnlyList<ExportColumnInfo> columns, CancellationToken cancellationToken = default);

    Task WriteRowAsync(IReadOnlyList<ExportColumnInfo> columns, object?[] values, CancellationToken cancellationToken = default);

    Task FlushAsync(CancellationToken cancellationToken = default);
}
