using Shouldly;
using Xunit;
using static exs.Geocoding.Tests.Places;
using static exs.Geocoding.Tests.TestToken;

namespace exs.Geocoding.Tests;

/// <summary>Spec 11 "Routing": which providers may answer for which point or search (spec 5.1, 5.2), with the real coverage locator.</summary>
public class GeocoderRoutingTests
{
    private static readonly ICoverageLocator Real = CoverageLocator.LoadEmbedded();

    private static GeocoderRig Rig() => new GeocoderRig { RealLocator = Real }.SpecChains();

    [Fact]
    public async Task Dallas_asks_MapTiler_first_and_stops_when_it_is_fine_enough()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var nominatim = rig.Nominatim();
        var openweather = rig.OpenWeather();
        var result = await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        result.Status.ShouldBe(GeoResultStatus.Found);
        result.Place!.Provider.ShouldBe("maptiler");
        nominatim.Calls.ShouldBe(0);
        openweather.Calls.ShouldBe(0);
        maptiler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Dallas_falls_back_to_Nominatim_when_MapTiler_fails()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        result.Place!.Provider.ShouldBe("nominatim-us");
        nominatim.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Dallas_falls_back_to_Nominatim_when_MapTiler_is_coarser_than_asked()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality)));
        rig.Nominatim(p => p.Returns(Place("nominatim-us", GeoPrecision.House)));
        var result = await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        result.Place!.Provider.ShouldBe("nominatim-us");
        result.Place.Precision.ShouldBe(GeoPrecision.House);
    }

    // M5: with MapTiler first, an empty answer must not stop the chain
    [Fact]
    public async Task M5_an_empty_answer_from_the_first_provider_makes_the_chain_try_the_second()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.OnReverse = (_, _) => Task.FromResult(GeoProviderAnswer.NotFound()));
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        maptiler.Calls.ShouldBe(1);
        nominatim.Calls.ShouldBe(1);
        result.Place!.Provider.ShouldBe("nominatim-us");
    }

    [Fact]
    public async Task Miami_Beach_close_to_the_sea_is_Inside_so_Nominatim_may_answer()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us", lat: 25.79, lon: -80.13)));
        (await rig.Build().ReverseAsync(Reverse(MiamiBeach.Lat, MiamiBeach.Lon), Ct)).Place!.Provider.ShouldBe("nominatim-us");
        nominatim.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Toronto_never_goes_to_Nominatim_even_when_everything_else_fails()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality, "CA", 43.65, -79.38, "Toronto, Ontario")));
        var result = await rig.Build().ReverseAsync(Reverse(Toronto.Lat, Toronto.Lon), Ct);
        nominatim.Calls.ShouldBe(0);
        result.Place!.Provider.ShouldBe("openweather");
    }

    [Fact]
    public async Task The_Detroit_riverside_in_the_border_band_never_goes_to_Nominatim()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality, "US")));
        var result = await rig.Build().ReverseAsync(Reverse(DetroitRiverside.Lat, DetroitRiverside.Lon), Ct);
        nominatim.Calls.ShouldBe(0);
        result.Place!.Provider.ShouldBe("openweather");
    }

    [Fact]
    public async Task The_Gulf_of_Mexico_is_Outside_and_nothing_found_is_NotFound()
    {
        var rig = Rig();
        rig.MapTiler();
        var nominatim = rig.Nominatim();
        rig.OpenWeather();
        var result = await rig.Build().ReverseAsync(Reverse(GulfOfMexico.Lat, GulfOfMexico.Lon), Ct);
        result.Status.ShouldBe(GeoResultStatus.NotFound);
        result.Place.ShouldBeNull();
        nominatim.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_place_in_another_country_for_an_Inside_point_is_dropped()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", country: "MX")));      // MapTiler answers a Mexican place for Dallas
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        result.Place!.Provider.ShouldBe("nominatim-us");
    }

    [Fact]
    public async Task A_place_outside_the_providers_countries_is_dropped_and_the_answer_counts_as_NotFound()
    {
        var rig = Rig();
        rig.MapTiler();
        rig.Nominatim(p => p.Returns(Place("nominatim-us", country: "CA")));
        var result = await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        result.Status.ShouldBe(GeoResultStatus.NotFound);
    }

    [Fact]
    public async Task Every_eligible_provider_failing_is_Failed_not_NotFound()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Fails(GeoFailure.Timeout));
        rig.OpenWeather(p => p.Fails(GeoFailure.RateLimited));
        (await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct)).Status.ShouldBe(GeoResultStatus.Failed);
    }

    [Fact]
    public async Task No_eligible_provider_is_Failed()
    {
        var rig = Rig();
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));       // the only one configured, and Toronto is not its country
        (await rig.Build().ReverseAsync(Reverse(Toronto.Lat, Toronto.Lon), Ct)).Status.ShouldBe(GeoResultStatus.Failed);
    }

    [Fact]
    public async Task The_language_goes_to_the_provider_as_its_primary_subtag()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        await rig.Build().ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon, "uk-UA"), Ct);
        maptiler.ReverseCalls.Single().Language.ShouldBe("uk");
        GeoLanguage.Normalize("pt_BR").ShouldBe("pt");
        GeoLanguage.Normalize("EN-us").ShouldBe("en");
        GeoLanguage.Normalize("").ShouldBe("en");
        GeoLanguage.Normalize("x").ShouldBe("en");
        GeoLanguage.Normalize("zh-Hans-CN").ShouldBe("zh");
    }

    [Fact]
    public async Task An_invalid_point_is_refused()
    {
        var geocoder = Rig().Build();
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => geocoder.ReverseAsync(Reverse(91, 0), Ct));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => geocoder.ReverseAsync(Reverse(0, 181), Ct));
    }

    // ------------------------------------------------------------------------------------------------------------------------------------ search

    private static GeoSearchRequest Search(string query, params string[] countries) => new() { Query = query, Countries = countries };

    [Fact]
    public async Task A_search_without_countries_asks_only_global_providers_so_Toronto_is_never_Toronto_Ohio()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality, "CA", 43.65, -79.38, "Toronto, Ontario, Canada")));
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us", GeoPrecision.Locality, "US", 41.65, -83.54, "Toronto, Ohio")));
        var result = await rig.Build().SearchAsync(Search("Toronto"), Ct);
        result.Places.Single().Provider.ShouldBe("maptiler");
        result.Limited.ShouldBeNull();
        nominatim.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_search_without_countries_does_not_ask_Nominatim_even_when_MapTiler_finds_nothing()
    {
        var rig = Rig();
        rig.MapTiler();
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(Search("Toronto"), Ct);
        result.Status.ShouldBe(GeoResultStatus.NotFound);
        nominatim.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_search_in_the_USA_only_asks_MapTiler_then_Nominatim_with_the_country_filter()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(Search("Dallas", "us"), Ct);
        result.Places.Single().Provider.ShouldBe("nominatim-us");
        result.Limited.ShouldBeNull();      // the user asked for the USA: nothing was left out
        maptiler.SearchCalls.Single().Countries.ShouldBe(new[] { "US" });
        nominatim.SearchCalls.Single().Countries.ShouldBe(new[] { "US" });
    }

    [Fact]
    public async Task A_search_in_the_USA_and_Canada_does_not_ask_Nominatim_in_the_main_chain()
    {
        var rig = Rig();
        rig.MapTiler();
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        await rig.Build().SearchAsync(Search("Dallas", "US", "CA"), Ct);
        nominatim.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task With_no_global_provider_configured_the_limited_one_is_tried_last_and_Limited_is_set()
    {
        var rig = Rig();
        rig.Options.Chains.Search = new() { "nominatim-us" };
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(Search("Dallas"), Ct);
        result.Status.ShouldBe(GeoResultStatus.Found);
        result.Limited.ShouldBe(new[] { "US" });
        nominatim.SearchCalls.Single().Countries.ShouldBe(new[] { "US" });
    }

    [Fact]
    public async Task When_every_global_provider_fails_the_limited_one_is_tried_last_and_Limited_is_set()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(Search("Dallas"), Ct);
        result.Places.Single().Provider.ShouldBe("nominatim-us");
        result.Limited.ShouldBe(new[] { "US" });
    }

    [Fact]
    public async Task The_limited_provider_gets_only_the_requested_countries_it_covers()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(Search("Dallas", "US", "CA"), Ct);
        nominatim.SearchCalls.Single().Countries.ShouldBe(new[] { "US" });
        result.Limited.ShouldBe(new[] { "US" });
    }

    [Fact]
    public async Task A_limited_provider_is_not_tried_for_countries_it_does_not_cover()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(Search("Toronto", "CA"), Ct);
        result.Status.ShouldBe(GeoResultStatus.Failed);
        nominatim.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Autocomplete_uses_only_providers_that_can_do_it()
    {
        var rig = Rig();
        rig.Options.Chains.Autocomplete = new() { "nominatim-us", "maptiler" };       // a misordered list does not make Nominatim a type-ahead provider
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.Build().SearchAsync(new GeoSearchRequest { Query = "1500 mari", Mode = GeoSearchMode.Autocomplete, Countries = new[] { "US" } }, Ct);
        result.Places.Single().Provider.ShouldBe("maptiler");
        nominatim.Calls.ShouldBe(0);
        maptiler.SearchCalls.Single().Mode.ShouldBe(GeoSearchMode.Autocomplete);
    }

    [Fact]
    public async Task A_search_takes_a_query_or_structured_parts_never_both_and_never_none()
    {
        var geocoder = Rig().Build();
        await Should.ThrowAsync<ArgumentException>(() => geocoder.SearchAsync(new GeoSearchRequest { Query = "x", City = "Dallas" }, Ct));
        await Should.ThrowAsync<ArgumentException>(() => geocoder.SearchAsync(new GeoSearchRequest(), Ct));
    }

    [Fact]
    public async Task The_limit_is_kept_between_1_and_10_and_the_places_are_trimmed()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Enumerable.Range(0, 12).Select(i => Place("maptiler", lat: 30 + i)).ToArray()));
        var result = await rig.Build().SearchAsync(new GeoSearchRequest { Query = "x", Limit = 50 }, Ct);
        maptiler.SearchCalls.Single().Limit.ShouldBe(10);
        result.Places.Count.ShouldBe(10);
    }
}
