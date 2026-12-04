using System.Text.RegularExpressions;
using SqlToAi.Security;

namespace SqlToAi.Domain;

internal static class GlobMatcher
{
    private static readonly TimeSpan RegexTimeout = SecurityConstants.DefaultRegexTimeout;

    // The caller chooses the outcome of a regex timeout: an exclusion list must match (fail closed), a filter must not.
    // `*` matches any sequence of characters, `?` exactly one; everything else is literal. An empty pattern never matches.
    public static bool IsMatch(string text, string pattern, bool matchOnTimeout)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        string regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";

        try
        {
            // Singleline: database names may contain line breaks, which `.` must not skip.
            return Regex.IsMatch(text, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return matchOnTimeout;
        }
    }
}
