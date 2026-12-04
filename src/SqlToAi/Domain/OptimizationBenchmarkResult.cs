using System.Text.Json.Serialization;

namespace SqlToAi.Domain;

public sealed record MetricDelta(
    [property: JsonPropertyName("baseline_value")] long BaselineValue,
    [property: JsonPropertyName("candidate_value")] long CandidateValue,
    [property: JsonPropertyName("absolute_delta")] long AbsoluteDelta,
    [property: JsonPropertyName("percentage_delta")] double PercentageDelta);

public sealed record BenchmarkMetricsDelta(
    [property: JsonPropertyName("cpu_time")] MetricDelta CpuTime,
    [property: JsonPropertyName("elapsed_time")] MetricDelta ElapsedTime,
    [property: JsonPropertyName("logical_reads")] MetricDelta LogicalReads,
    [property: JsonPropertyName("physical_reads")] MetricDelta PhysicalReads);

public sealed record OptimizationBenchmarkResult(
    [property: JsonPropertyName("database")] string Database,
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("comparison")] QueryComparisonResult Comparison,
    [property: JsonPropertyName("performance_a")] PerformanceMeasurementResult PerformanceA,
    [property: JsonPropertyName("performance_b")] PerformanceMeasurementResult PerformanceB,
    [property: JsonPropertyName("deltas")] BenchmarkMetricsDelta Deltas);
