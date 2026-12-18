using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace exs.Geocoding.Tests;

/// <summary>A provider whose answers a test decides; it counts its calls and keeps the requests it got.</summary>
internal sealed class FakeProvider : IGeocodingProvider
{
    public Func<GeoReverseRequest, CancellationToken, Task<GeoProviderAnswer>> OnReverse { get; set; }
    public Func<GeoSearchRequest, CancellationToken, Task<GeoProviderAnswer>> OnSearch { get; set; }
    public List<GeoReverseRequest> ReverseCalls { get; } = new();
    public List<GeoSearchRequest> SearchCalls { get; } = new();

    public FakeProvider(string name, GeoProviderInfo info)
    {
        Name = name;
        Info = info;
        OnReverse = (_, _) => Task.FromResult(GeoProviderAnswer.NotFound());
        OnSearch = (_, _) => Task.FromResult(GeoProviderAnswer.NotFound());
    }

    public string Name { get; }
    public GeoProviderInfo Info { get; }
    public int Calls => ReverseCalls.Count + SearchCalls.Count;

    public Task<GeoProviderAnswer> ReverseAsync(GeoReverseRequest request, CancellationToken cancellationToken)
    {
        ReverseCalls.Add(request);
        return OnReverse(request, cancellationToken);
    }

    public Task<GeoProviderAnswer> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken)
    {
        SearchCalls.Add(request);
        return OnSearch(request, cancellationToken);
    }

    public FakeProvider Returns(params GeoPlace[] places)
    {
        var answer = GeoProviderAnswer.Found(places);
        OnReverse = (_, _) => Task.FromResult(answer);
        OnSearch = (_, _) => Task.FromResult(answer);
        return this;
    }

    public FakeProvider Fails(GeoFailure failure = GeoFailure.HttpError)
    {
        var answer = GeoProviderAnswer.Fail(failure);
        OnReverse = (_, _) => Task.FromResult(answer);
        OnSearch = (_, _) => Task.FromResult(answer);
        return this;
    }

    public FakeProvider Hangs()
    {
        OnReverse = async (_, token) => { await Task.Delay(Timeout.Infinite, token); return GeoProviderAnswer.NotFound(); };
        OnSearch = async (_, token) => { await Task.Delay(Timeout.Infinite, token); return GeoProviderAnswer.NotFound(); };
        return this;
    }
}

internal sealed class FakeLocator : ICoverageLocator
{
    public CoverageResult Result { get; set; } = CoverageResult.Outside;
    public CoverageResult Locate(double latitude, double longitude) => Result;
}

/// <summary>Remembers what the geocoder asks of the durable cache.</summary>
internal sealed class SpyStore : IGeocodeCacheStore
{
    public Dictionary<string, GeocodeCacheEntry> Entries { get; } = new();
    public List<string> Reads { get; } = new();
    public List<string> Writes { get; } = new();
    public bool Throws { get; set; }

    public Task<GeocodeCacheEntry?> GetReverseAsync(int cellLat, int cellLon, string language, CancellationToken cancellationToken) => Get($"r|{cellLat}|{cellLon}|{language}");
    public Task SetReverseAsync(int cellLat, int cellLon, string language, GeocodeCacheEntry entry, CancellationToken cancellationToken) => Set($"r|{cellLat}|{cellLon}|{language}", entry);
    public Task<GeocodeCacheEntry?> GetSearchAsync(string queryKey, CancellationToken cancellationToken) => Get("s|" + queryKey);
    public Task SetSearchAsync(string queryKey, string language, GeocodeCacheEntry entry, CancellationToken cancellationToken) => Set("s|" + queryKey, entry);

    private Task<GeocodeCacheEntry?> Get(string key)
    {
        Reads.Add(key);
        if (Throws) throw new InvalidOperationException("store down");
        return Task.FromResult(Entries.GetValueOrDefault(key));
    }

    private Task Set(string key, GeocodeCacheEntry entry)
    {
        Writes.Add(key);
        if (Throws) throw new InvalidOperationException("store down");
        Entries[key] = entry;
        return Task.CompletedTask;
    }
}

