using Shouldly;
using Xunit;
using static exs.Geocoding.Tests.Places;
using static exs.Geocoding.Tests.TestToken;

namespace exs.Geocoding.Tests;

/// <summary>Spec 11 "Cache" (spec 6): memory 10 minutes for every answer, the durable store only for providers that may store, keys with the language.</summary>
public class GeocoderCacheTests
{
    private static GeocoderRig Rig()
    {
        var rig = new GeocoderRig().SpecChains();
        rig.Locator.Result = new CoverageResult(CoverageKind.Inside, "US");
        return rig;
    }

    private static Task<GeoReverseResult> Ask(Geocoder geocoder, double lat = 32.7767, double lon = -96.7970, string language = "en", GeoPrecision min = GeoPrecision.Street) =>
        geocoder.ReverseAsync(Reverse(lat, lon, language, min), Ct);

    // ------------------------------------------------------------------------------------------------------------------------------ memory

    [Fact]
    public async Task The_second_identical_request_is_answered_from_memory()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        var first = await Ask(geocoder);
        var second = await Ask(geocoder);
        maptiler.Calls.ShouldBe(1);
        first.FromCache.ShouldBeFalse();
        second.FromCache.ShouldBeTrue();
        second.Place!.Provider.ShouldBe("maptiler");
    }

    [Fact]
    public async Task A_point_a_few_metres_away_in_the_same_cell_gets_the_cached_address_a_point_in_another_cell_does_not()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await Ask(geocoder, 32.77671, -96.79701);
        await Ask(geocoder, 32.77674, -96.79704);          // about 4 m away: the same cell of 4 decimals
        maptiler.Calls.ShouldBe(1);
        await Ask(geocoder, 32.77691, -96.79701);          // 20 m north: another cell
        maptiler.Calls.ShouldBe(2);
    }

    [Fact]
    public void The_reverse_cell_rounds_to_the_grid()
    {
        GeocodeCacheKeys.ReverseCell(32.77671, -96.79701, 4).ShouldBe((327767, -967970));
        GeocodeCacheKeys.ReverseCell(32.77675, -96.79705, 4).ShouldBe((327768, -967971));     // away from zero
        GeocodeCacheKeys.ReverseCell(-33.86, 151.2, 2).ShouldBe((-3386, 15120));
    }

    [Fact]
    public async Task Memory_answers_expire_after_the_configured_minutes()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await Ask(geocoder);
        rig.Time.Advance(TimeSpan.FromMinutes(9));
        await Ask(geocoder);
        maptiler.Calls.ShouldBe(1);
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        await Ask(geocoder);
        maptiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task The_language_is_part_of_the_key()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await Ask(geocoder, language: "en");
        await Ask(geocoder, language: "uk");
        await Ask(geocoder, language: "uk-UA");        // the same key as "uk"
        await Ask(geocoder, language: "en-GB");        // the same key as "en"
        maptiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task The_language_is_part_of_the_key_of_the_durable_store()
    {
        var rig = Rig();
        rig.MapTiler();
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        await Ask(geocoder, language: "en");
        await Ask(geocoder, language: "uk");
        rig.Store.Writes.Count.ShouldBe(2);
        rig.Store.Writes.Any(w => w.EndsWith("|en")).ShouldBeTrue();
        rig.Store.Writes.Any(w => w.EndsWith("|uk")).ShouldBeTrue();
    }

    [Fact]
    public async Task A_coarse_cached_answer_does_not_serve_a_request_for_a_finer_one()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler", GeoPrecision.Locality)));
        var geocoder = rig.Build();
        await Ask(geocoder, min: GeoPrecision.Locality);
        await Ask(geocoder, min: GeoPrecision.Locality);
        maptiler.Calls.ShouldBe(1);
        await Ask(geocoder, min: GeoPrecision.Street);
        maptiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_Failed_answer_is_never_cached()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Fails());
        var geocoder = rig.Build();
        (await Ask(geocoder)).Status.ShouldBe(GeoResultStatus.Failed);
        (await Ask(geocoder)).Status.ShouldBe(GeoResultStatus.Failed);
        maptiler.Calls.ShouldBe(2);
        rig.Store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_NotFound_that_a_failure_may_have_hidden_is_not_cached()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Fails());
        rig.Nominatim();        // NotFound
        var geocoder = rig.Build();
        (await Ask(geocoder)).Status.ShouldBe(GeoResultStatus.NotFound);
        (await Ask(geocoder)).Status.ShouldBe(GeoResultStatus.NotFound);
        maptiler.Calls.ShouldBe(2);
        rig.Store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task NotFound_is_cached_in_memory()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler();
        var geocoder = rig.Build();
        (await Ask(geocoder)).Status.ShouldBe(GeoResultStatus.NotFound);
        (await Ask(geocoder)).FromCache.ShouldBeTrue();
        maptiler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_memory_cache_is_limited_in_size()
    {
        var rig = Rig();
        rig.Options.Cache.MemoryEntries = 10;
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        for (var i = 0; i < 30; i++) await Ask(geocoder, lat: 10 + i);
        maptiler.Calls.ShouldBe(30);
        await Ask(geocoder, lat: 39);          // a recent one is still there
        maptiler.Calls.ShouldBe(30);
        await Ask(geocoder, lat: 10);          // the oldest is gone
        maptiler.Calls.ShouldBe(31);
    }

    // ------------------------------------------------------------------------------------------------------------------------------ the durable store

    [Fact]
    public async Task A_provider_that_may_not_store_never_reaches_the_store()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler")));          // MayStore false
        rig.Nominatim();                                          // MayStore true, but it is not the one that answered
        var geocoder = rig.Build();
        await Ask(geocoder);
        rig.Store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_answer_of_a_provider_that_may_store_is_written_for_the_reverse_lifetime()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        await Ask(rig.Build());
        var entry = rig.Store.Entries.Single().Value;
        entry.Provider.ShouldBe("nominatim-us");
        entry.ExpiresUtc.ShouldBe(rig.Time.GetUtcNow().UtcDateTime.AddDays(90));
        entry.ResultJson.ShouldNotBeNull();
        GeocodeCacheJson.Read(entry.ResultJson!)!.Places.Single().Address.Street.ShouldBe("Marilla Street");
    }

    [Fact]
    public async Task NotFound_in_the_store_expires_sooner_than_an_answer()
    {
        var rig = Rig();
        rig.MapTiler();
        rig.Nominatim();           // MayStore true, NotFound, nothing failed: stored as "nothing here"
        await Ask(rig.Build());
        var entry = rig.Store.Entries.Single().Value;
        entry.ResultJson.ShouldBeNull();
        entry.ExpiresUtc.ShouldBe(rig.Time.GetUtcNow().UtcDateTime.AddHours(24));
        (entry.ExpiresUtc - entry.CreatedUtc).ShouldBeLessThan(TimeSpan.FromDays(2));
    }

    [Fact]
    public async Task A_stored_answer_is_used_without_calling_a_provider_and_ends_up_in_memory()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        await Ask(rig.Build());                       // fills the store

        var second = rig.Build();                     // a new geocoder (a restart) with the same store
        var again = await Ask(second);
        again.FromCache.ShouldBeTrue();
        again.Place!.Provider.ShouldBe("nominatim-us");
        maptiler.Calls.ShouldBe(1);
        nominatim.Calls.ShouldBe(1);
        var readsBefore = rig.Store.Reads.Count;
        await Ask(second);
        rig.Store.Reads.Count.ShouldBe(readsBefore);   // the third time memory answers
    }

    [Fact]
    public async Task An_expired_stored_entry_is_a_miss()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        await Ask(rig.Build());
        rig.Time.Advance(TimeSpan.FromDays(91));
        await Ask(rig.Build());
        nominatim.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_stored_result_of_an_older_version_is_a_miss()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        var nominatim = rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        await Ask(geocoder);
        var key = rig.Store.Entries.Keys.Single();
        var entry = rig.Store.Entries[key];
        rig.Store.Entries[key] = entry with { ResultJson = entry.ResultJson!.Replace("\"v\":1", "\"v\":0") };
        await Ask(rig.Build());
        nominatim.Calls.ShouldBe(2);
        GeocodeCacheJson.Read("{\"v\":2,\"places\":[]}").ShouldBeNull();
        GeocodeCacheJson.Read("not json").ShouldBeNull();
    }

    [Fact]
    public async Task A_store_that_throws_costs_a_cache_miss_never_an_answer()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Fails());
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        rig.Store.Throws = true;
        var result = await Ask(rig.BuildLogging());
        result.Place!.Provider.ShouldBe("nominatim-us");
        rig.Logs.All().ShouldContain("InvalidOperationException");
        rig.Logs.All().ShouldNotContain("store down");
    }

    [Fact]
    public async Task The_store_is_not_read_when_no_provider_may_store()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler")));
        rig.Nominatim(mayStore: false);
        await Ask(rig.Build());
        rig.Store.Reads.ShouldBeEmpty();
    }

    // ------------------------------------------------------------------------------------------------------------------------------ search

    private static GeoSearchRequest Search(string query, GeoSearchMode mode = GeoSearchMode.Full, string language = "en", params string[] countries) =>
        new() { Query = query, Mode = mode, Language = language, Countries = countries };

    [Fact]
    public async Task A_search_is_cached_in_memory_whatever_the_case_and_spacing_of_the_query()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await geocoder.SearchAsync(Search("Marilla  Street Dallas"), Ct);
        var again = await geocoder.SearchAsync(Search("  marilla street   DALLAS "), Ct);
        again.FromCache.ShouldBeTrue();
        maptiler.Calls.ShouldBe(1);
    }

    [Fact]
    public void The_search_key_is_a_hash_that_depends_on_what_matters_and_does_not_contain_the_query()
    {
        string key(GeoSearchRequest r, string language = "en", int limit = 5) => GeocodeCacheKeys.SearchKey(r, language, limit);
        var baseRequest = new GeoSearchRequest { Query = "1500 Marilla Street, Dallas" };
        var k = key(baseRequest);
        k.Length.ShouldBe(64);
        k.ShouldMatch("^[0-9a-f]{64}$");
        k.ShouldNotContain("marilla");
        key(baseRequest).ShouldBe(k);
        key(baseRequest, "uk").ShouldNotBe(k);
        key(baseRequest, limit: 3).ShouldNotBe(k);
        key(baseRequest with { Mode = GeoSearchMode.Autocomplete }).ShouldNotBe(k);
        key(baseRequest with { Countries = new[] { "us", "ca" } }).ShouldBe(key(baseRequest with { Countries = new[] { "CA", "US" } }));
        key(baseRequest with { Countries = new[] { "US" } }).ShouldNotBe(k);
        // Near and Bounds are rounded to 1 decimal
        key(baseRequest with { Near = new GeoPoint(32.78, -96.80) }).ShouldBe(key(baseRequest with { Near = new GeoPoint(32.76, -96.84) }));
        key(baseRequest with { Near = new GeoPoint(32.78, -96.80) }).ShouldNotBe(key(baseRequest with { Near = new GeoPoint(33.5, -96.80) }));
        key(baseRequest with { Bounds = new GeoBounds(-97.12, 32.61, -96.52, 33.04) }).ShouldBe(key(baseRequest with { Bounds = new GeoBounds(-97.14, 32.58, -96.49, 33.01) }));
        key(new GeoSearchRequest { Street = "Marilla", City = "Dallas", PostalCode = "75201" }).ShouldNotBe(key(new GeoSearchRequest { Street = "Marilla", City = "Dallas", PostalCode = "75202" }));
    }

    [Fact]
    public async Task The_language_of_a_search_is_part_of_its_key()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await geocoder.SearchAsync(Search("Kyiv", language: "en"), Ct);
        await geocoder.SearchAsync(Search("Kyiv", language: "uk"), Ct);
        maptiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Autocomplete_is_cached_in_memory_but_never_reaches_the_store()
    {
        var rig = Rig();
        rig.Options.Chains.Autocomplete = new() { "maptiler" };
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        rig.Nominatim();
        var geocoder = rig.Build();
        await geocoder.SearchAsync(Search("1500 mari", GeoSearchMode.Autocomplete), Ct);
        (await geocoder.SearchAsync(Search("1500 mari", GeoSearchMode.Autocomplete), Ct)).FromCache.ShouldBeTrue();
        maptiler.Calls.ShouldBe(1);
        rig.Store.Reads.ShouldBeEmpty();
        rig.Store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_full_search_and_an_autocomplete_of_the_same_text_do_not_share_an_answer()
    {
        var rig = Rig();
        var maptiler = rig.MapTiler(p => p.Returns(Place("maptiler")));
        var geocoder = rig.Build();
        await geocoder.SearchAsync(Search("dallas"), Ct);
        await geocoder.SearchAsync(Search("dallas", GeoSearchMode.Autocomplete), Ct);
        maptiler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_search_answered_by_a_provider_that_may_store_is_stored_for_the_search_lifetime_with_Limited()
    {
        var rig = Rig();
        rig.Options.Chains.Search = new() { "nominatim-us" };
        rig.Nominatim(p => p.Returns(Place("nominatim-us")));
        var geocoder = rig.Build();
        var result = await geocoder.SearchAsync(Search("Marilla Dallas"), Ct);
        result.Limited.ShouldBe(new[] { "US" });
        var entry = rig.Store.Entries.Single().Value;
        entry.ExpiresUtc.ShouldBe(rig.Time.GetUtcNow().UtcDateTime.AddDays(30));
        entry.ResultJson!.ShouldNotContain("Marilla Dallas");      // the query text is not stored
        rig.Store.Entries.Keys.Single().ShouldNotContain("arilla");

        var restarted = await rig.Build().SearchAsync(Search("Marilla Dallas"), Ct);
        restarted.FromCache.ShouldBeTrue();
        restarted.Limited.ShouldBe(new[] { "US" });
        restarted.Places.Single().Provider.ShouldBe("nominatim-us");
    }

    [Fact]
    public async Task A_search_answered_by_a_provider_that_may_not_store_does_not_reach_the_store()
    {
        var rig = Rig();
        rig.MapTiler(p => p.Returns(Place("maptiler")));
        rig.Nominatim();
        await rig.Build().SearchAsync(Search("Dallas"), Ct);
        rig.Store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_memory_store_is_the_default_durable_store_and_keeps_entries_by_key()
    {
        var store = new MemoryGeocodeCacheStore();
        var entry = new GeocodeCacheEntry("{}", "p", DateTime.UtcNow, DateTime.UtcNow.AddDays(1));
        await store.SetReverseAsync(1, 2, "en", entry, Ct);
        await store.SetSearchAsync("abc", "en", entry, Ct);
        (await store.GetReverseAsync(1, 2, "en", Ct)).ShouldBe(entry);
        (await store.GetReverseAsync(1, 2, "uk", Ct)).ShouldBeNull();
        (await store.GetSearchAsync("abc", Ct)).ShouldBe(entry);
        (await store.GetSearchAsync("abd", Ct)).ShouldBeNull();
    }

    [Fact]
    public void The_stored_form_round_trips_a_place_with_its_bounds_and_precision()
    {
        var place = Place("nominatim-us", GeoPrecision.Locality) with { Bounds = new GeoBounds(-97, 32, -96, 33), Name = "Dallas" };
        var read = GeocodeCacheJson.Read(GeocodeCacheJson.Write(new[] { place }, new[] { "US" }))!;
        read.V.ShouldBe(1);
        read.Limited.ShouldBe(new[] { "US" });
        var back = read.Places.Single();
        back.Precision.ShouldBe(GeoPrecision.Locality);
        back.Bounds.ShouldBe(new GeoBounds(-97, 32, -96, 33));
        back.Address.StateCode.ShouldBe("US-TX");
        back.Latitude.ShouldBe(place.Latitude);
        back.Name.ShouldBe("Dallas");
    }
}
