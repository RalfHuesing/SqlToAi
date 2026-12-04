using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Security;

namespace SqlToAi.Database;

// Substitute only inside real string literal content (never comments, identifiers or aliases).
// Tokens the vault does not recognize (forged, guessed, never issued) stay ordinary literal text.
public sealed class QueryTokenResolver : IQueryTokenResolver
{
    private readonly ITokenVault _vault;
    private readonly TokenizationOptions _options;
    private readonly Regex? _tokenPattern;

    public QueryTokenResolver(ITokenVault vault, IOptions<SqlToAiOptions> options)
    {
        _vault = vault;
        _options = options.Value.Anonymizer.Tokenization;
        _tokenPattern = _options.IsUsable ? BuildTokenPattern(_options) : null;
    }

    public string ResolveTokens(string query, Domain.DatabaseTargetContext target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ResolveTokensCore(query, token =>
            _vault.TryResolve(token, target, out string? realValue) ? realValue : null);
    }

    private string ResolveTokensCore(string query, Func<string, string?> resolveValue)
    {
        if (_tokenPattern is null || string.IsNullOrEmpty(query))
        {
            return query;
        }

        var ranges = SqlLiteralScanner.GetLiteralContentRanges(query);
        if (ranges.Count == 0)
        {
            return query;
        }

        var sb = new StringBuilder(query.Length);
        int cursor = 0;
        foreach ((int start, int length) in ranges)
        {
            sb.Append(query, cursor, start - cursor);
            sb.Append(ResolveTokensInLiteral(query.Substring(start, length), resolveValue));
            cursor = start + length;
        }
        sb.Append(query, cursor, query.Length - cursor);
        return sb.ToString();
    }

    private string ResolveTokensInLiteral(string literalContent, Func<string, string?> resolveValue) =>
        _tokenPattern!.Replace(literalContent, match =>
        {
            string? realValue = resolveValue(match.Value);
            return realValue is null ? match.Value : EscapeForSqlLiteral(realValue);
        });

    private static string EscapeForSqlLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static Regex BuildTokenPattern(TokenizationOptions options)
    {
        string pattern = Regex.Escape(options.Prefix) + "[A-Za-z0-9_-]+" + Regex.Escape(options.Suffix);
        return new Regex(pattern, RegexOptions.None, SecurityConstants.DefaultRegexTimeout);
    }
}
