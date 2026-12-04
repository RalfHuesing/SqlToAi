using SqlToAi.Domain;

namespace SqlToAi.Database;

public sealed record DataExportRequest(
    string Database,
    string Query,
    string OutputPath,
    string? Format = null,
    bool Overwrite = false,
    int? RequestedRowLimit = null,
    object? Parameters = null);

public interface IDataExportService
{
    Task<Result<DataExportResult>> ExportDataAsync(DataExportRequest request, CancellationToken cancellationToken = default);
}
