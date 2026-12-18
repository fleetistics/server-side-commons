using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using static exs.Geocoding.Tests.TestToken;

namespace exs.Geocoding.Tests;

public class RegistrationTests
{
    private static ServiceProvider Build(string json, Func<string, string?> env, ListLoggerFactory? logs = null, Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(logs ?? new ListLoggerFactory());
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddGeocoding(OptionsTests.Load(json), env);
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_spec_configuration_registers_the_providers_that_have_their_keys()
    {
        using var provider = Build(OptionsTests.SpecSection, OptionsTests.Env(("GEOCODING_MAPTILER_API_KEY", "k1")));
        var providers = provider.GetServices<IGeocodingProvider>().ToList();
        providers.Select(p => p.Name).ShouldBe(new[] { "maptiler", "nominatim-us" });      // OpenWeather has no key: skipped
        providers[0].ShouldBeOfType<MapTilerProvider>();
        providers[1].ShouldBeOfType<NominatimProvider>();
        provider.GetRequiredService<IGeocoder>().ShouldBeOfType<Geocoder>();
        provider.GetRequiredService<ICoverageLocator>().ShouldBeOfType<LazyCoverageLocator>();
    }

    [Fact]
    public void The_memory_store_is_the_default_and_a_host_can_replace_it()
    {
        using var defaults = Build(OptionsTests.SpecSection, OptionsTests.Env());
        defaults.GetRequiredService<IGeocodeCacheStore>().ShouldBeOfType<MemoryGeocodeCacheStore>();

        var replacement = new SpyStore();
        using var replaced = Build(OptionsTests.SpecSection, OptionsTests.Env(), more: s => s.Replace(ServiceDescriptor.Singleton<IGeocodeCacheStore>(replacement)));
        replaced.GetRequiredService<IGeocodeCacheStore>().ShouldBeSameAs(replacement);
    }

    [Fact]
    public void Each_provider_has_its_own_named_HttpClient_with_its_timeout_and_user_agent()
    {
        using var provider = Build(OptionsTests.SpecSection, OptionsTests.Env(("GEOCODING_MAPTILER_API_KEY", "k1")));
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var nominatim = factory.CreateClient(GeocodingServiceCollectionExtensions.HttpClientName("nominatim-us"));
        nominatim.DefaultRequestHeaders.UserAgent.ToString().ShouldBe("fleetistics-new-gen");
        nominatim.Timeout.ShouldBe(TimeSpan.FromSeconds(5));
        factory.CreateClient(GeocodingServiceCollectionExtensions.HttpClientName("maptiler")).Timeout.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_HttpClients_have_no_request_logging_because_the_urls_carry_keys()
    {
        // RemoveAllLoggers: no "System.Net.Http.HttpClient.<name>.*" log line, whatever the level, when a request is made
        var logs = new ListLoggerFactory();
        using var provider = Build(OptionsTests.SpecSection, OptionsTests.Env(("GEOCODING_MAPTILER_API_KEY", "SECRET-KEY-123")), logs);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(GeocodingServiceCollectionExtensions.HttpClientName("maptiler"));
        client.BaseAddress = new Uri("http://127.0.0.1:1");
        try { await client.GetAsync("/geocoding/1,2.json?key=SECRET-KEY-123", Ct); } catch (HttpRequestException) { }
        logs.All().ShouldNotContain("SECRET-KEY-123");
        logs.Lines.Where(l => l.Contains("System.Net.Http.HttpClient")).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_startup_log_lists_every_provider_and_where_its_key_comes_from_never_the_key()
    {
        var logs = new ListLoggerFactory();
        using var provider = Build(OptionsTests.SpecSection.Replace("\"ApiKey\": \"\"", "\"ApiKey\": \"KEY-FROM-SETTING\""), OptionsTests.Env(("OPENWEATHER_API_KEY", "KEY-FROM-ENV")), logs);
        foreach (var hosted in provider.GetServices<IHostedService>()) await hosted.StartAsync(Ct);
        var text = logs.All();
        text.ShouldContain("maptiler");
        text.ShouldContain("nominatim-us");
        text.ShouldContain("openweather");
        text.ShouldContain("OPENWEATHER_API_KEY");
        text.ShouldNotContain("KEY-FROM-SETTING");
        text.ShouldNotContain("KEY-FROM-ENV");
    }

    [Fact]
    public void An_invalid_section_fails_at_registration_not_at_the_first_request()
    {
        var json = OptionsTests.SpecSection.Replace("\"Type\": \"Nominatim\"", "\"Type\": \"Bing\"");
        Should.Throw<InvalidOperationException>(() => Build(json, OptionsTests.Env()));
    }

    [Fact]
    public void A_disabled_section_registers_nothing_that_calls_out()
    {
        using var provider = Build(OptionsTests.SpecSection.Replace("\"Enabled\": true", "\"Enabled\": false"), OptionsTests.Env(("GEOCODING_MAPTILER_API_KEY", "k")));
        provider.GetServices<IGeocodingProvider>().ShouldBeEmpty();
        provider.GetRequiredService<IGeocoder>().ShouldNotBeNull();
    }

    [Fact]
    public async Task The_registered_geocoder_answers_through_the_registered_providers()
    {
        // the whole stack with the real locator, Nominatim and MapTiler on fake HTTP: MapTiler fails, our Nominatim answers a Dallas point
        var handler = new FakeHandler(request => request.RequestUri!.Host == "api.maptiler.com"
            ? FakeHandler.Reply("{}", System.Net.HttpStatusCode.InternalServerError)
            : FakeHandler.Reply(Fixtures.Load("nominatim/reverse-us-house.synthetic.json")));
        using var provider = Build(OptionsTests.SpecSection, OptionsTests.Env(("GEOCODING_MAPTILER_API_KEY", "k1")), more: services =>
        {
            services.AddHttpClient(GeocodingServiceCollectionExtensions.HttpClientName("maptiler")).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(GeocodingServiceCollectionExtensions.HttpClientName("nominatim-us")).ConfigurePrimaryHttpMessageHandler(() => handler);
        });
        var result = await provider.GetRequiredService<IGeocoder>().ReverseAsync(new GeoReverseRequest { Latitude = 32.7767, Longitude = -96.7970, Language = "uk-UA" }, Ct);
        result.Status.ShouldBe(GeoResultStatus.Found);
        result.Place!.Provider.ShouldBe("nominatim-us");
        result.Place.Address.Label.ShouldBe("1500 Marilla Street, Dallas, TX 75201");
        handler.Requests.Select(r => r.Host).ShouldBe(new[] { "api.maptiler.com", "192.168.10.93" });
        System.Web.HttpUtility.ParseQueryString(handler.Requests[1].Query)["accept-language"].ShouldBe("uk");
    }
}
