using System.Collections.Concurrent;

namespace SqlToAi.Domain;

internal sealed class TtlCache<TKey, TValue> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    private long _generation;

    public Task<TValue> GetOrLoadAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> loader,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
        => GetOrLoadAsync(key, loader, _ => ttl, cancellationToken);

    // Concurrent loads of the same expired key may both invoke the loader; the last result wins.
    public async Task<TValue> GetOrLoadAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> loader,
        Func<TValue, TimeSpan> ttlSelector,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        if (_entries.TryGetValue(key, out var cached) && !cached.IsExpired(now))
        {
            return cached.Value;
        }

        long generation = Volatile.Read(ref _generation);
        var value = await loader(cancellationToken);

        // An invalidation while the load was in flight means the value may predate it: return it, but do not keep it.
        if (generation == Volatile.Read(ref _generation))
        {
            _entries[key] = new Entry(value, DateTime.UtcNow.Add(ttlSelector(value)));
        }

        return value;
    }

    public bool TryGetValue(TKey key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TValue value)
    {
        if (_entries.TryGetValue(key, out var cached) && !cached.IsExpired(DateTime.UtcNow))
        {
            value = cached.Value;
            return true;
        }

        value = default;
        return false;
    }

    public int Clear() => RemoveWhere(static _ => true);

    // Loads in flight cannot be matched to a key, so any removal discards the results of all of them.
    public int RemoveWhere(Func<TKey, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        Interlocked.Increment(ref _generation);
        int removed = 0;
        foreach (TKey key in _entries.Keys)
        {
            if (predicate(key) && _entries.TryRemove(key, out _))
            {
                removed++;
            }
        }

        return removed;
    }

    private sealed record Entry(TValue Value, DateTime ExpireTime)
    {
        public bool IsExpired(DateTime now) => now >= ExpireTime;
    }
}
