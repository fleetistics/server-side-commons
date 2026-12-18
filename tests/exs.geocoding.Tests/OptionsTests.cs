using Microsoft.Extensions.Configuration;
using Shouldly;
using Xunit;

namespace exs.Geocoding.Tests;

public class OptionsTests
{
    internal const string SpecSection = """
    {
      "Geocoding": {
        "Enabled": true,
        "Providers": {
          "maptiler": { "Type": "MapTiler", "BaseUrl": "https://api.maptiler.com", "ApiKey": "", "ApiKeyEnvironmentVariable": "GEOCODING_MAPTILER_API_KEY",
            "Countries": ["*"], "MayStore": false, "AllowsBulk": true, "RatePerSecond": 10 },
          "nominatim-us": { "Type": "Nominatim", "BaseUrl": "http://192.168.10.93", "Countries": ["US"], "MayStore": true, "AllowsBulk": true,
            "RatePerSecond": 20, "TimeoutSeconds": 4, "UserAgent": "fleetistics-new-gen", "Attribution": "© OpenStreetMap contributors" },
          "openweather": { "Type": "OpenWeather", "BaseUrl": "https://api.openweathermap.org", "ApiKeyEnvironmentVariable": "OPENWEATHER_API_KEY",
            "Countries": ["*"], "MaxPrecision": "Locality", "MayStore": false, "RatePerSecond": 5 }
        },
        "Chains": { "Reverse": ["maptiler", "nominatim-us", "openweather"], "Search": ["maptiler", "nominatim-us"], "Autocomplete": ["maptiler"], "Bulk": ["maptiler", "nominatim-us"] },
        "BorderBandMeters": 2000,
        "Breaker": { "Failures": 5, "OpenSeconds": 60 },
        "DeadlineSeconds": 8,
        "Bulk": { "MaxRequestsPerDay": 5000 },
        "Cache": { "ReverseCellDecimals": 4, "ReverseDays": 90, "SearchDays": 30, "NotFoundHours": 24, "MemoryMinutes": 10, "MemoryEntries": 50000 }
      }
    }
    """;

    internal static GeocodingOptions Load(string json)
    {
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
        var options = new GeocodingOptions();
        configuration.GetSection(GeocodingOptions.SectionName).Bind(options);
        return options;
    }

    internal static Func<string, string?> Env(params (string name, string value)[] values) => name => values.FirstOrDefault(v => v.name == name).value;

    [Fact]
    public void The_section_of_spec_8_binds_and_validates()
    {
        var configuration = Load(SpecSection).Resolve(Env(("GEOCODING_MAPTILER_API_KEY", "k1"), ("OPENWEATHER_API_KEY", "k2")));
        configuration.Providers.Count.ShouldBe(3);
        configuration.Providers["maptiler"].Configured.ShouldBeTrue();
        configuration.Providers["nominatim-us"].Countries.ShouldBe(new[] { "US" });
        configuration.Providers["nominatim-us"].Options.MayStore.ShouldBeTrue();
        configuration.Providers["openweather"].MaxPrecision.ShouldBe(GeoPrecision.Locality);
        configuration.Options.Chains.Reverse.ShouldBe(new[] { "maptiler", "nominatim-us", "openweather" });
        configuration.Options.Breaker.Failures.ShouldBe(5);
        configuration.Options.Cache.MemoryEntries.ShouldBe(50000);
    }

    [Fact]
    public void A_provider_without_its_key_is_not_configured_but_is_not_an_error()
    {
        var configuration = Load(SpecSection).Resolve(Env());
        configuration.Providers["maptiler"].Configured.ShouldBeFalse();
        configuration.Providers["openweather"].Configured.ShouldBeFalse();
        configuration.Providers["nominatim-us"].Configured.ShouldBeTrue();
        configuration.Describe().ShouldContain("NOT CONFIGURED");
    }

