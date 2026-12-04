using System.Collections.Concurrent;

namespace SqlToAi.Domain;

internal sealed class TtlCache<TKey, TValue> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();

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

        var value = await loader(cancellationToken);
        _entries[key] = new Entry(value, DateTime.UtcNow.Add(ttlSelector(value)));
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

    // A load that is in flight while this runs can still store its result afterwards.
    public int RemoveWhere(Func<TKey, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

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
