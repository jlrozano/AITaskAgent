using Microsoft.Extensions.Caching.Memory;

namespace AITaskAgent.Support.Caching;

/// <summary>
/// In-memory cache service implementation, independent of DI.
/// </summary>
public sealed class MemoryCacheService : ICacheService
{
    private readonly IMemoryCache _cache;

    /// <summary>
    /// Creates a new MemoryCacheService with its own internal MemoryCache instance.
    /// </summary>
    public MemoryCacheService()
    {
        _cache = new MemoryCache(new MemoryCacheOptions());
    }

    /// <summary>Returns the cached value, or the default value when the key is not cached.</summary>
    /// <typeparam name="T">Type of the cached value.</typeparam>
    /// <param name="key">Cache key. Must not be blank.</param>
    /// <returns>The cached value, or the default value.</returns>
    public T? Get<T>(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _cache.TryGetValue(key, out T? value) ? value : default;
    }

    /// <summary>Stores the value under the key, replacing any previous entry.</summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="key">Cache key. Must not be blank.</param>
    /// <param name="value">Value to store.</param>
    /// <param name="expiration">Time from now after which the entry expires, or null for no expiration.</param>
    public void Set<T>(string key, T value, TimeSpan? expiration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        MemoryCacheEntryOptions options = new();
        if (expiration.HasValue)
        {
            options.AbsoluteExpirationRelativeToNow = expiration.Value;
        }

        _cache.Set(key, value, options);
    }

    /// <summary>Removes the entry for the key, if there is one.</summary>
    /// <param name="key">Cache key. Must not be blank.</param>
    public void Remove(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _cache.Remove(key);
    }

    /// <summary>Removes all entries.</summary>
    public void Clear()
    {
        if (_cache is MemoryCache mc)
        {
            mc.Compact(1.0); // Remove all entries
        }
    }

    /// <summary>
    /// Returns the cached value, or runs the factory, caches its result and returns it. Not atomic: concurrent callers
    /// that miss the same key each run the factory, and the last result stored wins.
    /// </summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="key">Cache key. Must not be blank.</param>
    /// <param name="factory">Creates the value when it is not cached.</param>
    /// <param name="expiration">Time from now after which the new entry expires, or null for no expiration.</param>
    /// <returns>The cached or newly created value.</returns>
    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<Task<T>> factory,
        TimeSpan? expiration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (_cache.TryGetValue(key, out T? cached))
        {
            return cached!;
        }

        T? value = await factory();
        Set(key, value, expiration);
        return value;
    }
}

