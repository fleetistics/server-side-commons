using System.Net;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Shouldly;
using static exs.Geocoding.Tests.TestToken;
using Xunit;

namespace exs.Geocoding.Tests;

public class NominatimProviderTests
{
    private static GeoProviderInfo Info => new() { Type = "Nominatim", Reverse = true, Search = true, Structured = true, Countries = new[] { "US" }, MayStore = true, AllowsBulk = true, Attribution = "© OpenStreetMap contributors" };

    private static NominatimProvider Create(FakeHandler handler) => new("nominatim-us", Info, "http://192.168.10.93", handler.Client(), NullLogger<NominatimProvider>.Instance);

    private static GeoReverseRequest Reverse(double lat = 32.7762, double lon = -96.7968, string language = "en") => new() { Latitude = lat, Longitude = lon, Language = language };

    [Fact]
    public async Task Reverse_US_house_maps_to_the_expected_place()
    {
        var answer = await Create(FakeHandler.Fixture("nominatim/reverse-us-house.synthetic.json")).ReverseAsync(Reverse(), Ct);
        answer.Outcome.ShouldBe(GeoOutcome.Found);
        var place = answer.Places.Single();
        place.Latitude.ShouldBe(32.7762);
        place.Longitude.ShouldBe(-96.7968);
        place.Precision.ShouldBe(GeoPrecision.House);
        place.Address.HouseNumber.ShouldBe("1500");
        place.Address.Street.ShouldBe("Marilla Street");
        place.Address.District.ShouldBe("Downtown Dallas");
        place.Address.Locality.ShouldBe("Dallas");
        place.Address.County.ShouldBe("Dallas County");
        place.Address.State.ShouldBe("Texas");
        place.Address.StateCode.ShouldBe("US-TX");
        place.Address.PostalCode.ShouldBe("75201");
        place.Address.Country.ShouldBe("United States");
        place.Address.CountryCode.ShouldBe("US");
        place.Address.Label.ShouldBe("1500 Marilla Street, Dallas, TX 75201");
        place.Bounds.ShouldBe(new GeoBounds(-96.7975, 32.7757, -96.7960, 32.7767));
        place.Provider.ShouldBe("nominatim-us");
        place.Attribution.ShouldBe("© OpenStreetMap contributors");
    }

    [Fact]
    public async Task Reverse_US_rural_road_is_a_street_without_a_locality()
    {
        var place = (await Create(FakeHandler.Fixture("nominatim/reverse-us-rural-road.synthetic.json")).ReverseAsync(Reverse(33.512345, -97.123456), Ct)).Places.Single();
        place.Precision.ShouldBe(GeoPrecision.Street);
        place.Address.Street.ShouldBe("Farm to Market Road 51");
        place.Address.Locality.ShouldBeNull();
        place.Address.HouseNumber.ShouldBeNull();
        place.Address.Label.ShouldBe("Farm to Market Road 51, TX 76240");
        place.Longitude.ShouldBe(-97.123456);
    }

    [Fact]
    public async Task Reverse_Canadian_address_keeps_the_providers_own_label()
    {
        var place = (await Create(FakeHandler.Fixture("nominatim/reverse-ca-house.synthetic.json")).ReverseAsync(Reverse(43.65246, -79.38354), Ct)).Places.Single();
        place.Precision.ShouldBe(GeoPrecision.House);
        place.Address.CountryCode.ShouldBe("CA");
        place.Address.StateCode.ShouldBe("CA-ON");
        place.Address.PostalCode.ShouldBe("M5H 2N2");
        place.Address.Label.ShouldBe("100, Queen Street West, Financial District, Old Toronto, Toronto, Ontario, M5H 2N2, Canada");
    }

    [Fact]
    public async Task Reverse_at_sea_is_NotFound_not_Failed()
    {
        var answer = await Create(FakeHandler.Fixture("nominatim/reverse-sea.synthetic.json")).ReverseAsync(Reverse(25, -90), Ct);
        answer.Outcome.ShouldBe(GeoOutcome.NotFound);
        answer.Places.ShouldBeEmpty();
    }

    [Fact]
    public async Task Reverse_in_Ukrainian_gives_the_Ukrainian_names_where_they_exist()
    {
        var handler = FakeHandler.Fixture("nominatim/reverse-uk-with-name.synthetic.json");
        var place = (await Create(handler).ReverseAsync(Reverse(50.44732, 30.52228, "uk"), Ct)).Places.Single();
        HttpUtility.ParseQueryString(handler.Last.Query)["accept-language"].ShouldBe("uk");
        place.Address.Street.ShouldBe("Хрещатик");
        place.Address.Locality.ShouldBe("Київ");
        place.Address.Country.ShouldBe("Україна");
        place.Address.CountryCode.ShouldBe("UA");
        place.Address.Label.ShouldBe("22, Хрещатик, Печерський район, Київ, 01001, Україна");
    }

