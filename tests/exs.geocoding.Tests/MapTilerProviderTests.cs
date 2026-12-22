using System.Net;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Shouldly;
using static exs.Geocoding.Tests.TestToken;
using Xunit;

namespace exs.Geocoding.Tests;

public class MapTilerProviderTests
{
    private const string Key = "TEST-KEY-do-not-log-0123456789";
    private static GeoProviderInfo Info => new() { Type = "MapTiler", Reverse = true, Search = true, Autocomplete = true, Attribution = "© MapTiler © OpenStreetMap contributors" };

    private static MapTilerProvider Create(FakeHandler handler) => new("maptiler", Info, "https://api.maptiler.com", Key, handler.Client(), NullLogger<MapTilerProvider>.Instance);

    private static GeoReverseRequest Reverse(double lat, double lon, string language = "en") => new() { Latitude = lat, Longitude = lon, Language = language };

    [Fact]
    public async Task Reverse_US_house_maps_to_the_expected_place()
    {
        var handler = FakeHandler.Fixture("maptiler/reverse-us-house.synthetic.json");
        var answer = await Create(handler).ReverseAsync(Reverse(32.7762, -96.7968), Ct);
        answer.Outcome.ShouldBe(GeoOutcome.Found);
        var place = answer.Places.Single();
        place.Precision.ShouldBe(GeoPrecision.House);
        place.Latitude.ShouldBe(32.7762);
        place.Longitude.ShouldBe(-96.7968);
        place.Address.HouseNumber.ShouldBe("1500");
        place.Address.Street.ShouldBe("Marilla Street");
        place.Address.Locality.ShouldBe("Dallas");
        place.Address.County.ShouldBe("Dallas County");
        place.Address.State.ShouldBe("Texas");
        place.Address.StateCode.ShouldBe("US-TX");
        place.Address.PostalCode.ShouldBe("75201");
        place.Address.Country.ShouldBe("United States");
        place.Address.CountryCode.ShouldBe("US");
        place.Address.Label.ShouldBe("1500 Marilla Street, Dallas, TX 75201");
        place.Bounds.ShouldBe(new GeoBounds(-96.7970, 32.7760, -96.7966, 32.7764));
        handler.Last.AbsolutePath.ShouldBe("/geocoding/-96.7968,32.7762.json");
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        query["key"].ShouldBe(Key);
        query["language"].ShouldBe("en");
        query["limit"].ShouldBe("1");
    }

    [Fact]
    public async Task Reverse_US_rural_road_is_a_street()
    {
        var place = (await Create(FakeHandler.Fixture("maptiler/reverse-us-rural-road.synthetic.json")).ReverseAsync(Reverse(33.512345, -97.123456), Ct)).Places.Single();
        place.Precision.ShouldBe(GeoPrecision.Street);
        place.Address.Street.ShouldBe("Farm to Market Road 51");
        place.Address.HouseNumber.ShouldBeNull();
        place.Address.PostalCode.ShouldBe("76240");
        place.Address.Locality.ShouldBeNull();
        place.Address.Label.ShouldBe("Farm to Market Road 51, TX 76240");
    }

    [Fact]
    public async Task Reverse_Canadian_address_uses_the_providers_label()
    {
        var place = (await Create(FakeHandler.Fixture("maptiler/reverse-ca-house.synthetic.json")).ReverseAsync(Reverse(43.65246, -79.38354), Ct)).Places.Single();
        place.Precision.ShouldBe(GeoPrecision.House);
        place.Address.CountryCode.ShouldBe("CA");
        place.Address.StateCode.ShouldBe("CA-ON");
        place.Address.District.ShouldBe("Financial District");
        place.Address.Locality.ShouldBe("Toronto");
        place.Address.Label.ShouldBe("100 Queen Street West, Toronto, Ontario M5H 2N2, Canada");
    }

