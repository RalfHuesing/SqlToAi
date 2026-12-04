using SqlToAi.Domain;

namespace SqlToAi.Tests.Domain;

public sealed class TtlCacheTests
{
    private static readonly string[] ExpectedKeysAThenB = ["A", "B"];

    [Fact]
    public async Task GetOrLoadAsync_ShouldReturnCachedValue_WhenNotExpired()
    {
        // Arrange
        var cache = new TtlCache<string, int>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<int>> loader = _ =>
        {
            loaderCalls++;
            return Task.FromResult(42);
        };

        // Act
        int first = await cache.GetOrLoadAsync("key", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        int second = await cache.GetOrLoadAsync("key", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(42, first);
        Assert.Equal(42, second);
        Assert.Equal(1, loaderCalls);
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldReloadValue_WhenExpired()
    {
        // Arrange — short TTL plus a wait long enough for it to elapse triggers a reload.
        var cache = new TtlCache<string, int>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<int>> loader = _ =>
        {
            loaderCalls++;
            return Task.FromResult(loaderCalls);
        };

        // Act
        int first = await cache.GetOrLoadAsync("key", loader, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        int second = await cache.GetOrLoadAsync("key", loader, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, first);
        Assert.Equal(2, second);
        Assert.Equal(2, loaderCalls);
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldDeriveTheTtlFromTheLoadedValue()
    {
        var cache = new TtlCache<string, int>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<int>> loader = _ => Task.FromResult(++loaderCalls);
        // Odd values are provisional and expire immediately; even values live for a minute.
        Func<int, TimeSpan> ttl = value => value % 2 == 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(1);

        int first = await cache.GetOrLoadAsync("key", loader, ttl, TestContext.Current.CancellationToken);
        int second = await cache.GetOrLoadAsync("key", loader, ttl, TestContext.Current.CancellationToken);
        int third = await cache.GetOrLoadAsync("key", loader, ttl, TestContext.Current.CancellationToken);

        Assert.Equal(1, first);
        Assert.Equal(2, second);
        Assert.Equal(2, third);
        Assert.Equal(2, loaderCalls);
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldNotCacheAnything_WhenTheLoaderThrows()
    {
        var cache = new TtlCache<string, int>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetOrLoadAsync(
            "key", _ => throw new InvalidOperationException("load failed"), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken));

        Assert.False(cache.TryGetValue("key", out _));
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldInvokeLoaderExactlyOnce_ForUnchangedTtl()
    {
        // Arrange — three consecutive lookups for the same key within a long TTL.
        var cache = new TtlCache<string, string>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<string>> loader = _ =>
        {
            loaderCalls++;
            return Task.FromResult($"v{loaderCalls}");
        };

        // Act
        string a = await cache.GetOrLoadAsync("k", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        string b = await cache.GetOrLoadAsync("k", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        string c = await cache.GetOrLoadAsync("k", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert — the loader runs exactly once; all three reads return the same cached value.
        Assert.Equal(1, loaderCalls);
        Assert.Equal("v1", a);
        Assert.Equal("v1", b);
        Assert.Equal("v1", c);
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldInvokeLoaderPerKey_ForDistinctKeys()
    {
        // Arrange — two distinct keys must each trigger their own loader invocation; the
        // cache does not coalesce them under a shared entry.
        var cache = new TtlCache<string, int>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<int>> loader = _ =>
        {
            loaderCalls++;
            return Task.FromResult(loaderCalls);
        };

        // Act
        int first = await cache.GetOrLoadAsync("a", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        int second = await cache.GetOrLoadAsync("b", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, loaderCalls);
        Assert.Equal(1, first);
        Assert.Equal(2, second);
    }

    [Fact]
    public async Task Clear_ShouldRemoveAllEntriesAndReturnCount_SoNextAccessReloads()
    {
        var cache = new TtlCache<string, int>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<int>> loader = _ => Task.FromResult(++loaderCalls);
        await cache.GetOrLoadAsync("a", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cache.GetOrLoadAsync("b", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        int removed = cache.Clear();
        int reloaded = await cache.GetOrLoadAsync("a", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, removed);
        Assert.Equal(3, reloaded);
        Assert.Equal(0, new TtlCache<string, int>().Clear());
    }

    [Fact]
    public async Task RemoveWhere_ShouldRemoveOnlyMatchingKeys()
    {
        var cache = new TtlCache<string, int>();
        int loaderCalls = 0;
        Func<CancellationToken, Task<int>> loader = _ => Task.FromResult(++loaderCalls);
        await cache.GetOrLoadAsync("x:1", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cache.GetOrLoadAsync("x:2", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cache.GetOrLoadAsync("y:1", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        int removed = cache.RemoveWhere(key => key.StartsWith("x:", StringComparison.Ordinal));
        int kept = await cache.GetOrLoadAsync("y:1", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        int reloaded = await cache.GetOrLoadAsync("x:1", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, removed);
        Assert.Equal(3, kept); // y:1 keeps its original value
        Assert.Equal(4, reloaded);
        Assert.Equal(0, cache.RemoveWhere(static _ => false));
    }

    [Fact]
    public void RemoveWhere_ShouldRejectNullPredicate()
    {
        var cache = new TtlCache<string, int>();

        Assert.Throws<ArgumentNullException>(() => cache.RemoveWhere(null!));
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldNotShareEntriesAcrossKeys()
    {
        // Arrange — a stateful loader that records the keys it was invoked for and hands
        // out a distinct value per key. Cross-talk would surface as the wrong value for
        // one of the reads.
        var cache = new TtlCache<string, string>();
        var valuesByKey = new Dictionary<string, string>
        {
            ["A"] = "alpha",
            ["B"] = "bravo",
        };
        var requestedKeys = new List<string>();
        string currentKey = string.Empty;
        Func<CancellationToken, Task<string>> loader = _ =>
        {
            requestedKeys.Add(currentKey);
            return Task.FromResult(valuesByKey[currentKey]);
        };

        // Act — set the per-call key, then load A, then B, then A again. A's value must
        // be stable and must not be polluted by the intervening B read.
        currentKey = "A";
        string a = await cache.GetOrLoadAsync("A", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        currentKey = "B";
        string b = await cache.GetOrLoadAsync("B", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        currentKey = "A";
        string aAgain = await cache.GetOrLoadAsync("A", loader, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert — each key reads back exactly its own loader result, and the second read
        // of A does not invoke the loader again.
        Assert.Equal("alpha", a);
        Assert.Equal("bravo", b);
        Assert.Equal("alpha", aAgain);
        Assert.Equal(ExpectedKeysAThenB, requestedKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetOrLoadAsync_ShouldNotStoreTheResult_WhenTheCacheWasInvalidatedDuringTheLoad(bool clearAll)
    {
        var cache = new TtlCache<string, int>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loaderCalls = 0;

        async Task<int> Loader(CancellationToken token)
        {
            int call = Interlocked.Increment(ref loaderCalls);
            started.TrySetResult();
            if (call == 1)
            {
                await release.Task.WaitAsync(token);
            }

            return call;
        }

        var inFlight = cache.GetOrLoadAsync("key", Loader, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
        await started.Task;
        if (clearAll)
        {
            cache.Clear();
        }
        else
        {
            cache.RemoveWhere(key => key == "unrelated");
        }

        release.SetResult();

        Assert.Equal(1, await inFlight);
        Assert.False(cache.TryGetValue("key", out _));
        Assert.Equal(2, await cache.GetOrLoadAsync("key", Loader, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken));
        Assert.Equal(2, loaderCalls);
    }

    [Fact]
    public async Task GetOrLoadAsync_ShouldStoreTheResult_WhenNothingWasInvalidatedDuringTheLoad()
    {
        var cache = new TtlCache<string, int>();

        int value = await cache.GetOrLoadAsync("key", _ => Task.FromResult(7), TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        Assert.Equal(7, value);
        Assert.True(cache.TryGetValue("key", out int cached));
        Assert.Equal(7, cached);
    }
}
