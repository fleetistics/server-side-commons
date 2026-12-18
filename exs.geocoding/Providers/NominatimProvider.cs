using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

/// <summary>
/// A Nominatim server (ours, self-hosted). Details from the Nominatim 5.3 documentation: format=jsonv2 with addressdetails, reverse with layer=address and zoom=18
/// (the default layer returns radio towers), lat/lon/boundingbox are strings, address.country_code is lower case, structured fields are never mixed with q,
/// a point without OSM data answers an error object (NotFound, not Failed), accept-language picks the name of each address part in that language, else the plain name.
/// </summary>
public sealed class NominatimProvider : IGeocodingProvider
{
    private readonly HttpClient mClient;
    private readonly string mBaseUrl;
    private readonly ILogger mLogger;

    public NominatimProvider(string name, GeoProviderInfo info, string baseUrl, HttpClient client, ILogger<NominatimProvider> logger)
    {
        Name = name;
        Info = info;
        mBaseUrl = baseUrl.TrimEnd('/');
        mClient = client;
        mLogger = logger;
    }

    public string Name { get; }
    public GeoProviderInfo Info { get; }

    public async Task<GeoProviderAnswer> ReverseAsync(GeoReverseRequest request, CancellationToken cancellationToken)
    {
        var query = new ProviderSupport.Query()
            .Add("format", "jsonv2").Add("addressdetails", 1).Add("layer", "address").Add("zoom", 18)
            .Add("lat", request.Latitude).Add("lon", request.Longitude).Add("accept-language", request.Language);
        var (failure, json) = await ProviderSupport.GetJsonAsync(mClient, $"{mBaseUrl}/reverse?{query}", mLogger, Name, cancellationToken).ConfigureAwait(false);
        if (json == null) return GeoProviderAnswer.Fail(failure);
        using (json) return ParseReverse(json.RootElement);
    }

