namespace SqlToAi.Domain;

public sealed record QueryComparisonArgs(
    string DatabaseName,
    string QueryA,
    string QueryB,
    object? ParametersA = null,
    object? ParametersB = null,
    object? SharedParameters = null,
    int MaxDiffRows = 5);
