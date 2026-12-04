using System.Collections.Generic;

namespace SqlToAi.Domain;

public sealed record QueryExecutionResult(
    string Data,
    bool WasAnonymized,
    IReadOnlyList<string> AnonymizedColumns,
    string AnonymizationMode,
    IReadOnlyList<string> SearchableTokenColumns = null!,
    long ElapsedMs = 0,
    int RowCount = 0,
    long CpuTimeMs = 0,
    long LogicalReads = 0)
{
    public IReadOnlyList<string> SearchableTokenColumns { get; init; } = SearchableTokenColumns ?? [];
    public AccessLevel AccessLevel { get; init; }
    public bool HasResultSet { get; init; } = true;
    public int RecordsAffected { get; init; } = -1;

    // True only when a row beyond the limit was observed.
    public bool Truncated { get; init; }
    public int RowLimit { get; init; }

    public string DescribeTruncation() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"truncated at {RowLimit} rows (row limit)");
}
