namespace SqlToAi.Domain;

public sealed record IndexSuggestionArgs(
    string DatabaseName,
    string? TableName = null,
    double? MinScore = null,
    int Top = 10);
