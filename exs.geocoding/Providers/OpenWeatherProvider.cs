using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

/// <summary>
/// OpenWeather Geocoding, reverse only: <c>/geo/1.0/reverse?lat&amp;lon&amp;limit=1&amp;appid</c> answers the nearest city (name, local_names per language, lat, lon, country, state), never
/// a street. Its precision is always Locality, so it is the last fallback of a chain. It does not search addresses: Search answers Failed (NotConfigured, "not supported") and the
/// options refuse it in a search chain.
/// </summary>
public sealed class OpenWeatherProvider : IGeocodingProvider
{
    private readonly HttpClient mClient;
    private readonly string mBaseUrl;
    private readonly string mKey;
    private readonly ILogger mLogger;

    public OpenWeatherProvider(string name, GeoProviderInfo info, string baseUrl, string apiKey, HttpClient client, ILogger<OpenWeatherProvider> logger)
    {
        Name = name;
        Info = info;
        mBaseUrl = baseUrl.TrimEnd('/');
        mKey = apiKey;
        mClient = client;
        mLogger = logger;
    }

    public string Name { get; }
    public GeoProviderInfo Info { get; }

    public async Task<GeoProviderAnswer> ReverseAsync(GeoReverseRequest request, CancellationToken cancellationToken)
    {
        var query = new ProviderSupport.Query().Add("lat", request.Latitude).Add("lon", request.Longitude).Add("limit", 1).Add("appid", mKey);
        var (failure, json) = await ProviderSupport.GetJsonAsync(mClient, $"{mBaseUrl}/geo/1.0/reverse?{query}", mLogger, Name, cancellationToken).ConfigureAwait(false);
        if (json == null) return GeoProviderAnswer.Fail(failure);
        using (json) return Parse(json.RootElement, request.Language);
    }

    public Task<GeoProviderAnswer> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(GeoProviderAnswer.Fail(GeoFailure.NotConfigured));

    internal GeoProviderAnswer Parse(JsonElement root, string language)
    {
        if (root.ValueKind != JsonValueKind.Array) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);   // an error is an object {"cod":401,"message":...}
        var places = new List<GeoPlace>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
            var latitude = ProviderSupport.Number(item, "lat");
            var longitude = ProviderSupport.Number(item, "lon");
            if (latitude is not { } lat || longitude is not { } lon || !ProviderSupport.ValidPoint(lat, lon)) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);

            // the name in the asked language when there is one, else the plain name (the rule of spec 4.3)
            string? name = null;
            if (item.TryGetProperty("local_names", out var local) && local.ValueKind == JsonValueKind.Object) name = ProviderSupport.Text(local, language);
            name ??= ProviderSupport.Text(item, "name");
            if (name == null) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);

            var state = ProviderSupport.Text(item, "state");
            var countryCode = ProviderSupport.Country(ProviderSupport.Text(item, "country"));
            var address = new GeoAddress { Locality = name, State = state, CountryCode = countryCode };
            address = address with { Label = ProviderSupport.Label(address, ProviderSupport.Join(", ", name, state, countryCode)) };
            places.Add(new GeoPlace { Latitude = lat, Longitude = lon, Precision = GeoPrecision.Locality, Address = address, Provider = Name, Attribution = Info.Attribution });
        }
        return GeoProviderAnswer.Found(places);
    }
}