internal sealed class GeocoderRig
{
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    public GeocodingOptions Options { get; } = new();
    public FakeLocator Locator { get; } = new();
    public SpyStore Store { get; } = new();
    public ListLoggerFactory Logs { get; } = new();
    public Dictionary<string, FakeProvider> Providers { get; } = new();
    public ICoverageLocator? RealLocator { get; set; }

    public FakeProvider MapTiler(Action<FakeProvider>? setup = null) => Add("maptiler", new GeoProviderInfo { Type = "MapTiler", Reverse = true, Search = true, Autocomplete = true, AllowsBulk = true, Attribution = "© MapTiler" }, setup);
    public FakeProvider Nominatim(Action<FakeProvider>? setup = null, bool mayStore = true) => Add("nominatim-us", new GeoProviderInfo { Type = "Nominatim", Reverse = true, Search = true, Structured = true, Countries = new[] { "US" }, MayStore = mayStore, AllowsBulk = true, Attribution = "© OSM" }, setup);
    public FakeProvider OpenWeather(Action<FakeProvider>? setup = null) => Add("openweather", new GeoProviderInfo { Type = "OpenWeather", Reverse = true, MaxPrecision = GeoPrecision.Locality, Attribution = "OpenWeather" }, setup);

    public FakeProvider Add(string name, GeoProviderInfo info, Action<FakeProvider>? setup = null)
    {
        var provider = new FakeProvider(name, info);
        setup?.Invoke(provider);
        Providers[name] = provider;
        return provider;
    }

    public GeoProviderInfo Info(string name) => Providers[name].Info;

    /// <summary>The chains of the spec's example configuration.</summary>
    public GeocoderRig SpecChains()
    {
        Options.Chains.Reverse = new() { "maptiler", "nominatim-us", "openweather" };
        Options.Chains.Search = new() { "maptiler", "nominatim-us" };
        Options.Chains.Autocomplete = new() { "maptiler" };
        Options.Chains.Bulk = new() { "maptiler", "nominatim-us" };
        return this;
    }

    public Geocoder Build()
    {
        foreach (var (name, provider) in Providers)
            if (!Options.Providers.ContainsKey(name)) Options.Providers[name] = new GeocodingProviderOptions { Type = provider.Info.Type, TimeoutSeconds = 4 };
        return new Geocoder(Providers.Values, Options, RealLocator ?? Locator, Store, Time, new NullLoggerFactory().CreateLogger<Geocoder>());
    }

    public Geocoder BuildLogging() =>
        new(Providers.Values, Options, RealLocator ?? Locator, Store, Time, Logs.CreateLogger<Geocoder>());

    /// <summary>Lets a call that waits on the fake clock finish: the clock goes forward in steps while the call runs.</summary>
    public async Task<T> WithTime<T>(Task<T> task, TimeSpan step, int maxSteps = 400)
    {
        for (var i = 0; i < maxSteps && !task.IsCompleted; i++)
        {
            await Task.Delay(2);
            Time.Advance(step);
        }
        return await task;
    }
}

internal static class Places
{
    public static GeoPlace Place(string provider, GeoPrecision precision = GeoPrecision.House, string country = "US", double lat = 32.7762, double lon = -96.7968, string label = "1500 Marilla Street, Dallas, TX 75201") => new()
    {
        Latitude = lat, Longitude = lon, Precision = precision, Provider = provider, Attribution = "© " + provider,
        Address = new GeoAddress { Label = label, Street = "Marilla Street", HouseNumber = precision == GeoPrecision.House ? "1500" : null, Locality = "Dallas", State = "Texas", StateCode = country == "US" ? "US-TX" : null, CountryCode = country, Country = country },
    };

    public static GeoReverseRequest Reverse(double lat, double lon, string language = "en", GeoPrecision min = GeoPrecision.Street, GeoUsage usage = GeoUsage.Interactive) =>
        new() { Latitude = lat, Longitude = lon, Language = language, MinPrecision = min, Usage = usage };

    public static readonly (double Lat, double Lon) Dallas = (32.7767, -96.7970);
    public static readonly (double Lat, double Lon) Toronto = (43.6532, -79.3832);
    public static readonly (double Lat, double Lon) DetroitRiverside = (42.3085, -83.0800);
    public static readonly (double Lat, double Lon) MiamiBeach = (25.7907, -80.1300);
    public static readonly (double Lat, double Lon) GulfOfMexico = (25.0, -90.0);
}
