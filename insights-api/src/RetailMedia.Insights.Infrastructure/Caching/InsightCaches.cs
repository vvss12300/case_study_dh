using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using RetailMedia.Insights.Application.Abstractions;
using StackExchange.Redis;

namespace RetailMedia.Insights.Infrastructure.Caching;

/// <summary>Which cache adapter to use.</summary>
public enum CacheProvider
{
    /// <summary>In-process memory (local development, single pod).</summary>
    Memory,

    /// <summary>ElastiCache Redis, shared by all API pods (production).</summary>
    Redis,
}

/// <summary>Bound from the <c>Cache</c> configuration section.</summary>
public sealed class CacheOptions
{
    public const string SectionName = "Cache";
    public CacheProvider Provider { get; set; } = CacheProvider.Memory;

    /// <summary>ElastiCache primary endpoint, e.g. <c>master.insights.xxxx.cache.amazonaws.com:6379,ssl=true</c>.</summary>
    public string RedisConnectionString { get; set; } = "localhost:6379";
}

/// <summary>In-process cache adapter. Good enough locally; in production every pod would miss separately.</summary>
public sealed class MemoryInsightCache(IMemoryCache cache) : IInsightCache
{
    public Task<CacheEntry?> GetAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(cache.TryGetValue(key, out CacheEntry? entry) ? entry : null);

    public Task SetAsync(string key, CacheEntry entry, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        cache.Set(key, entry, timeToLive);
        return Task.CompletedTask;
    }
}

/// <summary>
/// ElastiCache (Redis) adapter, shared by all API pods so a dashboard refresh on any pod is a cache hit.
/// </summary>
/// <remarks>Entries are JSON; the Redis TTL is the fresh TTL plus the stale window.</remarks>
public sealed class RedisInsightCache(IConnectionMultiplexer redis) : IInsightCache
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public async Task<CacheEntry?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var value = await redis.GetDatabase().StringGetAsync(key);
        return value.HasValue ? JsonSerializer.Deserialize<CacheEntry>(value.ToString(), Json) : null;
    }

    public Task SetAsync(string key, CacheEntry entry, TimeSpan timeToLive, CancellationToken cancellationToken) =>
        redis.GetDatabase().StringSetAsync(key, JsonSerializer.Serialize(entry, Json), timeToLive);
}
