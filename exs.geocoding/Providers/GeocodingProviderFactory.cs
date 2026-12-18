using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

/// <summary>Creates the adapter of a configured provider by its type.</summary>
public static class GeocodingProviderFactory
{
    public static IGeocodingProvider Create(ResolvedProvider provider, HttpClient client, ILoggerFactory loggerFactory)
    {
        var info = provider.CreateInfo();
        return provider.Type switch
        {
            GeocodingProviderTypes.Nominatim => new NominatimProvider(provider.Name, info, provider.BaseUrl, client, loggerFactory.CreateLogger<NominatimProvider>()),
            GeocodingProviderTypes.MapTiler => new MapTilerProvider(provider.Name, info, provider.BaseUrl, provider.ApiKey ?? throw NoKey(provider), client, loggerFactory.CreateLogger<MapTilerProvider>()),
            GeocodingProviderTypes.OpenWeather => new OpenWeatherProvider(provider.Name, info, provider.BaseUrl, provider.ApiKey ?? throw NoKey(provider), client, loggerFactory.CreateLogger<OpenWeatherProvider>()),
            _ => throw new InvalidOperationException($"Geocoding provider type '{provider.Type}' has no adapter."),
        };
    }

    private static InvalidOperationException NoKey(ResolvedProvider provider) => new($"Geocoding provider '{provider.Name}' has no key and cannot be created.");
}
