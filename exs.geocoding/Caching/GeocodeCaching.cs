using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace exs.Geocoding;

/// <summary>One kept answer. <see cref="ResultJson"/> is null for "nothing found" (NotFound); otherwise the places as <see cref="GeocodeCacheJson"/> writes them.</summary>
public sealed record GeocodeCacheEntry(string? ResultJson, string Provider, DateTime CreatedUtc, DateTime ExpiresUtc);

/// <summary>
/// The durable cache (spec 6): answers of providers whose terms allow storing them, never autocomplete, never Failed. The library has a memory store; a host brings its own
/// (the API: Postgres). A store may return an expired entry: the geocoder checks <see cref="GeocodeCacheEntry.ExpiresUtc"/> itself. A store that throws costs a cache miss, never an answer.
/// </summary>
public interface IGeocodeCacheStore
{
    Task<GeocodeCacheEntry?> GetReverseAsync(int cellLat, int cellLon, string language, CancellationToken cancellationToken);
    /// <summary>An upsert: two callers writing the same key at once must not fail.</summary>
    Task SetReverseAsync(int cellLat, int cellLon, string language, GeocodeCacheEntry entry, CancellationToken cancellationToken);
    Task<GeocodeCacheEntry?> GetSearchAsync(string queryKey, CancellationToken cancellationToken);
    Task SetSearchAsync(string queryKey, string language, GeocodeCacheEntry entry, CancellationToken cancellationToken);
}

/// <summary>The memory <see cref="IGeocodeCacheStore"/> that AddGeocoding registers until a host replaces it. Lives as long as the process.</summary>
public sealed class MemoryGeocodeCacheStore : IGeocodeCacheStore
{
    private readonly ConcurrentDictionary<string, GeocodeCacheEntry> mEntries = new();

    public int Count => mEntries.Count;

    public Task<GeocodeCacheEntry?> GetReverseAsync(int cellLat, int cellLon, string language, CancellationToken cancellationToken) =>
        Task.FromResult(mEntries.TryGetValue(ReverseKey(cellLat, cellLon, language), out var entry) ? entry : null);

    public Task SetReverseAsync(int cellLat, int cellLon, string language, GeocodeCacheEntry entry, CancellationToken cancellationToken)
    {
        mEntries[ReverseKey(cellLat, cellLon, language)] = entry;
        return Task.CompletedTask;
    }

    public Task<GeocodeCacheEntry?> GetSearchAsync(string queryKey, CancellationToken cancellationToken) =>
        Task.FromResult(mEntries.TryGetValue("s|" + queryKey, out var entry) ? entry : null);

    public Task SetSearchAsync(string queryKey, string language, GeocodeCacheEntry entry, CancellationToken cancellationToken)
    {
        mEntries["s|" + queryKey] = entry;
        return Task.CompletedTask;
    }

    private static string ReverseKey(int cellLat, int cellLon, string language) => $"r|{cellLat}|{cellLon}|{language}";
}

/// <summary>The keys of spec 6 and the shape of a stored result.</summary>
public static class GeocodeCacheKeys
{
    /// <summary>The point rounded to a grid of 10^-decimals degrees, as whole numbers (cell = degrees × 10^decimals): 4 decimals is about 11 m.</summary>
    public static (int CellLat, int CellLon) ReverseCell(double latitude, double longitude, int decimals)
    {
        var scale = Math.Pow(10, decimals);
        return ((int)Math.Round(latitude * scale, MidpointRounding.AwayFromZero), (int)Math.Round(longitude * scale, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// SHA-256 (lower-case hex) of the normalised request: mode, query lower-cased with spaces collapsed, the structured parts, sorted countries, language, limit, Near and Bounds rounded to
    /// 1 decimal. The query text itself is never stored: users search for home addresses (D6).
    /// </summary>
    public static string SearchKey(GeoSearchRequest request, string language, int limit)
    {
        string norm(string? text) => string.IsNullOrWhiteSpace(text) ? "" : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        string round(double value) => Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture);
        var countries = string.Join(',', request.Countries.Select(c => c.Trim().ToUpperInvariant()).Distinct().OrderBy(c => c, StringComparer.Ordinal));
        var near = request.Near is { } n ? $"{round(n.Latitude)},{round(n.Longitude)}" : "";
        var bounds = request.Bounds is { } b ? $"{round(b.West)},{round(b.South)},{round(b.East)},{round(b.North)}" : "";
        var text = string.Join('|', "v1", request.Mode, norm(request.Query), norm(request.Street), norm(request.City), norm(request.State), norm(request.PostalCode), norm(request.Country),
            countries, language, limit.ToString(CultureInfo.InvariantCulture), near, bounds);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

/// <summary>The stored form of an answer: <c>{"v":1,"places":[...],"limited":[...]}</c>. An entry of another version is a miss.</summary>
public static class GeocodeCacheJson
{
    public const int Version = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed class Stored
    {
        [JsonPropertyName("v")] public int V { get; set; }
        public List<GeoPlace> Places { get; set; } = new();
        public List<string>? Limited { get; set; }
        /// <summary>Reverse: the whole chain was asked, nothing finer exists. Absent = false.</summary>
        public bool? Final { get; set; }
    }

    public static string Write(IReadOnlyList<GeoPlace> places, IReadOnlyList<string>? limited, bool final = false) =>
        JsonSerializer.Serialize(new Stored { V = Version, Places = places.ToList(), Limited = limited?.ToList(), Final = final ? true : null }, Options);

    /// <summary>Null when the text is not an entry of the current version (a miss).</summary>
    public static Stored? Read(string json)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(json, Options);
            return stored is { V: Version } && stored.Places.Count > 0 ? stored : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A small cache with a lifetime per entry and a size limit, on <see cref="TimeProvider"/> so that tests do not sleep.</summary>
internal sealed class GeoMemoryCache<T> where T : class
{
    private readonly ConcurrentDictionary<string, Item> mItems = new();
    private readonly TimeProvider mTime;
    private readonly int mCapacity;
    private readonly object mSweepLock = new();
    private long mSequence;

    public GeoMemoryCache(TimeProvider time, int capacity)
    {
        mTime = time;
        mCapacity = capacity;
    }

    public int Count => mItems.Count;

    public bool TryGet(string key, out T? value)
    {
        if (mItems.TryGetValue(key, out var item))
        {
            if (item.Expires > mTime.GetUtcNow()) { value = item.Value; return true; }
            mItems.TryRemove(new KeyValuePair<string, Item>(key, item));
        }
        value = null;
        return false;
    }

    public void Set(string key, T value, TimeSpan lifetime)
    {
        if (mCapacity <= 0 || lifetime <= TimeSpan.Zero) return;
        mItems[key] = new Item(value, mTime.GetUtcNow() + lifetime, Interlocked.Increment(ref mSequence));
        if (mItems.Count > mCapacity) Sweep();
    }

    // over the limit: the expired entries go first, then the oldest tenth
    private void Sweep()
    {
        lock (mSweepLock)
        {
            if (mItems.Count <= mCapacity) return;
            var now = mTime.GetUtcNow();
            foreach (var pair in mItems)
                if (pair.Value.Expires <= now) mItems.TryRemove(pair);
            if (mItems.Count <= mCapacity) return;
            var drop = Math.Max(1, mCapacity / 10);
            foreach (var pair in mItems.OrderBy(p => p.Value.Sequence).Take(drop + (mItems.Count - mCapacity))) mItems.TryRemove(pair);
        }
    }

    private sealed record Item(T Value, DateTimeOffset Expires, long Sequence);
}
