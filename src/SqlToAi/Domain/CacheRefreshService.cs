using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;

namespace SqlToAi.Domain;

/// <summary>Outcome of a cache refresh: the canonical alias (null for all servers) and the cleared entry count.</summary>
public sealed record CacheRefreshResult(
    [property: JsonPropertyName("server"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Server,
    [property: JsonPropertyName("cleared_entries")] int ClearedEntries);

/// <summary>Invalidates the registered in-memory caches.</summary>
public interface ICacheRefreshService
{
    /// <summary>
    /// Clears all registered caches, optionally limited to one server alias. An unknown alias
    /// returns the catalog error for invalid parameters and clears nothing.
    /// </summary>
    /// <param name="server">Configured server alias (case-insensitive), or null for all servers.</param>
    Result<CacheRefreshResult> Refresh(string? server);
}

/// <summary>
/// Clears every <see cref="IRefreshableCache"/> registered in dependency injection. Further
/// caches take part by registering themselves as <see cref="IRefreshableCache"/>.
/// </summary>
public sealed class CacheRefreshService : ICacheRefreshService
{
    private readonly IReadOnlyList<IRefreshableCache> _caches;
    private readonly DatabaseTargetResolver _targets;

    /// <summary>Initializes a new instance of the <see cref="CacheRefreshService"/> class.</summary>
    public CacheRefreshService(IEnumerable<IRefreshableCache> caches, IOptions<SqlToAiOptions> options)
    {
        ArgumentNullException.ThrowIfNull(caches);
        ArgumentNullException.ThrowIfNull(options);
        _caches = caches.ToList();
        _targets = new DatabaseTargetResolver(options.Value);
    }

    /// <inheritdoc/>
    public Result<CacheRefreshResult> Refresh(string? server)
    {
        string? canonicalServer = null;
        if (server is not null)
        {
            Result<string> resolved = _targets.ResolveServerAlias(server);
            if (resolved.IsFailure)
            {
                return resolved.Error;
            }

            canonicalServer = resolved.Value;
        }

        int cleared = 0;
        foreach (IRefreshableCache cache in _caches)
        {
            cleared += cache.Invalidate(canonicalServer);
        }

        return new CacheRefreshResult(canonicalServer, cleared);
    }
}
