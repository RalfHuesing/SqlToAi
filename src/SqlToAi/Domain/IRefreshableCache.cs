namespace SqlToAi.Domain;

/// <summary>
/// An in-memory cache whose entries can be dropped on demand by <c>sql_refresh</c>. Implementations
/// are registered as <see cref="IRefreshableCache"/> in dependency injection and are discovered
/// by <see cref="CacheRefreshService"/>.
/// </summary>
public interface IRefreshableCache
{
    /// <summary>
    /// Drops cached entries and returns the number of dropped entries.
    /// </summary>
    /// <param name="serverAlias">Canonical server alias that scopes the invalidation, or
    /// <see langword="null"/> to drop the entries of all servers.</param>
    int Invalidate(string? serverAlias);
}