    [Fact]
    public async Task Reverse_in_Ukrainian_keeps_the_original_street_when_it_has_no_Ukrainian_name()
    {
        var place = (await Create(FakeHandler.Fixture("nominatim/reverse-uk-without-name.synthetic.json")).ReverseAsync(Reverse(40.74844, -73.98566, "uk"), Ct)).Places.Single();
        place.Address.Street.ShouldBe("5th Avenue");
        place.Address.Locality.ShouldBe("Нью-Йорк");
        place.Address.Label.ShouldBe("350 5th Avenue, Нью-Йорк, NY 10118");
    }

    [Fact]
    public async Task Reverse_request_has_the_documented_parameters()
    {
        var handler = FakeHandler.Fixture("nominatim/reverse-us-house.synthetic.json");
        await Create(handler).ReverseAsync(Reverse(), Ct);
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        handler.Last.AbsolutePath.ShouldBe("/reverse");
        query["format"].ShouldBe("jsonv2");
        query["addressdetails"].ShouldBe("1");
        query["layer"].ShouldBe("address");
        query["zoom"].ShouldBe("18");
        query["lat"].ShouldBe("32.7762");
        query["lon"].ShouldBe("-96.7968");
    }

    [Fact]
    public async Task Search_city_gives_localities_with_bounds_best_first()
    {
        var answer = await Create(FakeHandler.Fixture("nominatim/search-city.synthetic.json")).SearchAsync(new GeoSearchRequest { Query = "Dallas" }, Ct);
        answer.Outcome.ShouldBe(GeoOutcome.Found);
        answer.Places.Count.ShouldBe(2);
        var dallas = answer.Places[0];
        dallas.Precision.ShouldBe(GeoPrecision.Locality);
        dallas.Address.Locality.ShouldBe("Dallas");
        dallas.Address.Label.ShouldBe("Dallas, TX");
        dallas.Bounds.ShouldBe(new GeoBounds(-96.9993, 32.6171, -96.4637, 33.0239));
        dallas.Name.ShouldBeNull();
        answer.Places[1].Address.StateCode.ShouldBe("US-PA");
    }

    [Fact]
    public async Task Search_with_nothing_found_is_NotFound()
    {
        (await Create(FakeHandler.Fixture("nominatim/search-nothing.synthetic.json")).SearchAsync(new GeoSearchRequest { Query = "zzzzqqq" }, Ct)).Outcome.ShouldBe(GeoOutcome.NotFound);
    }

    // M1: Nominatim sends "lon"; MF5 read "lng" and every search result had longitude 0
    [Fact]
    public async Task M1_longitude_is_read_from_lon()
    {
        var answer = await Create(FakeHandler.Fixture("nominatim/search-us-house.synthetic.json")).SearchAsync(new GeoSearchRequest { Query = "1500 Marilla Street Dallas" }, Ct);
        answer.Places.Single().Longitude.ShouldBe(-96.7968);
        answer.Places.Single().Latitude.ShouldBe(32.7762);
    }

    // M2: country, postcode and state are in "address" (MF5 read them from the top level and they were always empty)
    [Fact]
    public async Task M2_country_state_postcode_and_country_code_come_from_the_address_object()
    {
        var place = (await Create(FakeHandler.Fixture("nominatim/search-us-house.synthetic.json")).SearchAsync(new GeoSearchRequest { Query = "x" }, Ct)).Places.Single();
        place.Address.Country.ShouldBe("United States");
        place.Address.CountryCode.ShouldBe("US");
        place.Address.State.ShouldBe("Texas");
        place.Address.PostalCode.ShouldBe("75201");
        place.Address.Locality.ShouldBe("Dallas");
    }

    // M3: query values are URL-encoded (MF5: an address with & or # broke the request or silently lost parts)
    [Theory]
    [InlineData("Smith & Sons, 5th Ave #12")]
    [InlineData("Straße der Pariser Kommune 5+7")]
    [InlineData("вулиця Хрещатик 22, Київ")]
    [InlineData("100% 50/50 ?x=1&y=2")]
    public async Task M3_a_query_with_special_characters_round_trips(string text)
    {
        var handler = FakeHandler.Fixture("nominatim/search-nothing.synthetic.json");
        await Create(handler).SearchAsync(new GeoSearchRequest { Query = text }, Ct);
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        query["q"].ShouldBe(text);
        query.AllKeys.ShouldNotContain("x");
        query.AllKeys.ShouldNotContain("y");
        handler.Last.Fragment.ShouldBeEmpty();
    }