    [Fact]
    public void The_key_is_the_setting_else_the_environment_variable()
    {
        var json = SpecSection.Replace("\"ApiKey\": \"\"", "\"ApiKey\": \"from-setting\"");
        var configuration = Load(json).Resolve(Env(("GEOCODING_MAPTILER_API_KEY", "from-env")));
        configuration.Providers["maptiler"].KeySource.ShouldBe("setting");
        var viaEnvironment = Load(SpecSection).Resolve(Env(("GEOCODING_MAPTILER_API_KEY", "from-env")));
        viaEnvironment.Providers["maptiler"].KeySource.ShouldContain("GEOCODING_MAPTILER_API_KEY");
    }

    [Fact]
    public void Describe_never_prints_a_key()
    {
        var json = SpecSection.Replace("\"ApiKey\": \"\"", "\"ApiKey\": \"SECRET-SETTING-KEY\"");
        var text = Load(json).Resolve(Env(("OPENWEATHER_API_KEY", "SECRET-ENV-KEY"))).Describe();
        text.ShouldNotContain("SECRET-SETTING-KEY");
        text.ShouldNotContain("SECRET-ENV-KEY");
        text.ShouldContain("OPENWEATHER_API_KEY");
        text.ShouldContain("setting");
    }

    [Fact]
    public void An_unknown_provider_type_is_refused_and_names_the_setting()
    {
        var json = SpecSection.Replace("\"Type\": \"MapTiler\"", "\"Type\": \"Bing\"");
        var error = Should.Throw<InvalidOperationException>(() => Load(json).Resolve(Env()));
        error.Message.ShouldContain("Providers:maptiler:Type");
        error.Message.ShouldContain("Bing");
    }

    [Fact]
    public void A_chain_that_names_a_missing_provider_is_refused()
    {
        var json = SpecSection.Replace("\"Autocomplete\": [\"maptiler\"]", "\"Autocomplete\": [\"geoapify\"]");
        var error = Should.Throw<InvalidOperationException>(() => Load(json).Resolve(Env()));
        error.Message.ShouldContain("Chains:Autocomplete");
        error.Message.ShouldContain("geoapify");
    }

    [Fact]
    public void OpenWeather_cannot_be_in_a_search_chain()
    {
        var json = SpecSection.Replace("\"Search\": [\"maptiler\", \"nominatim-us\"]", "\"Search\": [\"maptiler\", \"openweather\"]");
        Should.Throw<InvalidOperationException>(() => Load(json).Resolve(Env())).Message.ShouldContain("does not support search");
    }

    [Fact]
    public void Nominatim_cannot_be_in_the_autocomplete_chain()
    {
        var json = SpecSection.Replace("\"Autocomplete\": [\"maptiler\"]", "\"Autocomplete\": [\"nominatim-us\"]");
        Should.Throw<InvalidOperationException>(() => Load(json).Resolve(Env())).Message.ShouldContain("autocomplete");
    }

    [Fact]
    public void The_bulk_chain_may_only_list_providers_that_allow_bulk()
    {
        var json = SpecSection.Replace("\"Bulk\": [\"maptiler\", \"nominatim-us\"]", "\"Bulk\": [\"maptiler\", \"openweather\"]");
        Should.Throw<InvalidOperationException>(() => Load(json).Resolve(Env())).Message.ShouldContain("AllowsBulk");
    }

    [Fact]
    public void Nominatim_needs_a_base_url()
    {
        var json = SpecSection.Replace("\"BaseUrl\": \"http://192.168.10.93\", ", "");
        Should.Throw<InvalidOperationException>(() => Load(json).Resolve(Env())).Message.ShouldContain("Providers:nominatim-us:BaseUrl");
    }

    [Fact]
    public void A_disabled_section_is_not_validated()
    {
        var json = SpecSection.Replace("\"Enabled\": true", "\"Enabled\": false").Replace("\"Type\": \"MapTiler\"", "\"Type\": \"Bing\"");
        var configuration = Load(json).Resolve(Env());
        configuration.Providers.ShouldBeEmpty();
        configuration.Describe().ShouldContain("disabled");
    }

    [Fact]
    public void MayStore_is_false_unless_set()
    {
        var configuration = Load(SpecSection).Resolve(Env(("GEOCODING_MAPTILER_API_KEY", "k")));
        configuration.Providers["maptiler"].CreateInfo().MayStore.ShouldBeFalse();
        configuration.Providers["nominatim-us"].CreateInfo().MayStore.ShouldBeTrue();
    }
}