    [Theory]
    [InlineData("maptiler/reverse-sea.synthetic.json")]
    [InlineData("maptiler/reverse-sea-marine.synthetic.json")]
    public async Task Reverse_at_sea_is_NotFound(string fixture)
    {
        var answer = await Create(FakeHandler.Fixture(fixture)).ReverseAsync(Reverse(25, -90), Ct);
        answer.Outcome.ShouldBe(GeoOutcome.NotFound);
        answer.Places.ShouldBeEmpty();
    }

    [Fact]
    public async Task Reverse_in_Ukrainian_gives_the_Ukrainian_names()
    {
        var handler = FakeHandler.Fixture("maptiler/reverse-uk-with-name.synthetic.json");
        var place = (await Create(handler).ReverseAsync(Reverse(50.44732, 30.52228, "uk"), Ct)).Places.Single();
        HttpUtility.ParseQueryString(handler.Last.Query)["language"].ShouldBe("uk");
        place.Address.Street.ShouldBe("Хрещатик");
        place.Address.Locality.ShouldBe("Київ");
        place.Address.CountryCode.ShouldBe("UA");
        place.Address.Label.ShouldBe("Хрещатик 22, Київ, 01001, Україна");
    }

    // MapTiler's own behaviour for a place without a name in the asked language is not documented: the real answer is a live capture still to be made (see the report)
    [Fact]
    public async Task Reverse_in_Ukrainian_keeps_the_original_street_name_when_the_answer_has_no_Ukrainian_one()
    {
        var place = (await Create(FakeHandler.Fixture("maptiler/reverse-uk-without-name.synthetic.json")).ReverseAsync(Reverse(40.74844, -73.98566, "uk"), Ct)).Places.Single();
        place.Address.Street.ShouldBe("5th Avenue");
        place.Address.Locality.ShouldBe("Нью-Йорк");
        place.Address.Label.ShouldBe("350 5th Avenue, Нью-Йорк, NY 10118");
    }

    [Fact]
    public async Task Search_city_is_best_first_by_relevance_and_has_bounds()
    {
        var answer = await Create(FakeHandler.Fixture("maptiler/search-city.synthetic.json")).SearchAsync(new GeoSearchRequest { Query = "dallas" }, Ct);
        answer.Places.Count.ShouldBe(2);
        var first = answer.Places[0];
        first.Address.State.ShouldBe("Texas");
        first.Precision.ShouldBe(GeoPrecision.Locality);
        first.Latitude.ShouldBe(32.7762719);
        first.Longitude.ShouldBe(-96.7968559);
        first.Bounds.ShouldBe(new GeoBounds(-96.9993, 32.6171, -96.4637, 33.0239));
        first.Address.Label.ShouldBe("Dallas, TX");
        answer.Places[1].Address.StateCode.ShouldBe("US-PA");
    }

    [Fact]
    public async Task Search_house_is_House_precision()
    {
        var place = (await Create(FakeHandler.Fixture("maptiler/search-us-house.synthetic.json")).SearchAsync(new GeoSearchRequest { Query = "1500 marilla dallas" }, Ct)).Places.Single();
        place.Precision.ShouldBe(GeoPrecision.House);
        place.Address.HouseNumber.ShouldBe("1500");
    }

    [Theory]
    [InlineData(GeoSearchMode.Full, "false")]
    [InlineData(GeoSearchMode.Autocomplete, "true")]
    public async Task Search_request_has_the_documented_parameters(GeoSearchMode mode, string autocomplete)
    {
        var handler = FakeHandler.Fixture("maptiler/search-us-house.synthetic.json");
        await Create(handler).SearchAsync(new GeoSearchRequest
        {
            Query = "1500 marilla", Mode = mode, Language = "uk", Limit = 4, Countries = new[] { "US", "CA" },
            Near = new GeoPoint(32.78, -96.80), Bounds = new GeoBounds(-97.1, 32.6, -96.5, 33.0),
        }, Ct);
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        handler.Last.AbsolutePath.ShouldBe("/geocoding/1500%20marilla.json");
        query["autocomplete"].ShouldBe(autocomplete);
        query["language"].ShouldBe("uk");
        query["limit"].ShouldBe("4");
        query["country"].ShouldBe("us,ca");
        query["proximity"].ShouldBe("-96.8,32.78");   // lon,lat
        query["bbox"].ShouldBe("-97.1,32.6,-96.5,33");
        query["key"].ShouldBe(Key);
    }

