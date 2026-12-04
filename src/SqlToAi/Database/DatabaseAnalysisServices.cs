namespace SqlToAi.Database;

public sealed record DatabaseAnalysisServices(
    IPerformanceMeasurementService PerformanceMeasurement,
    IQueryComparisonService QueryComparison,
    IOptimizationBenchmarkService Benchmark,
    IIndexSuggestionService IndexSuggestion);
