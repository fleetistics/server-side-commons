using Shouldly;
using Xunit;
using static exs.Geocoding.Tests.Places;
using static exs.Geocoding.Tests.TestToken;

namespace exs.Geocoding.Tests;

/// <summary>Review of 22 Dec 2026: reuse of coarse answers, rejected requests and the breaker, what is logged above Debug.</summary>
public class GeocoderResilienceTests
{
    private static GeocoderRig Rig()
    {
        var rig = new GeocoderRig().SpecChains();
        rig.Locator.Result = new CoverageResult(CoverageKind.Inside, "US");
        return rig;
    }

    private static Task<GeoReverseResult> Ask(Geocoder geocoder, GeoUsage usage = GeoUsage.Interactive) =>
        geocoder.ReverseAsync(Reverse(32.7767, -96.7970, usage: usage), Ct);

    [Fact]
    public async Task A_city_is_reused_when_no_provider_has_anything_finer()
    {
        var rig = Rig();
        var mapTiler = rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality)));
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us", GeoPrecision.Locality)));
        var geocoder = rig.Build();
        await Ask(geocoder);
        var again = await Ask(geocoder);
        again.FromCache.ShouldBeTrue();
        again.Place!.Provider.ShouldBe("maptiler");
        mapTiler.Calls.ShouldBe(1);
        nominatim.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_city_kept_after_a_failure_is_asked_for_again()
    {
        var rig = Rig();
        var mapTiler = rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality)));
        rig.Nominatim(p => p.Fails());
        var geocoder = rig.Build();
        await Ask(geocoder);
        (await Ask(geocoder)).FromCache.ShouldBeFalse();
        mapTiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task What_the_bulk_chain_exhausted_is_not_final_for_an_interactive_caller()
    {
        var rig = Rig();
        var mapTiler = rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Region)));
        rig.Nominatim();
        var openweather = rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality)));
        var geocoder = rig.Build();
        await Ask(geocoder, GeoUsage.Bulk);
        (await Ask(geocoder, GeoUsage.Bulk)).FromCache.ShouldBeTrue();
        (await Ask(geocoder)).Place!.Provider.ShouldBe("openweather");
        openweather.Calls.ShouldBe(1);
        mapTiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_stored_city_marked_final_is_served_by_a_new_process()
    {
        var rig = Rig();
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us", GeoPrecision.Locality)));
        await Ask(rig.Build());
        (await Ask(rig.Build())).FromCache.ShouldBeTrue();
        nominatim.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Rejected_requests_do_not_switch_the_provider_off()
    {
        var rig = Rig();
        var mapTiler = rig.MapTiler(p => p.Fails(GeoFailure.Rejected));
        var geocoder = rig.Build();
        for (var i = 0; i < 8; i++) await geocoder.SearchAsync(new GeoSearchRequest { Query = "bad " + i, Mode = GeoSearchMode.Autocomplete }, Ct);
        mapTiler.Calls.ShouldBe(8);
    }

    [Fact]
    public async Task A_refused_key_and_the_switch_off_are_warnings_and_the_recovery_is_reported()
    {
        var rig = Rig();
        var mapTiler = rig.MapTiler(p => p.Fails(GeoFailure.Unauthorized));
        rig.Build();      // gives every fake its provider options
        var geocoder = rig.BuildLogging();
        for (var i = 0; i < 7; i++) await geocoder.SearchAsync(new GeoSearchRequest { Query = "q" + i, Mode = GeoSearchMode.Autocomplete }, Ct);
        mapTiler.Calls.ShouldBe(5);
        rig.Logs.Lines.Count(l => l.StartsWith("Warning ") && l.Contains("refused access")).ShouldBe(5);
        rig.Logs.Lines.Count(l => l.StartsWith("Warning ") && l.Contains("switched off")).ShouldBe(1);

        mapTiler.Returns(Place("maptiler"));
        rig.Time.Advance(TimeSpan.FromSeconds(61));
        await geocoder.SearchAsync(new GeoSearchRequest { Query = "after", Mode = GeoSearchMode.Autocomplete }, Ct);
        rig.Logs.Lines.ShouldContain(l => l.StartsWith("Information ") && l.Contains("answers again"));
    }
}
