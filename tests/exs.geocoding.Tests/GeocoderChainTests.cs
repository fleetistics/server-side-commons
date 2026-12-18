using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using static exs.Geocoding.Tests.Places;
using static exs.Geocoding.Tests.TestToken;

namespace exs.Geocoding.Tests;

/// <summary>Spec 11 "Chain": precision, breaker, rate limit, timeout and deadline, best so far, bulk budget, logging.</summary>
public class GeocoderChainTests
{
    private static GeocoderRig Rig()
    {
        var rig = new GeocoderRig().SpecChains();
        rig.Locator.Result = new CoverageResult(CoverageKind.Inside, "US");
        return rig;
    }

    private static Task<GeoReverseResult> Ask(Geocoder geocoder, double lat = 32.7767, double lon = -96.7970, GeoPrecision min = GeoPrecision.Street, GeoUsage usage = GeoUsage.Interactive) =>
        geocoder.ReverseAsync(Reverse(lat, lon, "en", min, usage), Ct);

    [Fact]
    public async Task A_coarse_answer_then_a_better_one_gives_the_better_one()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Region)));
        rig.Nominatim(p => p.Returns(Place("nominatim-us", GeoPrecision.Street)));
        var openweather = rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality)));
        var result = await Ask(rig.Build());
        result.Place!.Provider.ShouldBe("nominatim-us");
        openweather.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task When_nothing_is_fine_enough_the_best_coarse_answer_is_kept()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Region)));
        rig.Nominatim(p => p.Fails());
        var openweather = rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality)));
        var result = await Ask(rig.Build());
        result.Status.ShouldBe(GeoResultStatus.Found);
        result.Place!.Provider.ShouldBe("openweather");     // a Locality is finer than MapTiler's Region
        result.Place.Precision.ShouldBe(GeoPrecision.Locality);
        openweather.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_provider_that_cannot_be_finer_than_the_answer_kept_is_not_called()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality)));
        rig.Nominatim(p => p.Fails());
        var openweather = rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality)));
        var result = await Ask(rig.Build());
        result.Place!.Provider.ShouldBe("maptiler");
        openweather.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task MinPrecision_Locality_accepts_a_city_straight_away()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality)));
        var nominatim = rig.Nominatim();
        (await Ask(rig.Build(), min: GeoPrecision.Locality)).Place!.Provider.ShouldBe("maptiler");
        nominatim.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task One_NotFound_among_failures_is_NotFound()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        rig.Nominatim();
        rig.OpenWeather(p => p.Fails());
        (await Ask(rig.Build())).Status.ShouldBe(GeoResultStatus.NotFound);
    }

    [Fact]
    public async Task The_caller_cancelling_stops_everything_and_is_not_a_failure()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Hangs());
        var nominatim = rig.Nominatim();
        using var cts = new CancellationTokenSource();
        var task = rig.Build().ReverseAsync(Reverse(32.7767, -96.7970), cts.Token);
        await Task.Delay(20, Ct);
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => task);
        nominatim.Calls.ShouldBe(0);
        maptiler.Calls.ShouldBe(1);
    }

    // ------------------------------------------------------------------------------------------------------------------------------ the breaker

    [Fact]
    public async Task The_breaker_opens_after_5_failures_and_closes_after_the_pause()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();

        for (var i = 0; i < 5; i++) await Ask(geocoder, lat: 32.0 + i);       // different cells: no cache, the failures are counted
        maptiler.Calls.ShouldBe(5);

        await Ask(geocoder, lat: 43.0);
        maptiler.Calls.ShouldBe(5);                                           // open: skipped

        rig.Time.Advance(TimeSpan.FromSeconds(59));
        await Ask(geocoder, lat: 44.0);
        maptiler.Calls.ShouldBe(5);                                           // still open

        rig.Time.Advance(TimeSpan.FromSeconds(2));
        maptiler.Returns(Place("maptiler"));
        (await Ask(geocoder, lat: 45.0)).Place!.Provider.ShouldBe("maptiler");   // the pause is over: one trial call, it succeeds
        maptiler.Calls.ShouldBe(6);

        await Ask(geocoder, lat: 46.0);
        maptiler.Calls.ShouldBe(7);                                           // closed again
    }

    [Fact]
    public async Task A_failed_trial_call_opens_the_breaker_for_another_pause()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        for (var i = 0; i < 5; i++) await Ask(geocoder, lat: 32.0 + i);
        rig.Time.Advance(TimeSpan.FromSeconds(61));
        await Ask(geocoder, lat: 40.0);          // the trial, fails
        maptiler.Calls.ShouldBe(6);
        await Ask(geocoder, lat: 41.0);
        maptiler.Calls.ShouldBe(6);              // open again
    }

    [Fact]
    public async Task A_success_in_between_resets_the_count()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler();
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        for (var i = 0; i < 4; i++) { maptiler.Fails(); await Ask(geocoder, lat: 32.0 + i); }
        maptiler.Returns(Place("maptiler")); await Ask(geocoder, lat: 40.0);
        maptiler.Fails();
        for (var i = 0; i < 4; i++) await Ask(geocoder, lat: 50.0 + i);
        maptiler.Calls.ShouldBe(9);              // never 5 in a row, so never open
    }

    [Fact]
    public async Task The_breaker_settings_are_configurable()
    {
        var rig = Rig();
        rig.Options.Breaker.Failures = 2;
        rig.Options.Breaker.OpenSeconds = 10;
        var maptiler = rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        await Ask(geocoder, lat: 1); await Ask(geocoder, lat: 2); await Ask(geocoder, lat: 3);
        maptiler.Calls.ShouldBe(2);
        rig.Time.Advance(TimeSpan.FromSeconds(11));
        await Ask(geocoder, lat: 4);
        maptiler.Calls.ShouldBe(3);
    }

    // ------------------------------------------------------------------------------------------------------------------------------ timeout and deadline

    [Fact]
    public async Task A_provider_that_does_not_answer_in_its_timeout_is_a_failure_and_the_chain_goes_on()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Hangs());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await rig.WithTime(Ask(rig.Build()), TimeSpan.FromSeconds(1));
        result.Place!.Provider.ShouldBe("nominatim-us");
        maptiler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_deadline_stops_the_chain()
    {
        var rig = Rig();
        rig.Options.DeadlineSeconds = 8;
        rig.Options.Providers["maptiler"] = new GeocodingProviderOptions { Type = "MapTiler", TimeoutSeconds = 4 };
        rig.Options.Providers["nominatim-us"] = new GeocodingProviderOptions { Type = "Nominatim", TimeoutSeconds = 60 };
        var maptiler = rig.MapTiler(p => p.Hangs());
        var nominatim = rig.Nominatim(p => p.Hangs());
        var openweather = rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality)));
        var result = await rig.WithTime(Ask(rig.Build()), TimeSpan.FromSeconds(1));
        result.Status.ShouldBe(GeoResultStatus.Failed);        // MapTiler timed out at 4 s, Nominatim was cut at 8 s, OpenWeather was never asked
        maptiler.Calls.ShouldBe(1);
        nominatim.Calls.ShouldBe(1);
        openweather.Calls.ShouldBe(0);
        rig.Time.GetUtcNow().ShouldBeLessThan(new DateTimeOffset(2026, 12, 18, 12, 0, 20, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_provider_cut_short_by_the_deadline_does_not_count_as_a_failure_of_its_breaker()
    {
        var rig = Rig();
        rig.Options.Breaker.Failures = 1;
        rig.Options.Providers["maptiler"] = new GeocodingProviderOptions { Type = "MapTiler", TimeoutSeconds = 60 };
        var maptiler = rig.MapTiler(p => p.Hangs());
        var geocoder = rig.Build();
        (await rig.WithTime(Ask(geocoder), TimeSpan.FromSeconds(1))).Status.ShouldBe(GeoResultStatus.Failed);
        maptiler.Returns(Place("maptiler"));
        (await Ask(geocoder, lat: 40)).Place!.Provider.ShouldBe("maptiler");   // with Failures = 1 a counted failure would have opened it
    }

    // ------------------------------------------------------------------------------------------------------------------------------ the rate limiter

    [Fact]
    public async Task A_provider_without_a_permit_within_the_queue_time_is_skipped()
    {
        var rig = Rig();
        rig.Options.Providers["maptiler"] = new GeocodingProviderOptions { Type = "MapTiler", RatePerSecond = 0.5, QueueSeconds = 1 };
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        (await Ask(geocoder, lat: 1)).Place!.Provider.ShouldBe("maptiler");        // the one permit of the bucket
        (await Ask(geocoder, lat: 2)).Place!.Provider.ShouldBe("nominatim-us");    // the next would wait 2 s, the queue allows 1 s
        maptiler.Calls.ShouldBe(1);
        nominatim.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_call_waits_for_its_permit_within_the_queue_time()
    {
        var rig = Rig();
        rig.Options.Providers["maptiler"] = new GeocodingProviderOptions { Type = "MapTiler", RatePerSecond = 2, QueueSeconds = 1 };
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await Ask(geocoder, lat: 1);
        await Ask(geocoder, lat: 2);          // the bucket holds 2 permits
        var third = await rig.WithTime(Ask(geocoder, lat: 3), TimeSpan.FromMilliseconds(100));     // waits about 0.5 s on the fake clock
        third.Place!.Provider.ShouldBe("maptiler");
        maptiler.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task The_token_bucket_refills_with_time()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var bucket = new TokenBucket(1, time);
        (await bucket.TryAcquireAsync(TimeSpan.Zero, Ct)).ShouldBeTrue();
        (await bucket.TryAcquireAsync(TimeSpan.FromMilliseconds(500), Ct)).ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        (await bucket.TryAcquireAsync(TimeSpan.Zero, Ct)).ShouldBeTrue();
        (await new TokenBucket(0, time).TryAcquireAsync(TimeSpan.Zero, Ct)).ShouldBeTrue();      // 0 = no limit
    }

    // ------------------------------------------------------------------------------------------------------------------------------ bulk (spec 10)

    [Fact]
    public async Task Bulk_uses_the_Bulk_chain_and_only_providers_that_allow_bulk()
    {
        var rig = Rig();
        rig.Options.Chains.Bulk = new() { "maptiler", "openweather" };
        rig.MapTiler(p => p.Fails());
        var openweather = rig.OpenWeather(p => p.Returns(Place("openweather", GeoPrecision.Locality)));       // OpenWeather has AllowsBulk false
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var result = await Ask(rig.Build(), usage: GeoUsage.Bulk);
        result.Status.ShouldBe(GeoResultStatus.Failed);
        openweather.Calls.ShouldBe(0);
        nominatim.Calls.ShouldBe(0);          // not in the Bulk chain
    }

    [Fact]
    public async Task The_daily_MapTiler_budget_of_a_bulk_job_sends_US_points_to_Nominatim_and_leaves_the_rest_for_tomorrow()
    {
        var rig = Rig();
        rig.Options.Bulk.MaxRequestsPerDay = 3;
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();

        for (var i = 0; i < 3; i++) (await Ask(geocoder, lat: 10 + i, usage: GeoUsage.Bulk)).Place!.Provider.ShouldBe("maptiler");
        maptiler.Calls.ShouldBe(3);

        var overBudget = await Ask(geocoder, lat: 20, usage: GeoUsage.Bulk);
        overBudget.Place!.Provider.ShouldBe("nominatim-us");               // a US point: the fallback
        maptiler.Calls.ShouldBe(3);

        rig.Locator.Result = CoverageResult.Outside;                       // a point outside the USA: nothing left to ask today
        var left = await Ask(geocoder, lat: 21, usage: GeoUsage.Bulk);
        left.Status.ShouldBe(GeoResultStatus.Failed);
        left.BudgetExhausted.ShouldBeTrue();

        // interactive calls are not limited by the bulk budget
        (await Ask(geocoder, lat: 22)).Place!.Provider.ShouldBe("maptiler");

        rig.Time.Advance(TimeSpan.FromDays(1));                            // the next UTC day
        (await Ask(geocoder, lat: 23, usage: GeoUsage.Bulk)).Place!.Provider.ShouldBe("maptiler");
    }

    // ------------------------------------------------------------------------------------------------------------------------------ logging

    [Fact]
    public async Task Every_step_is_logged_at_debug_level_with_provider_outcome_and_milliseconds()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails(GeoFailure.Timeout));
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        await Ask(rig.BuildLogging());
        var text = rig.Logs.All();
        text.ShouldContain("Debug");
        text.ShouldContain("maptiler");
        text.ShouldContain("Failed");
        text.ShouldContain("Timeout");
        text.ShouldContain("nominatim-us");
        text.ShouldContain("Found");
        text.ShouldContain("Milliseconds");
    }

    // the whole path with the real adapters: a key must not appear in any line, whatever fails and whatever the exception says
    [Fact]
    public async Task No_key_and_no_key_parameter_ever_appears_in_any_log_line()
    {
        const string mapTilerKey = "MT-KEY-should-never-be-logged";
        const string weatherKey = "OW-KEY-should-never-be-logged";
        var rig = new GeocoderRig().SpecChains();
        rig.RealLocator = CoverageLocator.LoadEmbedded();
        var leaking = new HttpRequestException($"The SSL connection could not be established (https://api.maptiler.com/geocoding/1,2.json?key={mapTilerKey}) and https://api.openweathermap.org/geo/1.0/reverse?appid={weatherKey}");
        var failing = FakeHandler.Throwing(leaking);
        var bad = FakeHandler.Json("<html>key=" + mapTilerKey + "</html>");
        var maptiler = new MapTilerProvider("maptiler", new GeoProviderInfo { Type = "MapTiler", Reverse = true, Search = true, Autocomplete = true }, "https://api.maptiler.com", mapTilerKey, failing.Client(), rig.Logs.CreateLogger<MapTilerProvider>());
        var openweather = new OpenWeatherProvider("openweather", new GeoProviderInfo { Type = "OpenWeather", Reverse = true, MaxPrecision = GeoPrecision.Locality }, "https://api.openweathermap.org", weatherKey, bad.Client(), rig.Logs.CreateLogger<OpenWeatherProvider>());
        var nominatim = new NominatimProvider("nominatim-us", new GeoProviderInfo { Type = "Nominatim", Reverse = true, Search = true, Countries = new[] { "US" } }, "http://192.168.10.93", failing.Client(), rig.Logs.CreateLogger<NominatimProvider>());
        var throwing = new FakeProvider("thrower", new GeoProviderInfo { Type = "MapTiler", Reverse = true }) { OnReverse = (_, _) => throw new InvalidOperationException("boom key=" + mapTilerKey) };
        rig.Options.Chains.Reverse = new() { "thrower", "maptiler", "nominatim-us", "openweather" };
        rig.Options.Chains.Search = new() { "maptiler", "nominatim-us" };
        var geocoder = new Geocoder(new IGeocodingProvider[] { throwing, maptiler, nominatim, openweather }, rig.Options, rig.RealLocator, rig.Store, rig.Time, rig.Logs.CreateLogger<Geocoder>());

        await geocoder.ReverseAsync(Reverse(Dallas.Lat, Dallas.Lon), Ct);
        await geocoder.SearchAsync(new GeoSearchRequest { Query = "Dallas" }, Ct);
        await geocoder.SearchAsync(new GeoSearchRequest { Query = "Dall", Mode = GeoSearchMode.Autocomplete }, Ct);

        rig.Logs.Lines.Count.ShouldBeGreaterThan(5);
        var all = rig.Logs.All();
        all.ShouldNotContain(mapTilerKey);
        all.ShouldNotContain(weatherKey);
        all.ShouldNotContain("key=");
        all.ShouldNotContain("appid=");
        all.ShouldNotContain("https://api.");
        all.ShouldNotContain("http://192");
    }
}
