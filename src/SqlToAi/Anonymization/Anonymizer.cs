using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public sealed class Anonymizer : IAnonymizer
{
    private readonly SqlToAiOptions _options;
    private readonly ITokenVault _tokenVault;

    public Anonymizer(IOptions<SqlToAiOptions> options, ITokenVault tokenVault)
    {
        _options = options.Value;
        _tokenVault = tokenVault;
    }

    public string Anonymize(string columnName, string originalValue)
    {
        return Anonymize(originalValue, new AnonymizationColumnContext(null, columnName, null));
    }

    public string Anonymize(string originalValue, AnonymizationColumnContext context)
    {
        if (string.IsNullOrEmpty(originalValue) || IsColumnExcluded(context))
        {
            return originalValue;
        }

        return RunAnonymization(originalValue, _options.Anonymizer.DefaultMode);
    }

    public string Tokenize(string originalValue, AnonymizationColumnContext context, DatabaseTargetContext target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrEmpty(originalValue) || IsColumnExcluded(context))
        {
            return originalValue;
        }

        var tokenization = _options.Anonymizer.Tokenization;
        if (!tokenization.IsUsable)
        {
            return RunAnonymization(originalValue, _options.Anonymizer.DefaultMode);
        }

        return _tokenVault.GetOrAddToken(originalValue, tokenization.Prefix, tokenization.Suffix, target);
    }

    // `context` is intentionally unused: per-column exclusions are decided upstream via
    // IAnonymizationRuleProvider (needs async DB access); only the global master switch applies here.
    private bool IsColumnExcluded(AnonymizationColumnContext context)
    {
        return !_options.Anonymizer.Enabled;
    }

    private static string RunAnonymization(string value, string mode)
    {
        if (string.Equals(mode, AnonymizationMode.Hash, StringComparison.OrdinalIgnoreCase))
        {
            return HashValue(value);
        }

        return Scramble(value);
    }

    private static string Scramble(string val)
    {
        int seed = GetStableHashCode(val);
        var rand = new Random(seed);

        var sb = new StringBuilder(val.Length);
        foreach (char c in val)
        {
            if (char.IsAsciiLetterUpper(c))
            {
                sb.Append((char)rand.Next('A', 'Z' + 1));
            }
            else if (char.IsAsciiLetterLower(c))
            {
                sb.Append((char)rand.Next('a', 'z' + 1));
            }
            else if (char.IsDigit(c))
            {
                sb.Append((char)rand.Next('0', '9' + 1));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static int GetStableHashCode(string val)
    {
        // 32-bit FNV-1a constants — see http://www.isthe.com/chongo/tech/comp/fnv/
        const uint FnvOffsetBasis32 = 2166136261u;
        const uint FnvPrime32 = 16777619u;

        uint hash = FnvOffsetBasis32;
        foreach (char c in val)
        {
            hash ^= c;
            hash *= FnvPrime32;
        }
        return (int)hash;
    }

    private static string HashValue(string val)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(val));
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (byte b in bytes)
        {
            sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
