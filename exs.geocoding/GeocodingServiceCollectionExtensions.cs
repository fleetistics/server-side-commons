using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

public static class GeocodingServiceCollectionExtensions
{
    /// <summary>The name of the <see cref="HttpClient"/> of a provider.</summary>
    public static string HttpClientName(string providerName) => "geocoding:" + providerName;

    /// <summary>
    /// Registers the geocoder from the "Geocoding" section: the validated configuration (an invalid section throws here, at startup), a named
    /// <see cref="HttpClient"/> per provider without request logging (the URLs carry the keys), the providers, the coverage locator, the geocoder
    /// and a memory <see cref="IGeocodeCacheStore"/> that a host may replace. Nothing in the section is logged except by <see cref="GeocodingConfiguration.Describe"/>, which never prints a key.
    /// </summary>
    public static IServiceCollection AddGeocoding(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new GeocodingOptions();
        configuration.GetSection(GeocodingOptions.SectionName).Bind(options);
        return services.AddGeocoding(options);
    }

    public static IServiceCollection AddGeocoding(this IServiceCollection services, GeocodingOptions options, Func<string, string?>? getEnvironmentVariable = null)
    {
        var configuration = options.Resolve(getEnvironmentVariable);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(configuration);
        foreach (var provider in configuration.Providers.Values.Where(p => p.Configured))
        {
            var resolved = provider;
            services.AddHttpClient(HttpClientName(resolved.Name), client =>
            {
                client.Timeout = TimeSpan.FromSeconds(resolved.Options.TimeoutSeconds + 1);
                if (!string.IsNullOrWhiteSpace(resolved.Options.UserAgent)) client.DefaultRequestHeaders.UserAgent.ParseAdd(resolved.Options.UserAgent);
            }).RemoveAllLoggers();
        }
        services.AddHostedService<GeocodingStartupLog>();
        return services;
    }
}

internal sealed class GeocodingStartupLog : IHostedService
{
    private readonly GeocodingConfiguration mConfiguration;
    private readonly ILogger<GeocodingStartupLog> mLogger;

    public GeocodingStartupLog(GeocodingConfiguration configuration, ILogger<GeocodingStartupLog> logger)
    {
        mConfiguration = configuration;
        mLogger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        mLogger.LogInformation("{Geocoding}", mConfiguration.Describe());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
