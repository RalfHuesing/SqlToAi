using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;

namespace SqlToAi.Domain;

public sealed record CacheRefreshResult(
    [property: JsonPropertyName("server"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Server,
    [property: JsonPropertyName("cleared_entries")] int ClearedEntries);

public interface ICacheRefreshService
{
    Result<CacheRefreshResult> Refresh(string? server);
}

public sealed class CacheRefreshService : ICacheRefreshService
{
    private readonly IReadOnlyList<IRefreshableCache> _caches;
    private readonly DatabaseTargetResolver _targets;

    public CacheRefreshService(IEnumerable<IRefreshableCache> caches, IOptions<SqlToAiOptions> options)
    {
        ArgumentNullException.ThrowIfNull(caches);
        ArgumentNullException.ThrowIfNull(options);
        _caches = caches.ToList();
        _targets = new DatabaseTargetResolver(options.Value);
    }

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
