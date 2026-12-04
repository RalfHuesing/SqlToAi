using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlToAi.Domain;

public sealed record QueryComparisonResult(
    [property: JsonPropertyName("is_equal")] bool IsEqual,
    [property: JsonPropertyName("schema_match")] bool SchemaMatch,
    [property: JsonPropertyName("count_match")] bool CountMatch,
    [property: JsonPropertyName("row_count_a")] long RowCountA,
    [property: JsonPropertyName("row_count_b")] long RowCountB,
    [property: JsonPropertyName("schema_differences")] IReadOnlyList<string> SchemaDifferences,
    [property: JsonPropertyName("rows_in_a_not_in_b")] IReadOnlyList<JsonElement> RowsInANotInB,
    [property: JsonPropertyName("rows_in_b_not_in_a")] IReadOnlyList<JsonElement> RowsInBNotInA)
{
    [JsonPropertyName("was_anonymized")]
    public bool WasAnonymized { get; init; }

    [JsonPropertyName("anonymized_columns")]
    public IReadOnlyList<string> AnonymizedColumns { get; init; } = [];
}
