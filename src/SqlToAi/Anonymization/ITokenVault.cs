using System.Diagnostics.CodeAnalysis;
using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public interface ITokenVault
{
    string GetOrAddToken(string value, string prefix, string suffix, DatabaseTargetContext target);

    void Store(string token, string value, DatabaseTargetContext target);

    bool TryResolve(string token, DatabaseTargetContext target, [NotNullWhen(true)] out string? value);
}
