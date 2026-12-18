namespace exs.Geocoding;

public readonly record struct GeoPoint(double Latitude, double Longitude);

public readonly record struct GeoBounds(double West, double South, double East, double North);

public sealed record GeoReverseRequest
{
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    /// <summary>ISO 639-1, e.g. "en", "uk"; the geocoder keeps only the primary subtag.</summary>
    public string Language { get; init; } = "en";
    /// <summary>A coarser answer makes the chain try the next provider (spec 5.3).</summary>
    public GeoPrecision MinPrecision { get; init; } = GeoPrecision.Street;
    public GeoUsage Usage { get; init; } = GeoUsage.Interactive;
}

public sealed record GeoSearchRequest
{
    /// <summary>Free text; or the structured parts below, never both.</summary>
    public string? Query { get; init; }
    public string? Street { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string? Country { get; init; }
    public GeoSearchMode Mode { get; init; } = GeoSearchMode.Full;
    /// <summary>ISO 3166-1 alpha-2; empty = anywhere.</summary>
    public IReadOnlyList<string> Countries { get; init; } = Array.Empty<string>();
    /// <summary>Bias, usually the map centre.</summary>
    public GeoPoint? Near { get; init; }
    /// <summary>Bias, usually the visible map.</summary>
    public GeoBounds? Bounds { get; init; }
    /// <summary>1..10.</summary>
    public int Limit { get; init; } = 5;
    public string Language { get; init; } = "en";
    public GeoUsage Usage { get; init; } = GeoUsage.Interactive;

    public bool IsStructured => !string.IsNullOrWhiteSpace(Street) || !string.IsNullOrWhiteSpace(City) || !string.IsNullOrWhiteSpace(State)
        || !string.IsNullOrWhiteSpace(PostalCode) || !string.IsNullOrWhiteSpace(Country);
}

public sealed record GeoAddress
{
    /// <summary>One line for display, built by the server (spec 4.5).</summary>
    public string Label { get; init; } = "";
    public string? HouseNumber { get; init; }
    public string? Street { get; init; }
    public string? District { get; init; }
    public string? Locality { get; init; }
    public string? County { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string? Country { get; init; }
    /// <summary>ISO 3166-2 subdivision, e.g. "US-TX", when the provider gives it.</summary>
    public string? StateCode { get; init; }
    /// <summary>ISO 3166-1 alpha-2, upper case.</summary>
    public string? CountryCode { get; init; }
}

public sealed record GeoPlace
{
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public GeoPrecision Precision { get; init; }
    /// <summary>A named place (a business, a landmark), when the result is one.</summary>
    public string? Name { get; init; }
    public GeoAddress Address { get; init; } = new();
    /// <summary>So the map can zoom to a city or a state.</summary>
    public GeoBounds? Bounds { get; init; }
    /// <summary>Provider name (the configuration key), for logs and the client's attribution.</summary>
    public string Provider { get; init; } = "";
    public string Attribution { get; init; } = "";
}

public sealed record GeoProviderInfo
{
    /// <summary>"Nominatim" | "MapTiler" | "OpenWeather" | ...</summary>
    public string Type { get; init; } = "";
    public bool Reverse { get; init; }
    public bool Search { get; init; }
    public bool Autocomplete { get; init; }
    public bool Structured { get; init; }
    /// <summary>ISO alpha-2 it covers; "*" = the world.</summary>
    public IReadOnlyList<string> Countries { get; init; } = new[] { "*" };
    /// <summary>The finest precision it can give (OpenWeather: Locality).</summary>
    public GeoPrecision MaxPrecision { get; init; } = GeoPrecision.House;
    /// <summary>Its terms allow keeping results in our database (spec 6).</summary>
    public bool MayStore { get; init; }
    /// <summary>May be used by background jobs (spec 10).</summary>
    public bool AllowsBulk { get; init; }
    public string Attribution { get; init; } = "";

    public bool IsGlobal => Countries.Contains("*");
}

/// <summary>A provider answer is one of three, never an empty object (spec 4.1, MF5 defect M5).</summary>
public sealed class GeoProviderAnswer
{
    public GeoOutcome Outcome { get; private init; }
    public IReadOnlyList<GeoPlace> Places { get; private init; } = Array.Empty<GeoPlace>();
    public GeoFailure Failure { get; private init; }

    public static GeoProviderAnswer Found(IReadOnlyList<GeoPlace> places) =>
        places.Count == 0 ? NotFound() : new GeoProviderAnswer { Outcome = GeoOutcome.Found, Places = places };
    public static GeoProviderAnswer NotFound() => new() { Outcome = GeoOutcome.NotFound };
    public static GeoProviderAnswer Fail(GeoFailure failure) => new() { Outcome = GeoOutcome.Failed, Failure = failure == GeoFailure.None ? GeoFailure.BadAnswer : failure };
}

public sealed class GeoReverseResult
{
    public GeoResultStatus Status { get; init; }
    /// <summary>Set when <see cref="Status"/> is Found.</summary>
    public GeoPlace? Place { get; init; }
    public bool FromCache { get; init; }
    /// <summary>Bulk only: the daily MapTiler budget was used up, so the point is left for the next day.</summary>
    public bool BudgetExhausted { get; init; }
}

public sealed class GeoSearchResult
{
    public GeoResultStatus Status { get; init; }
    /// <summary>Best first; empty unless <see cref="Status"/> is Found.</summary>
    public IReadOnlyList<GeoPlace> Places { get; init; } = Array.Empty<GeoPlace>();
    /// <summary>Set when only country-limited providers answered (spec 5.2): the countries the results are limited to.</summary>
    public IReadOnlyList<string>? Limited { get; init; }
    public bool FromCache { get; init; }
    public bool BudgetExhausted { get; init; }
}
