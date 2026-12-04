using System.Globalization;
using System.Text.RegularExpressions;
using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Database;

internal static partial class PerformanceMetricsCalculator
{
    [GeneratedRegex(@"CPU time\s*=\s*(\d+)\s*ms,\s+elapsed time\s*=\s*(\d+)\s*ms", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: SecurityConstants.DefaultRegexTimeoutMs)]
    private static partial Regex CpuTimeRegex();

    [GeneratedRegex(@"CPU-Zeit\s*=\s*(\d+)\s*ms,\s+verstrichene Zeit\s*=\s*(\d+)\s*ms", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: SecurityConstants.DefaultRegexTimeoutMs)]
    private static partial Regex GermanCpuTimeRegex();

    [GeneratedRegex(@"(?<!LOB[\s\-])logical reads:?\s*(\d+),\s*physical reads:?\s*(\d+),\s*(?:page server reads:?\s*\d+,\s*)?read-ahead reads:?\s*(\d+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: SecurityConstants.DefaultRegexTimeoutMs)]
    private static partial Regex IoReadsRegex();

    [GeneratedRegex(@"(?<!LOB[\s\-])logische Lesevorgänge:?\s*(\d+),\s*physische Lesevorgänge:?\s*(\d+),\s*(?:Lesevorgänge Auslagerungsserver:?\s*\d+,\s*)?Read-?Ahead-Lesevorgänge:?\s*(\d+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: SecurityConstants.DefaultRegexTimeoutMs)]
    private static partial Regex GermanIoReadsRegex();

    public static PerformanceMetrics Compute(
        IReadOnlyList<IReadOnlyList<string>> perRunMessages, int execRuns, IReadOnlyList<double>? clientElapsedMsPerRun = null)
    {
        long totalCpu = 0, totalElapsed = 0, totalLogical = 0, totalPhysical = 0, totalReadAhead = 0;
        long minCpu = long.MaxValue, maxCpu = long.MinValue;
        long minElapsed = long.MaxValue, maxElapsed = long.MinValue;

        foreach (var runMessages in perRunMessages)
        {
            var (runCpu, runElapsed, runLogical, runPhysical, runReadAhead, runHasMatch) = ParseRunMessages(runMessages);
            totalCpu      += runCpu;
            totalElapsed  += runElapsed;
            totalLogical  += runLogical;
            totalPhysical += runPhysical;
            totalReadAhead += runReadAhead;

            if (runHasMatch)
            {
                minCpu     = Math.Min(minCpu,     runCpu);
                maxCpu     = Math.Max(maxCpu,     runCpu);
                minElapsed = Math.Min(minElapsed, runElapsed);
                maxElapsed = Math.Max(maxElapsed, runElapsed);
            }
        }

        bool multiRun = execRuns > 1;
        int divisor   = execRuns > 0 ? execRuns : 1;

        return new PerformanceMetrics(
            CpuTimeMs:      totalCpu      / divisor,
            ElapsedTimeMs:  totalElapsed  / divisor,
            LogicalReads:   totalLogical  / divisor,
            PhysicalReads:  totalPhysical / divisor,
            ReadAheadReads: totalReadAhead / divisor,
            MinElapsedMs:   OrNullIfSingleRun(multiRun, minElapsed, long.MaxValue),
            MaxElapsedMs:   OrNullIfSingleRun(multiRun, maxElapsed, long.MinValue),
            MinCpuMs:       OrNullIfSingleRun(multiRun, minCpu,     long.MaxValue),
            MaxCpuMs:       OrNullIfSingleRun(multiRun, maxCpu,     long.MinValue),
            ClientElapsedMs: clientElapsedMsPerRun is { Count: > 0 }
                ? Math.Round(clientElapsedMsPerRun.Average(), 3, MidpointRounding.AwayFromZero)
                : null);
    }

    private static long? OrNullIfSingleRun(bool multiRun, long value, long sentinel) =>
        multiRun && value != sentinel ? value : null;

    internal static (long Cpu, long Elapsed, long Logical, long Physical, long ReadAhead, bool HasMatch) ParseRunMessages(
        IReadOnlyList<string> messages)
    {
        long cpu = 0, elapsed = 0, logical = 0, physical = 0, readAhead = 0;
        bool hasMatch = false;
        foreach (string msg in messages)
        {
            var cpuMatches = CpuTimeRegex().Matches(msg);
            if (cpuMatches.Count == 0)
            {
                cpuMatches = GermanCpuTimeRegex().Matches(msg);
            }

            foreach (Match cpuMatch in cpuMatches)
            {
                hasMatch = true;
                cpu     += long.Parse(cpuMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                elapsed += long.Parse(cpuMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            }

            var ioMatches = IoReadsRegex().Matches(msg);
            if (ioMatches.Count == 0)
            {
                ioMatches = GermanIoReadsRegex().Matches(msg);
            }

            foreach (Match ioMatch in ioMatches)
            {
                hasMatch = true;
                logical   += long.Parse(ioMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                physical  += long.Parse(ioMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                readAhead += long.Parse(ioMatch.Groups[3].Value, CultureInfo.InvariantCulture);
            }
        }
        return (cpu, elapsed, logical, physical, readAhead, hasMatch);
    }
}
