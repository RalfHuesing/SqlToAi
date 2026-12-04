namespace SqlToAi.Domain;

// Implementations are registered as IRefreshableCache in dependency injection; CacheRefreshService discovers them there.
public interface IRefreshableCache
{
    int Invalidate(string? serverAlias);
}