    public async Task<GeoProviderAnswer> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken)
    {
        var query = new ProviderSupport.Query().Add("format", "jsonv2").Add("addressdetails", 1).Add("limit", Math.Clamp(request.Limit, 1, 10)).Add("accept-language", request.Language);
        if (request.IsStructured)
        {
            // structured fields only, never together with q
            query.Add("street", request.Street).Add("city", request.City).Add("state", request.State).Add("postalcode", request.PostalCode).Add("country", request.Country);
        }
        else query.Add("q", request.Query);
        if (request.Countries.Count > 0) query.Add("countrycodes", string.Join(',', request.Countries.Select(c => c.ToLowerInvariant())));
        var box = request.Bounds ?? (request.Near is { } near ? new GeoBounds(near.Longitude - 0.5, near.Latitude - 0.5, near.Longitude + 0.5, near.Latitude + 0.5) : (GeoBounds?)null);
        if (box is { } b)
        {
            // a bias only (bounded=0): the results may lie outside the box
            query.Add("viewbox", $"{ProviderSupport.Coordinate(b.West)},{ProviderSupport.Coordinate(b.North)},{ProviderSupport.Coordinate(b.East)},{ProviderSupport.Coordinate(b.South)}").Add("bounded", 0);
        }
        var (failure, json) = await ProviderSupport.GetJsonAsync(mClient, $"{mBaseUrl}/search?{query}", mLogger, Name, cancellationToken).ConfigureAwait(false);
        if (json == null) return GeoProviderAnswer.Fail(failure);
        using (json) return ParseSearch(json.RootElement);
    }

    internal GeoProviderAnswer ParseReverse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
        if (root.TryGetProperty("error", out _)) return GeoProviderAnswer.NotFound();
        var place = ParsePlace(root);
        return place == null ? GeoProviderAnswer.Fail(GeoFailure.BadAnswer) : GeoProviderAnswer.Found(new[] { place });
    }

    internal GeoProviderAnswer ParseSearch(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object) return root.TryGetProperty("error", out _) ? GeoProviderAnswer.NotFound() : GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
        if (root.ValueKind != JsonValueKind.Array) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
        var places = new List<GeoPlace>();
        foreach (var item in root.EnumerateArray())
        {
            var place = ParsePlace(item);
            if (place == null) return GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
            places.Add(place);
        }
        return GeoProviderAnswer.Found(places);
    }

    // The longitude is "lon" (MF5 read "lng" and got 0, defect M1); the address parts come from "address", not from the top level (M2).
    private GeoPlace? ParsePlace(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var latitude = ProviderSupport.Number(item, "lat");
        var longitude = ProviderSupport.Number(item, "lon");
        if (latitude is not { } lat || longitude is not { } lon || !ProviderSupport.ValidPoint(lat, lon)) return null;

        item.TryGetProperty("address", out var parts);
        string? part(params string[] names)
        {
            foreach (var name in names)
                if (ProviderSupport.Text(parts, name) is { } value) return value;
            return null;
        }

        var countryCode = ProviderSupport.Country(part("country_code"));
        var stateCode = part("ISO3166-2-lvl4");
        var address = new GeoAddress
        {
            HouseNumber = part("house_number"),
            Street = part("road", "pedestrian", "footway", "cycleway", "path", "street", "residential"),
            District = part("suburb", "city_district", "neighbourhood", "quarter", "borough"),
            Locality = part("city", "town", "village", "hamlet", "municipality", "locality"),
            County = part("county"),
            State = part("state", "region", "province"),
            PostalCode = part("postcode"),
            Country = part("country"),
            CountryCode = countryCode,
            StateCode = stateCode,
        };
        var displayName = ProviderSupport.Text(item, "display_name");
        address = address with { Label = ProviderSupport.Label(address, displayName) };

        var rank = ProviderSupport.Number(item, "place_rank") is { } r ? (int)r : -1;
        var addressType = ProviderSupport.Text(item, "addresstype") ?? ProviderSupport.Text(item, "type");
        var precision = PrecisionOf(address, addressType, rank);
        var name = ProviderSupport.Text(item, "name");
        // a named place (a shop, a landmark): a name that is not the street, the city or another part of the address
        var named = name != null && addressType is not ("road" or "street" or "city" or "town" or "village" or "hamlet" or "suburb" or "neighbourhood" or "county" or "state" or "country" or "postcode" or "municipality" or "house" or "building")
            && name != address.Street && name != address.Locality && name != address.State && name != address.Country;

        return new GeoPlace
        {
            Latitude = lat,
            Longitude = lon,
            Precision = precision,
            Name = named ? name : null,
            Address = address,
            Bounds = ParseBounds(item),
            Provider = Name,
            Attribution = Info.Attribution,
        };
    }

    /// <summary>The table of this adapter: the address type first, the place rank (4 country ... 12 county, 16 city ... 25 postcode, 26 street ... 30 building) as the fallback.</summary>
    internal static GeoPrecision PrecisionOf(GeoAddress address, string? addressType, int placeRank)
    {
        if (!string.IsNullOrEmpty(address.HouseNumber)) return GeoPrecision.House;
        switch (addressType)
        {
            case "house" or "building" or "house_number": return GeoPrecision.House;
            case "road" or "street" or "footway" or "pedestrian" or "path" or "cycleway": return GeoPrecision.Street;
            case "postcode": return GeoPrecision.PostalCode;
            case "country": return GeoPrecision.Country;
            case "state" or "region" or "province" or "county" or "state_district": return GeoPrecision.Region;
            case "city" or "town" or "village" or "hamlet" or "suburb" or "neighbourhood" or "municipality" or "city_district" or "locality" or "quarter" or "borough":
                return GeoPrecision.Locality;
        }
        if (placeRank >= 26) return string.IsNullOrEmpty(address.Street) ? GeoPrecision.Other : GeoPrecision.Street;
        if (placeRank == 25) return GeoPrecision.PostalCode;
        if (placeRank >= 13) return GeoPrecision.Locality;
        if (placeRank >= 5) return GeoPrecision.Region;
        if (placeRank >= 1) return GeoPrecision.Country;
        return GeoPrecision.Other;
    }

    // "boundingbox": [south, north, west, east] as strings
    private static GeoBounds? ParseBounds(JsonElement item)
    {
        if (!item.TryGetProperty("boundingbox", out var box) || box.ValueKind != JsonValueKind.Array || box.GetArrayLength() != 4) return null;
        var values = box.EnumerateArray().Select(ProviderSupport.Number).ToArray();
        if (values.Any(v => v == null)) return null;
        return new GeoBounds(West: values[2]!.Value, South: values[0]!.Value, East: values[3]!.Value, North: values[1]!.Value);
    }
}
