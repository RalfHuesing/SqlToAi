namespace SqlToAi.Domain;

public sealed record QueryPerformanceArgs(
    string DatabaseName,
    string Query,
    object? Parameters = null,
    int WarmupRuns = 1,
    int ExecutionRuns = 1,
    bool IncludePlanAnalysis = true);
