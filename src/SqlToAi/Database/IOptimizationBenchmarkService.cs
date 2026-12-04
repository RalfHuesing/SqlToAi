using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IOptimizationBenchmarkService
{
    Task<Result<OptimizationBenchmarkResult>> BenchmarkOptimizationAsync(
        QueryBenchmarkArgs args,
        CancellationToken cancellationToken = default);

    Task<Result<OptimizationBenchmarkResult>> BenchmarkOptimizationAsync(
        string databaseName,
        string queryA,
        string queryB,
        CancellationToken cancellationToken = default);
}
