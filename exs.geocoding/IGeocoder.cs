namespace exs.Geocoding;

public interface IGeocoder
{
    Task<GeoReverseResult> ReverseAsync(GeoReverseRequest request, CancellationToken cancellationToken);
    Task<GeoSearchResult> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken);
}

public interface IGeocodingProvider
{
    /// <summary>The configuration key, e.g. "nominatim-us".</summary>
    string Name { get; }
    GeoProviderInfo Info { get; }
    Task<GeoProviderAnswer> ReverseAsync(GeoReverseRequest request, CancellationToken cancellationToken);
    Task<GeoProviderAnswer> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken);
}