    // M3 for MapTiler: the query is a path segment, encoded
    [Fact]
    public async Task A_query_with_special_characters_round_trips_through_the_path()
    {
        var handler = FakeHandler.Fixture("maptiler/search-us-house.synthetic.json");
        const string text = "Smith & Sons / 5th Ave #12, Київ?";
        await Create(handler).SearchAsync(new GeoSearchRequest { Query = text }, Ct);
        var path = handler.Last.AbsolutePath;
        path.ShouldStartWith("/geocoding/");
        path.ShouldEndWith(".json");
        Uri.UnescapeDataString(path["/geocoding/".Length..^".json".Length]).ShouldBe(text);
        handler.Last.Fragment.ShouldBeEmpty();
    }

    // M5: nothing found is NotFound, never an empty (non-null) answer that stops the chain
    [Fact]
    public async Task M5_nothing_found_is_NotFound_with_no_places()
    {
        var provider = Create(FakeHandler.Json("{\"type\":\"FeatureCollection\",\"query\":[\"zzz\"],\"features\":[]}"));
        var search = await provider.SearchAsync(new GeoSearchRequest { Query = "zzz" }, Ct);
        search.Outcome.ShouldBe(GeoOutcome.NotFound);
        search.Places.ShouldBeEmpty();
        (await provider.ReverseAsync(Reverse(0, 0), Ct)).Outcome.ShouldBe(GeoOutcome.NotFound);
    }

    [Fact]
    public void M5_a_provider_answer_cannot_be_Found_without_a_place()
    {
        GeoProviderAnswer.Found(Array.Empty<GeoPlace>()).Outcome.ShouldBe(GeoOutcome.NotFound);
    }

    // M6: a structured search drops the postcode in MF5; coordinates go through float
    [Fact]
    public async Task M6_a_structured_search_keeps_the_postcode_and_coordinates_stay_double()
    {
        var handler = FakeHandler.Fixture("maptiler/search-us-house.synthetic.json");
        var answer = await Create(handler).SearchAsync(new GeoSearchRequest { Street = "1500 Marilla Street", City = "Dallas", State = "TX", PostalCode = "75201", Country = "US" }, Ct);
        var text = Uri.UnescapeDataString(handler.Last.AbsolutePath["/geocoding/".Length..^".json".Length]);
        text.ShouldContain("75201");
        text.ShouldContain("1500 Marilla Street");
        text.ShouldContain("Dallas");
        answer.Outcome.ShouldBe(GeoOutcome.Found);

        var tiny = await Create(FakeHandler.Json("{\"features\":[{\"id\":\"address.1\",\"text\":\"X\",\"place_type\":[\"address\"],\"address\":\"1\",\"center\":[-96.79685594,32.77627195],\"relevance\":1}]}"))
            .SearchAsync(new GeoSearchRequest { Query = "x" }, Ct);
        tiny.Places.Single().Latitude.ShouldBe(32.77627195);    // a float would give 32.776272
        tiny.Places.Single().Longitude.ShouldBe(-96.79685594);
    }

