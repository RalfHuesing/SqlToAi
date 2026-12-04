using SqlToAi.Domain;

namespace SqlToAi.Tests.Integration;

internal static class IntegrationAssertions
{
    // Result.Error throws on a successful result, so it may only be read for failures.
    public static string FormatFailure<T>(Result<T> result)
    {
        if (result.IsFailure)
        {
            return $"{result.Error.Code}: {result.Error.Message}";
        }
        return "<success>";
    }
}
