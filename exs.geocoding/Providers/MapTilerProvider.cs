using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

/// <summary>
/// MapTiler Geocoding. Forward <c>/geocoding/{query}.json</c>, reverse <c>/geocoding/{lng},{lat}.json</c>, with key, language, proximity (lon,lat), bbox, country, limit, autocomplete
/// (the API default is true, so a full search sends false). The address parts are read the way MF5's <c>MapTilerGeocodeProcessor.ParseReverse</c> reads them (all features of
/// an answer together, most specific first, each with its parents in "context"; ids like "municipality.46425"), without its defects: nothing found is NotFound and never an
/// empty object (M5), the postcode of a structured search is kept (M6), coordinates are doubles (M6), the key is never in a log (M6).
/// </summary>
public sealed class MapTilerProvider : IGeocodingProvider
{
    private static readonly Regex SubdivisionCode = new("^[A-Za-z]{2}-[A-Za-z0-9]{1,3}$", RegexOptions.Compiled);

    private readonly HttpClient mClient;
    private readonly string mBaseUrl;
    private readonly string mKey;
    private readonly ILogger mLogger;

    public MapTilerProvider(string name, GeoProviderInfo info, string baseUrl, string apiKey, HttpClient client, ILogger<MapTilerProvider> logger)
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
        var position = $"{ProviderSupport.Coordinate(request.Longitude)},{ProviderSupport.Coordinate(request.Latitude)}";
        var query = new ProviderSupport.Query().Add("key", mKey).Add("language", request.Language).Add("limit", 1);
        var (failure, json) = await ProviderSupport.GetJsonAsync(mClient, $"{mBaseUrl}/geocoding/{position}.json?{query}", mLogger, Name, cancellationToken).ConfigureAwait(false);
        if (json == null) return GeoProviderAnswer.Fail(failure);
        using (json) return ParseReverse(json.RootElement);
    }

    public async Task<GeoProviderAnswer> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken)
    {
        var text = request.IsStructured
            // MapTiler has no structured search: the parts become one text, the postcode included
            ? ProviderSupport.Join(", ", request.Street, request.City, ProviderSupport.Join(' ', request.State, request.PostalCode), request.Country)
            : request.Query?.Trim();
        if (string.IsNullOrEmpty(text)) return GeoProviderAnswer.NotFound();

        var query = new ProviderSupport.Query().Add("key", mKey).Add("language", request.Language).Add("limit", Math.Clamp(request.Limit, 1, 10))
            .Add("autocomplete", request.Mode == GeoSearchMode.Autocomplete ? "true" : "false");
        if (request.Near is { } near) query.Add("proximity", $"{ProviderSupport.Coordinate(near.Longitude)},{ProviderSupport.Coordinate(near.Latitude)}");
        if (request.Bounds is { } b) query.Add("bbox", $"{ProviderSupport.Coordinate(b.West)},{ProviderSupport.Coordinate(b.South)},{ProviderSupport.Coordinate(b.East)},{ProviderSupport.Coordinate(b.North)}");
        if (request.Countries.Count > 0) query.Add("country", string.Join(',', request.Countries.Select(c => c.ToLowerInvariant())));
        var url = $"{mBaseUrl}/geocoding/{Uri.EscapeDataString(text)}.json?{query}";
        var (failure, json) = await ProviderSupport.GetJsonAsync(mClient, url, mLogger, Name, cancellationToken).ConfigureAwait(false);
        if (json == null) return GeoProviderAnswer.Fail(failure);
        using (json) return ParseSearch(json.RootElement);
    }

    internal GeoProviderAnswer ParseReverse(JsonElement root)
    {
        var features = FeaturesOf(root);
        if (features == null) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
        // only features of address-like types make a reverse answer: the sea answers with marine areas, which are not an address
        var known = features.Where(f => Specificity(TypeOf(f)) < 8).ToList();
        if (known.Count == 0) return GeoProviderAnswer.NotFound();
        var place = ParseFeatures(known);
        return place == null ? GeoProviderAnswer.Fail(GeoFailure.BadAnswer) : GeoProviderAnswer.Found(new[] { place });
    }

    internal GeoProviderAnswer ParseSearch(JsonElement root)
    {
        var features = FeaturesOf(root);
        if (features == null) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
        var places = new List<GeoPlace>();
        foreach (var feature in features.OrderByDescending(f => ProviderSupport.Number(f, "relevance") ?? 0))
        {
            var place = ParseFeatures(new[] { feature });
            if (place == null) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
            places.Add(place);
        }
        return GeoProviderAnswer.Found(places);
    }

    // "features" is an array in every answer, empty when nothing was found; anything else is not an answer of this API
    private static List<JsonElement>? FeaturesOf(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array) return null;
        return features.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).ToList();
    }

    /// <summary>One place from the features of one answer, read together, the most specific first (the features of a reverse answer, or one feature of a search).</summary>
    private GeoPlace? ParseFeatures(IReadOnlyList<JsonElement> features)
    {
        var ordered = features.OrderBy(f => Specificity(TypeOf(f))).ToList();
        var first = ordered[0];
        var center = CenterOf(first);
        if (center is not { } point || !ProviderSupport.ValidPoint(point.Latitude, point.Longitude)) return null;

        var parts = new Parts();
        foreach (var feature in ordered)
        {
            parts.Add(feature);
            foreach (var item in ContextOf(feature)) parts.Add(item);
        }
        if (parts.CountryCode == null && first.TryGetProperty("properties", out var properties)) parts.CountryCode = ProviderSupport.Country(ProviderSupport.Text(properties, "country_code"));

        var address = new GeoAddress
        {
            HouseNumber = parts.HouseNumber, Street = parts.Street, District = parts.District, Locality = parts.City, County = parts.County,
            State = parts.State, StateCode = parts.StateCode, PostalCode = parts.PostalCode, Country = parts.Country, CountryCode = parts.CountryCode,
        };
        var placeName = ordered.Select(f => ProviderSupport.Text(f, "place_name")).FirstOrDefault(t => t != null);
        address = address with { Label = ProviderSupport.Label(address, placeName) };

        var type = TypeOf(first);
        return new GeoPlace
        {
            Latitude = point.Latitude,
            Longitude = point.Longitude,
            Precision = PrecisionOf(type, parts.HouseNumber),
            Name = type == "poi" ? ProviderSupport.Text(first, "text") : null,
            Address = address,
            Bounds = BoundsOf(first),
            Provider = Name,
            Attribution = Info.Attribution,
        };
    }

    /// <summary>The table of this adapter: MapTiler's place type (the id before the dot, else place_type) to a precision.</summary>
    internal static GeoPrecision PrecisionOf(string type, string? houseNumber) => type switch
    {
        "address" => string.IsNullOrEmpty(houseNumber) ? GeoPrecision.Street : GeoPrecision.House,
        "street" => GeoPrecision.Street,
        "poi" => GeoPrecision.House,
        "neighbourhood" or "locality" or "place" or "city" or "municipality" or "municipal_district" or "joint_municipality" or "joint_submunicipality" => GeoPrecision.Locality,
        "postal_code" => GeoPrecision.PostalCode,
        "county" or "subregion" or "region" or "state" => GeoPrecision.Region,
        "country" => GeoPrecision.Country,
        _ => GeoPrecision.Other,
    };

    private static (double Latitude, double Longitude)? CenterOf(JsonElement feature)
    {
        if (feature.TryGetProperty("center", out var center) && center.ValueKind == JsonValueKind.Array && center.GetArrayLength() >= 2)
        {
            var lon = ProviderSupport.Number(center[0]);
            var lat = ProviderSupport.Number(center[1]);
            if (lon != null && lat != null) return (lat.Value, lon.Value);
        }
        if (feature.TryGetProperty("geometry", out var geometry) && geometry.ValueKind == JsonValueKind.Object
            && geometry.TryGetProperty("coordinates", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 2)
        {
            var lon = ProviderSupport.Number(c[0]);
            var lat = ProviderSupport.Number(c[1]);
            if (lon != null && lat != null) return (lat.Value, lon.Value);
        }
        return null;
    }

    private static GeoBounds? BoundsOf(JsonElement feature)
    {
        if (!feature.TryGetProperty("bbox", out var bbox) || bbox.ValueKind != JsonValueKind.Array || bbox.GetArrayLength() != 4) return null;
        var v = bbox.EnumerateArray().Select(ProviderSupport.Number).ToArray();
        return v.Any(x => x == null) ? null : new GeoBounds(v[0]!.Value, v[1]!.Value, v[2]!.Value, v[3]!.Value);
    }

    private static IEnumerable<JsonElement> ContextOf(JsonElement feature) =>
        feature.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.Array
            ? context.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : Enumerable.Empty<JsonElement>();

    // "municipality.46425" is a municipality; an answer without ids names its type in place_type
    internal static string TypeOf(JsonElement item)
    {
        var id = ProviderSupport.Text(item, "id");
        var dot = id?.IndexOf('.') ?? -1;
        if (id != null && dot > 0) return id[..dot];
        if (item.TryGetProperty("place_type", out var placeType) && placeType.ValueKind == JsonValueKind.Array && placeType.GetArrayLength() > 0)
            return placeType[0].GetString() ?? "";
        return "";
    }

    // the order the features of one answer are read in: the most specific place first (8 = not an address-like type)
    private static int Specificity(string type) => type switch
    {
        "address" or "street" => 0,
        "poi" => 1,
        "neighbourhood" or "locality" => 2,
        "place" or "city" or "municipality" or "municipal_district" or "joint_municipality" or "joint_submunicipality" => 3,
        "postal_code" => 4,
        "county" or "subregion" => 5,
        "region" or "state" => 6,
        "country" => 7,
        _ => 8,
    };

    // The parts of an address, each taken from the most specific place that has it. The city is the best of what is there: a place (a city, town or village) before a municipality.
    private sealed class Parts
    {
        public string? HouseNumber, Street, District, City, County, State, StateCode, PostalCode, Country, CountryCode;
        private int mCityRank = int.MaxValue;

        public void Add(JsonElement item)
        {
            var name = ProviderSupport.Text(item, "text");
            if (name == null) return;
            switch (TypeOf(item))
            {
                case "address":
                    // the feature of an address carries the house number in "address"; a parent in a context never does
                    if (Street == null)
                    {
                        Street = name;
                        HouseNumber ??= ProviderSupport.Text(item, "address");
                    }
                    break;
                case "street": Street ??= name; break;
                case "neighbourhood" or "locality": District ??= name; break;
                case "place" or "city": city(0, name); break;
                case "municipality": city(1, name); break;
                case "municipal_district": city(2, name); break;
                case "joint_municipality": city(3, name); break;
                case "joint_submunicipality": city(4, name); break;
                case "county" or "subregion": County ??= name; break;
                case "region" or "state":
                    if (State == null)
                    {
                        State = name;
                        StateCode = SubdivisionOf(item);
                    }
                    break;
                case "postal_code": PostalCode ??= name; break;
                case "country":
                    if (Country == null)
                    {
                        Country = name;
                        CountryCode ??= ProviderSupport.Country(ProviderSupport.Text(item, "country_code") ?? ProviderSupport.Text(item, "short_code"));
                    }
                    break;
            }
            // any item of the context may name the country in the answer's own way
            CountryCode ??= ProviderSupport.Country(ProviderSupport.Text(item, "country_code"));
        }

        private void city(int rank, string name)
        {
            if (rank >= mCityRank) return;
            mCityRank = rank;
            City = name;
        }

        // "short_code": "US-TX" of a region
        private static string? SubdivisionOf(JsonElement item)
        {
            var code = ProviderSupport.Text(item, "short_code");
            return code != null && SubdivisionCode.IsMatch(code) ? code.ToUpperInvariant() : null;
        }
    }
}