    [Fact]
    public async Task M6_coordinates_in_the_url_use_a_decimal_point_whatever_the_culture()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // A culture with a decimal comma, built from the invariant one: it works with and without ICU data (invariant globalization mode has no "uk-UA").
            var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            comma.NumberFormat.NumberDecimalSeparator = ",";
            System.Globalization.CultureInfo.CurrentCulture = comma;
            var handler = FakeHandler.Fixture("maptiler/reverse-sea.synthetic.json");
            await Create(handler).ReverseAsync(Reverse(50.4501, 30.5234), Ct);
            handler.Last.AbsolutePath.ShouldBe("/geocoding/30.5234,50.4501.json");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData(429, GeoFailure.RateLimited)]
    [InlineData(400, GeoFailure.Rejected)]
    [InlineData(401, GeoFailure.Unauthorized)]
    [InlineData(403, GeoFailure.Unauthorized)]
    [InlineData(404, GeoFailure.HttpError)]
    [InlineData(414, GeoFailure.Rejected)]
    [InlineData(500, GeoFailure.HttpError)]
    public async Task M4_error_statuses_are_Failed(int status, GeoFailure expected)
    {
        var answer = await Create(FakeHandler.Json("{\"message\":\"Invalid key\"}", (HttpStatusCode)status)).ReverseAsync(Reverse(1, 1), Ct);
        answer.Outcome.ShouldBe(GeoOutcome.Failed);
        answer.Failure.ShouldBe(expected);
    }

    [Fact]
    public async Task An_answer_without_a_features_array_is_BadAnswer()
    {
        (await Create(FakeHandler.Json("{\"message\":\"hello\"}")).ReverseAsync(Reverse(1, 1), Ct)).Failure.ShouldBe(GeoFailure.BadAnswer);
        (await Create(FakeHandler.Json("[]")).ReverseAsync(Reverse(1, 1), Ct)).Failure.ShouldBe(GeoFailure.BadAnswer);
    }

    [Fact]
    public async Task A_feature_without_a_position_is_BadAnswer_not_an_empty_place()
    {
        var answer = await Create(FakeHandler.Json("{\"features\":[{\"id\":\"address.1\",\"text\":\"X\",\"place_type\":[\"address\"]}]}")).SearchAsync(new GeoSearchRequest { Query = "x" }, Ct);
        answer.Outcome.ShouldBe(GeoOutcome.Failed);
        answer.Failure.ShouldBe(GeoFailure.BadAnswer);
    }
}

public class OpenWeatherProviderTests
{
    private const string Key = "OW-KEY-do-not-log-9876543210";
    private static GeoProviderInfo Info => new() { Type = "OpenWeather", Reverse = true, MaxPrecision = GeoPrecision.Locality, Attribution = "OpenWeather" };

    private static OpenWeatherProvider Create(FakeHandler handler) => new("openweather", Info, "https://api.openweathermap.org", Key, handler.Client(), NullLogger<OpenWeatherProvider>.Instance);

    private static GeoReverseRequest Reverse(string language = "en") => new() { Latitude = 32.78, Longitude = -96.8, Language = language };

    [Fact]
    public async Task A_city_is_a_Locality_place()
    {
        var handler = FakeHandler.Fixture("openweather/reverse-city.synthetic.json");
        var place = (await Create(handler).ReverseAsync(Reverse(), Ct)).Places.Single();
        place.Precision.ShouldBe(GeoPrecision.Locality);
        place.Address.Locality.ShouldBe("Dallas");
        place.Address.State.ShouldBe("Texas");
        place.Address.CountryCode.ShouldBe("US");
        place.Address.Street.ShouldBeNull();
        place.Address.Label.ShouldBe("Dallas, Texas");
        place.Latitude.ShouldBe(32.7762719);
        handler.Last.AbsolutePath.ShouldBe("/geo/1.0/reverse");
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        query["limit"].ShouldBe("1");
        query["appid"].ShouldBe(Key);
        query["lat"].ShouldBe("32.78");
    }

    [Fact]
    public async Task The_local_name_in_the_asked_language_is_used_when_there_is_one()
    {
        (await Create(FakeHandler.Fixture("openweather/reverse-uk-with-name.synthetic.json")).ReverseAsync(Reverse("uk"), Ct)).Places.Single().Address.Locality.ShouldBe("Київ");
        (await Create(FakeHandler.Fixture("openweather/reverse-city.synthetic.json")).ReverseAsync(Reverse("en"), Ct)).Places.Single().Address.Locality.ShouldBe("Dallas");
    }

