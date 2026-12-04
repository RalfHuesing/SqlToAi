using System.Text.Json;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Mcp;

using static SqlToAi.Tests.Mcp.ToolDispatcherTestHelper;

namespace SqlToAi.Tests.Mcp;

public sealed class ComparisonResponseTextTests
{
    private const string Token = "§§§T1§§§";

    private static readonly JsonElement[] Samples =
    [
        JsonDocument.Parse("{\"Adresse\":19,\"Name1\":\"" + Token + "\",\"Ort\":\"Müller \\\"&\\\" Söhne\",\"Rest\":null,\"Preis\":1.5,\"Datum\":\"2026-01-02T03:04:05\"}")
            .RootElement.Clone()
    ];

    private static QueryComparisonResult Differing() =>
        new(false, true, true, 2, 2, [], Samples, []) { WasAnonymized = true };

    private static readonly (string, object)[] CompareArguments =
    [
        (McpConstants.ArgDatabase, TestConstants.QualifiedDatabaseName),
        (McpConstants.ArgQueryA, "SELECT 1"),
        (McpConstants.ArgQueryB, "SELECT 2")
    ];

    [Fact]
    public async Task CompareQueries_WritesSamplesAsArraysOfObjects_WithVerbatimText()
    {
        var dispatcher = BuildDispatcher(analysis: Analysis(comparison: new FakeQueryComparisonService { Response = Differing() }));

        var response = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolCompareQueries, CompareArguments), TestContext.Current.CancellationToken);

        string text = response.Content[0].Text!;
        Assert.False(response.IsError);
        Assert.Contains(Token, text, StringComparison.Ordinal);
        Assert.Contains("Müller \\\"&\\\" Söhne", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u00A7", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u00FC", text, StringComparison.OrdinalIgnoreCase);

        using var document = JsonDocument.Parse(text);
        JsonElement samples = document.RootElement.GetProperty("rows_in_a_not_in_b");
        Assert.Equal(JsonValueKind.Array, samples.ValueKind);
        JsonElement row = Assert.Single(samples.EnumerateArray());
        Assert.Equal(["Adresse", "Name1", "Ort", "Rest", "Preis", "Datum"], row.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Number, row.GetProperty("Adresse").ValueKind);
        Assert.Equal(Token, row.GetProperty("Name1").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("Rest").ValueKind);
        Assert.Equal(1.5, row.GetProperty("Preis").GetDouble());
        Assert.Equal("2026-01-02T03:04:05", row.GetProperty("Datum").GetString());
        Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("rows_in_b_not_in_a").ValueKind);
        Assert.Empty(document.RootElement.GetProperty("rows_in_b_not_in_a").EnumerateArray());
    }

    [Fact]
    public async Task CompareQueries_WritesEmptyArrays_WhenEqual()
    {
        var dispatcher = BuildDispatcher();

        var response = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolCompareQueries, CompareArguments), TestContext.Current.CancellationToken);

        string text = response.Content[0].Text!;
        Assert.Contains("\"rows_in_a_not_in_b\":[]", text, StringComparison.Ordinal);
        Assert.Contains("\"rows_in_b_not_in_a\":[]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BenchmarkOptimization_EmbedsTheSamplesAsArrays_WithVerbatimText()
    {
        var benchmark = new FakeOptimizationBenchmarkService { Comparison = Differing() };
        var dispatcher = BuildDispatcher(analysis: Analysis(benchmark: benchmark));

        var response = await dispatcher.DispatchAsync(
            Call(McpConstants.ToolBenchmarkOptimization, CompareArguments), TestContext.Current.CancellationToken);

        string text = response.Content[0].Text!;
        Assert.Contains(Token, text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u00A7", text, StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(text);
        JsonElement comparison = document.RootElement.GetProperty("comparison");
        Assert.Equal(JsonValueKind.Array, comparison.GetProperty("rows_in_a_not_in_b").ValueKind);
        Assert.Equal(Token, comparison.GetProperty("rows_in_a_not_in_b")[0].GetProperty("Name1").GetString());
        Assert.Empty(comparison.GetProperty("rows_in_b_not_in_a").EnumerateArray());
    }

    private static DatabaseAnalysisServices Analysis(
        FakeQueryComparisonService? comparison = null, FakeOptimizationBenchmarkService? benchmark = null) =>
        new(new FakePerformanceMeasurementService(),
            comparison ?? new FakeQueryComparisonService(),
            benchmark ?? new FakeOptimizationBenchmarkService(),
            new FakeIndexSuggestionService());
}
