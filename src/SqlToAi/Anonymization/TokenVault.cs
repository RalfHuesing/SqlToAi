using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public sealed class TokenVault : ITokenVault
{
    private readonly ConcurrentDictionary<DatabaseTargetContext, ScopeState> _scopes = new();
    private readonly ConcurrentDictionary<string, ScopeState> _tokenOwners = new(StringComparer.Ordinal);
    private long _counter;

    public string GetOrAddToken(string value, string prefix, string suffix, DatabaseTargetContext target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return GetOrAddToken(value, prefix, suffix, GetScope(target));
    }

    public void Store(string token, string value, DatabaseTargetContext target)
    {
        ArgumentNullException.ThrowIfNull(target);
        Store(token, value, GetScope(target));
    }

    public bool TryResolve(string token, DatabaseTargetContext target, [NotNullWhen(true)] out string? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        return GetScope(target).TokenToValue.TryGetValue(token, out value);
    }

    private ScopeState GetScope(DatabaseTargetContext target) =>
        _scopes.GetOrAdd(target, _ => new ScopeState());

    private void Store(string token, string value, ScopeState scope)
    {
        // GetOrAdd is atomic: under competing stores for the same text in different scopes, the
        // first caller becomes the immutable owner and every later caller is rejected. Binding a
        // foreign-owned token to another scope would break token non-resolution across targets.
        ScopeState owner = _tokenOwners.GetOrAdd(token, scope);
        if (!ReferenceEquals(owner, scope))
        {
            throw new InvalidOperationException(
                "The token is already owned by another target scope and cannot be bound to a different one.");
        }

        scope.TokenToValue[token] = value;
    }

    private string GetOrAddToken(string value, string prefix, string suffix, ScopeState scope)
    {
        // The lock keeps issuance atomic per scope: under parallel calls for the same value,
        // exactly one token is minted and mapped, so same-scope reuse holds even in a race.
        lock (scope.IssuanceLock)
        {
            if (scope.ValueToToken.TryGetValue(value, out string? existing))
            {
                return existing;
            }

            string token = MintToken(prefix, suffix, scope);
            scope.TokenToValue[token] = value;
            scope.ValueToToken[value] = token;
            return token;
        }
    }

    private string MintToken(string prefix, string suffix, ScopeState scope)
    {
        // Reserve the next identifier text atomically; text already reserved by an explicit Store
        // (owned by any scope) is skipped, so minted tokens can never collide with reserved ones.
        // The counter is 64-bit, so identifiers are never reused within the process lifetime.
        while (true)
        {
            long id = Interlocked.Increment(ref _counter);
            string token = $"{prefix}T{id}{suffix}";
            if (_tokenOwners.TryAdd(token, scope))
            {
                return token;
            }
        }
    }

    private sealed class ScopeState
    {
        public object IssuanceLock { get; } = new();
        public ConcurrentDictionary<string, string> TokenToValue { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> ValueToToken { get; } = new(StringComparer.Ordinal);
    }
}