    [Fact]
    public async Task Without_a_name_in_the_asked_language_the_plain_name_is_used()
    {
        (await Create(FakeHandler.Fixture("openweather/reverse-uk-without-name.synthetic.json")).ReverseAsync(Reverse("uk"), Ct)).Places.Single().Address.Locality.ShouldBe("Moab");
    }

    [Fact]
    public async Task At_sea_an_empty_array_is_NotFound()
    {
        (await Create(FakeHandler.Fixture("openweather/reverse-sea.synthetic.json")).ReverseAsync(Reverse(), Ct)).Outcome.ShouldBe(GeoOutcome.NotFound);
    }

    [Fact]
    public async Task An_error_object_is_Failed()
    {
        (await Create(FakeHandler.Fixture("openweather/error-401.synthetic.json")).ReverseAsync(Reverse(), Ct)).Outcome.ShouldBe(GeoOutcome.Failed);
        (await Create(FakeHandler.Json("{\"cod\":401}", HttpStatusCode.Unauthorized)).ReverseAsync(Reverse(), Ct)).Failure.ShouldBe(GeoFailure.Unauthorized);
        (await Create(FakeHandler.Json("{}", (HttpStatusCode)429)).ReverseAsync(Reverse(), Ct)).Failure.ShouldBe(GeoFailure.RateLimited);
    }

    [Fact]
    public async Task Search_is_not_supported()
    {
        var handler = FakeHandler.Fixture("openweather/reverse-city.synthetic.json");
        var answer = await Create(handler).SearchAsync(new GeoSearchRequest { Query = "Dallas" }, Ct);
        answer.Outcome.ShouldBe(GeoOutcome.Failed);
        answer.Failure.ShouldBe(GeoFailure.NotConfigured);
        handler.Requests.ShouldBeEmpty();
    }
}

public class ProviderLoggingTests
{
    // M6: the exception logged could carry the URL, and the URL carries the key
    [Fact]
    public async Task No_adapter_logs_a_key_or_a_url_even_when_the_network_error_names_them()
    {
        const string mapTilerKey = "MT-SECRET-KEY-abc123";
        const string weatherKey = "OW-SECRET-KEY-xyz789";
        var logs = new ListLoggerFactory();
        var leaking = new HttpRequestException($"Connection refused (https://api.maptiler.com/geocoding/1,2.json?key={mapTilerKey}&appid={weatherKey})");
        var mapTiler = new MapTilerProvider("maptiler", new GeoProviderInfo { Type = "MapTiler" }, "https://api.maptiler.com", mapTilerKey, FakeHandler.Throwing(leaking).Client(), logs.CreateLogger<MapTilerProvider>());
        var weather = new OpenWeatherProvider("openweather", new GeoProviderInfo { Type = "OpenWeather" }, "https://api.openweathermap.org", weatherKey, FakeHandler.Throwing(leaking).Client(), logs.CreateLogger<OpenWeatherProvider>());
        var nominatim = new NominatimProvider("n", new GeoProviderInfo { Type = "Nominatim" }, "http://192.168.10.93", FakeHandler.Throwing(leaking).Client(), logs.CreateLogger<NominatimProvider>());

        await mapTiler.ReverseAsync(new GeoReverseRequest { Latitude = 1, Longitude = 2 }, Ct);
        await mapTiler.SearchAsync(new GeoSearchRequest { Query = "x" }, Ct);
        await weather.ReverseAsync(new GeoReverseRequest { Latitude = 1, Longitude = 2 }, Ct);
        await nominatim.ReverseAsync(new GeoReverseRequest { Latitude = 1, Longitude = 2 }, Ct);

        logs.Lines.ShouldNotBeEmpty();
        foreach (var line in logs.Lines)
        {
            line.ShouldNotContain(mapTilerKey);
            line.ShouldNotContain(weatherKey);
            line.ShouldNotContain("key=");
            line.ShouldNotContain("appid=");
            line.ShouldNotContain("https://api.");
        }
    }
}
