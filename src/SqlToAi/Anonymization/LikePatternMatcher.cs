using System.Text;
using System.Text.RegularExpressions;
using SqlToAi.Security;

namespace SqlToAi.Anonymization;

internal static class LikePatternMatcher
{
    private static readonly TimeSpan RegexTimeout = SecurityConstants.DefaultRegexTimeout;

    public static bool IsMatch(string text, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        string regexPattern = "^" + ToRegexPattern(pattern) + "$";

        try
        {
            return Regex.IsMatch(text, regexPattern, RegexOptions.IgnoreCase, RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static int SpecificityScore(string pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern == "%")
        {
            return 0;
        }
        return pattern.Contains('%') || pattern.Contains('_') ? 1 : 2;
    }

    private static string ToRegexPattern(string pattern)
    {
        var sb = new StringBuilder(pattern.Length * 2);
        foreach (char c in pattern)
        {
            switch (c)
            {
                case '%':
                    sb.Append(".*");
                    break;
                case '_':
                    sb.Append('.');
                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        return sb.ToString();
    }
}
