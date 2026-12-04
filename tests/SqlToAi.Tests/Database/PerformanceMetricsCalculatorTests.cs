using SqlToAi.Database;

namespace SqlToAi.Tests.Database;

public sealed class PerformanceMetricsCalculatorTests
{
    private static IReadOnlyList<string> MakeRunMessages(
        long cpuMs, long elapsedMs,
        long logicalReads = 10, long physicalReads = 0, long readAheadReads = 0)
    {
        return
        [
            $"SQL Server Execution Times:\r\n   CPU time = {cpuMs} ms,  elapsed time = {elapsedMs} ms.",
            $"Table 'Orders'. Scan count 1, logical reads {logicalReads}, " +
            $"physical reads {physicalReads}, read-ahead reads {readAheadReads}."
        ];
    }

    [Fact]
    public void Compute_SingleRun_ReturnsNullMinMax()
    {
        var perRun = new List<IReadOnlyList<string>> { MakeRunMessages(cpuMs: 100, elapsedMs: 200) };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 1);

        Assert.Equal(100L, result.CpuTimeMs);
        Assert.Equal(200L, result.ElapsedTimeMs);
        Assert.Null(result.MinCpuMs);
        Assert.Null(result.MaxCpuMs);
        Assert.Null(result.MinElapsedMs);
        Assert.Null(result.MaxElapsedMs);
    }

    [Fact]
    public void Compute_ClientElapsed_IsAveragedWithFractionalMillisecondsWhileServerTimeStaysZero()
    {
        var perRun = new List<IReadOnlyList<string>> { MakeRunMessages(cpuMs: 0, elapsedMs: 0), MakeRunMessages(cpuMs: 0, elapsedMs: 0) };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 2, clientElapsedMsPerRun: [0.25, 0.5]);

        Assert.Equal(0L, result.CpuTimeMs);
        Assert.Equal(0L, result.ElapsedTimeMs);
        Assert.Equal(0.375, result.ClientElapsedMs);
    }

    [Fact]
    public void Compute_WithoutClientTimings_LeavesClientElapsedNull()
    {
        var perRun = new List<IReadOnlyList<string>> { MakeRunMessages(cpuMs: 1, elapsedMs: 2) };

        Assert.Null(PerformanceMetricsCalculator.Compute(perRun, execRuns: 1).ClientElapsedMs);
        Assert.Null(PerformanceMetricsCalculator.Compute(perRun, execRuns: 1, clientElapsedMsPerRun: []).ClientElapsedMs);
    }

    [Fact]
    public void Compute_ThreeRuns_ReturnsCorrectAvgMinMax()
    {
        var perRun = new List<IReadOnlyList<string>>
        {
            MakeRunMessages(cpuMs: 100, elapsedMs: 110),
            MakeRunMessages(cpuMs: 200, elapsedMs: 220),
            MakeRunMessages(cpuMs: 150, elapsedMs: 165)
        };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 3);

        Assert.Equal(150L, result.CpuTimeMs);
        Assert.Equal(165L, result.ElapsedTimeMs);
        Assert.Equal(100L, result.MinCpuMs);
        Assert.Equal(200L, result.MaxCpuMs);
        Assert.Equal(110L, result.MinElapsedMs);
        Assert.Equal(220L, result.MaxElapsedMs);
    }

    [Fact]
    public void Compute_TwoRuns_AllFieldsPresent()
    {
        var perRun = new List<IReadOnlyList<string>>
        {
            MakeRunMessages(cpuMs: 50, elapsedMs: 60, logicalReads: 5),
            MakeRunMessages(cpuMs: 70, elapsedMs: 80, logicalReads: 15)
        };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 2);

        Assert.Equal(60L,  result.CpuTimeMs);
        Assert.Equal(70L,  result.ElapsedTimeMs);
        Assert.Equal(10L,  result.LogicalReads);
        Assert.Equal(50L,  result.MinCpuMs);
        Assert.Equal(70L,  result.MaxCpuMs);
        Assert.Equal(60L,  result.MinElapsedMs);
        Assert.Equal(80L,  result.MaxElapsedMs);
    }

    [Fact]
    public void Compute_EmptyRunMessages_ReturnsZeroMetricsNullMinMax()
    {
        var perRun = new List<IReadOnlyList<string>> { Array.Empty<string>() };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 1);

        Assert.Equal(0L, result.CpuTimeMs);
        Assert.Equal(0L, result.ElapsedTimeMs);
        Assert.Null(result.MinCpuMs);
        Assert.Null(result.MaxCpuMs);
    }

    [Fact]
    public void Compute_MixedZeroAndNonZeroRuns_MinIsZeroNotNull()
    {
        var perRun = new List<IReadOnlyList<string>>
        {
            MakeRunMessages(cpuMs: 0, elapsedMs: 0),
            MakeRunMessages(cpuMs: 50, elapsedMs: 60)
        };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 2);

        Assert.Equal(0L, result.MinCpuMs);
        Assert.Equal(0L, result.MinElapsedMs);
        Assert.Equal(50L, result.MaxCpuMs);
        Assert.Equal(60L, result.MaxElapsedMs);
    }

    [Fact]
    public void Compute_AllRunsZero_MinMaxAreZeroNotNull()
    {
        var perRun = new List<IReadOnlyList<string>>
        {
            MakeRunMessages(cpuMs: 0, elapsedMs: 0),
            MakeRunMessages(cpuMs: 0, elapsedMs: 0)
        };

        var result = PerformanceMetricsCalculator.Compute(perRun, execRuns: 2);

        Assert.Equal(0L, result.MinCpuMs);
        Assert.Equal(0L, result.MaxCpuMs);
        Assert.Equal(0L, result.MinElapsedMs);
        Assert.Equal(0L, result.MaxElapsedMs);
    }

    [Fact]
    public void ParseRunMessages_GermanStatistics_ReturnsAllMetrics()
    {
        var result = PerformanceMetricsCalculator.ParseRunMessages(
        [
            "CPU-Zeit = 15 ms, verstrichene Zeit = 12 ms.",
            "logische Lesevorgänge 3, physische Lesevorgänge 0, Read-Ahead-Lesevorgänge 0"
        ]);

        Assert.Equal((15L, 12L, 3L, 0L, 0L, true), result);
    }

    [Theory]
    [InlineData("Table 'Orders'. Scan count 1, logical reads 7, physical reads 2, read-ahead reads 1, " +
        "LOB logical reads 100, LOB physical reads 50, LOB read-ahead reads 25.", 7L, 2L, 1L)]
    [InlineData("Table 'Orders'. Scan count 1, logische Lesevorgänge 8, physische Lesevorgänge 3, " +
        "Read-Ahead-Lesevorgänge 2, LOB logische Lesevorgänge 100, LOB physische Lesevorgänge 50, " +
        "LOB Read-Ahead-Lesevorgänge 25.", 8L, 3L, 2L)]
    [InlineData("Tabelle: \"Orders\". Anzahl von Überprüfungen: 1, logische Lesevorgänge: 99, physische Lesevorgänge: 2, " +
        "Lesevorgänge Auslagerungsserver: 0, Read-Ahead-Lesevorgänge: 1, Read-Ahead-Lesevorgänge Auslagerungsserver: 0, " +
        "logische LOB-Lesevorgänge: 10, physische LOB-Lesevorgänge: 5, LOB-Lesevorgänge Auslagerungsserver: 0, " +
        "LOB-Read-Ahead-Lesevorgänge: 2, LOB-Read-Ahead-Lesevorgänge Auslagerungsserver: 0.", 99L, 2L, 1L)]
    [InlineData("Table 'Orders'. Scan count: 1, logical reads: 50, physical reads: 4, " +
        "page server reads: 1, read-ahead reads: 3, page server read-ahead reads: 0, " +
        "lob logical reads: 20, lob physical reads: 10, lob page server reads: 0, " +
        "lob read-ahead reads: 5, lob page server read-ahead reads: 0.", 50L, 4L, 3L)]
    public void ParseRunMessages_IoOnlyRun_IsMatchedAndCountsNonLobReads(
        string ioMessage, long logicalReads, long physicalReads, long readAheadReads)
    {
        var result = PerformanceMetricsCalculator.ParseRunMessages([ioMessage]);

        Assert.Equal((0L, 0L, logicalReads, physicalReads, readAheadReads, true), result);
    }

    [Fact]
    public void ParseRunMessages_GermanExecutionTimesWithPrefix_ReturnsMetrics()
    {
        var result = PerformanceMetricsCalculator.ParseRunMessages(
        [
            "\r\n SQL Server-Ausführungszeiten:\r\n, CPU-Zeit = 10 ms, verstrichene Zeit = 25 ms."
        ]);

        Assert.Equal((10L, 25L, 0L, 0L, 0L, true), result);
    }

    [Fact]
    public void ParseRunMessages_SumsCompileAndExecutionLinesAcrossLanguagesOnce()
    {
        var result = PerformanceMetricsCalculator.ParseRunMessages(
        [
            "Compile: CPU time = 4 ms, elapsed time = 5 ms. " +
            "Execution: CPU time = 5 ms, elapsed time = 6 ms.",
            "Execution: CPU-Zeit = 6 ms, verstrichene Zeit = 7 ms.",
            "Compile: logical reads 2, physical reads 0, read-ahead reads 0. " +
            "Execution: logical reads 4, physical reads 0, read-ahead reads 0.",
            "Execution: logische Lesevorgänge 3, physische Lesevorgänge 1, Read-Ahead-Lesevorgänge 0",
            "CPU time = 10 ms, elapsed time = 11 ms; CPU-Zeit = 99 ms, verstrichene Zeit = 99 ms.",
            "logical reads 4, physical reads 0, read-ahead reads 0; logische Lesevorgänge 99, " +
            "physische Lesevorgänge 99, Read-Ahead-Lesevorgänge 99"
        ]);

        Assert.Equal((25L, 29L, 13L, 1L, 0L, true), result);
    }
}