    [Fact]
    public async Task M3_structured_values_are_encoded_too_and_never_mixed_with_q()
    {
        var handler = FakeHandler.Fixture("nominatim/search-nothing.synthetic.json");
        await Create(handler).SearchAsync(new GeoSearchRequest { Street = "5th Ave & Main #2", City = "Dallas", State = "TX", PostalCode = "75201", Country = "US" }, Ct);
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        query["street"].ShouldBe("5th Ave & Main #2");
        query["postalcode"].ShouldBe("75201");
        query["city"].ShouldBe("Dallas");
        query["state"].ShouldBe("TX");
        query["country"].ShouldBe("US");
        query["q"].ShouldBeNull();
    }

    [Fact]
    public async Task Search_passes_countries_a_viewbox_as_a_bias_and_the_limit()
    {
        var handler = FakeHandler.Fixture("nominatim/search-nothing.synthetic.json");
        await Create(handler).SearchAsync(new GeoSearchRequest { Query = "Dallas", Countries = new[] { "US", "CA" }, Bounds = new GeoBounds(-97.1, 32.6, -96.5, 33.0), Limit = 3, Language = "uk" }, Ct);
        var query = HttpUtility.ParseQueryString(handler.Last.Query);
        query["countrycodes"].ShouldBe("us,ca");
        query["viewbox"].ShouldBe("-97.1,33,-96.5,32.6");
        query["bounded"].ShouldBe("0");
        query["limit"].ShouldBe("3");
        query["accept-language"].ShouldBe("uk");
        query["format"].ShouldBe("jsonv2");
    }

    // M4: no status check (a 429 or 500 body was parsed as an answer), no timeout
    [Theory]
    [InlineData(429, "{\"error\":\"too many requests\"}", GeoFailure.RateLimited)]
    [InlineData(500, "{\"error\":{\"code\":500,\"message\":\"Internal Server Error\"}}", GeoFailure.HttpError)]
    [InlineData(503, "<html><body>Service unavailable</body></html>", GeoFailure.HttpError)]
    [InlineData(200, "<html><body>Welcome to nginx!</body></html>", GeoFailure.BadAnswer)]
    [InlineData(200, "", GeoFailure.BadAnswer)]
    [InlineData(200, "{\"lat\":\"north\",\"lon\":\"-96.8\",\"address\":{}}", GeoFailure.BadAnswer)]
    public async Task M4_an_error_status_or_a_body_that_is_not_an_answer_is_Failed(int status, string body, GeoFailure expected)
    {
        var provider = Create(FakeHandler.Json(body, (HttpStatusCode)status));
        var reverse = await provider.ReverseAsync(Reverse(), Ct);
        reverse.Outcome.ShouldBe(GeoOutcome.Failed);
        reverse.Failure.ShouldBe(expected);
        (await provider.SearchAsync(new GeoSearchRequest { Query = "x" }, Ct)).Outcome.ShouldBe(GeoOutcome.Failed);
    }

    [Fact]
    public async Task M4_a_network_error_is_Failed_and_a_client_timeout_is_Timeout()
    {
        (await Create(FakeHandler.Throwing(new HttpRequestException("No such host is known"))).ReverseAsync(Reverse(), Ct)).Failure.ShouldBe(GeoFailure.HttpError);
        (await Create(FakeHandler.Throwing(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"))).ReverseAsync(Reverse(), Ct)).Failure.ShouldBe(GeoFailure.Timeout);
    }

    [Fact]
    public async Task Cancellation_by_the_caller_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => Create(FakeHandler.Fixture("nominatim/reverse-us-house.synthetic.json")).ReverseAsync(Reverse(), cts.Token));
    }

    // M4: no User-Agent. The adapter sets none itself: the named HttpClient of AddGeocoding carries Providers:<name>:UserAgent (tested with the DI registration).
    [Fact]
    public async Task The_User_Agent_of_the_client_is_sent()
    {
        string? seen = null;
        var handler = new FakeHandler(r => { seen = r.Headers.UserAgent.ToString(); return FakeHandler.Reply(Fixtures.Load("nominatim/reverse-sea.synthetic.json")); });
        using var client = handler.Client();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("fleetistics-new-gen");
        var provider = new NominatimProvider("n", Info, "http://x", client, NullLogger<NominatimProvider>.Instance);
        (await provider.ReverseAsync(Reverse(), Ct)).Outcome.ShouldBe(GeoOutcome.NotFound);
        seen.ShouldBe("fleetistics-new-gen");
    }
}
