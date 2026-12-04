namespace SqlToAi.Domain;

public sealed record QueryBenchmarkArgs(
    string DatabaseName,
    string QueryA,
    string QueryB,
    object? ParametersA = null,
    object? ParametersB = null,
    object? SharedParameters = null,
    int WarmupRuns = 1,
    int ExecutionRuns = 1);
