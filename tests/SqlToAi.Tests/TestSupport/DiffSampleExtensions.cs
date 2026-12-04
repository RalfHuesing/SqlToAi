using System.Text.Json;

namespace SqlToAi.Tests.TestSupport;

internal static class DiffSampleExtensions
{
    public static string Raw(this IReadOnlyList<JsonElement> rows) => string.Join('\n', rows.Select(row => row.GetRawText()));
}
