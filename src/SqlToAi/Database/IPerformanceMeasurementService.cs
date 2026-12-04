using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IPerformanceMeasurementService
{
    Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        QueryPerformanceArgs args,
        CancellationToken cancellationToken = default);

    Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(
        string databaseName,
        string query,
        CancellationToken cancellationToken = default);

    Task<Result<PerformanceMeasurementResult>> MeasurePerformanceAsync(DatabaseTargetContext target, QueryPerformanceArgs args, CancellationToken cancellationToken = default);
}
