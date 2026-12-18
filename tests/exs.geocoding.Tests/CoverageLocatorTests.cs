using Shouldly;
using Xunit;

namespace exs.Geocoding.Tests;

public class CoverageLocatorTests
{
    private static readonly CoverageLocator Locator = CoverageLocator.LoadEmbedded();

    private static CoverageResult At(double latitude, double longitude) => Locator.Locate(latitude, longitude);

    [Theory]
    [InlineData("Dallas", 32.7767, -96.7970)]
    [InlineData("Chicago", 41.8781, -87.6298)]
    [InlineData("Anchorage", 61.2181, -149.9003)]
    [InlineData("Honolulu", 21.3069, -157.8583)]
    [InlineData("Denver", 39.7392, -104.9903)]
    [InlineData("New York", 40.7128, -74.0060)]
    public void Cities_of_the_USA_are_Inside(string city, double latitude, double longitude)
    {
        var result = At(latitude, longitude);
        result.Kind.ShouldBe(CoverageKind.Inside, city);
        result.CountryCode.ShouldBe("US");
    }

    [Theory]
    [InlineData("Miami Beach, Lincoln Road, 200 m from the ocean", 25.7907, -80.1300)]
    [InlineData("Miami Beach, Ocean Drive", 25.7826, -80.1297)]
    [InlineData("Seattle, waterfront (Pike Place)", 47.6097, -122.3425)]
    [InlineData("San Francisco, Embarcadero at Market", 37.7937, -122.3965)]
    [InlineData("Galveston seawall", 29.2995, -94.7875)]
    [InlineData("Boston, Long Wharf", 42.3600, -71.0505)]
    public void The_coast_is_not_a_border(string place, double latitude, double longitude)
    {
        At(latitude, longitude).Kind.ShouldBe(CoverageKind.Inside, place);
    }

    [Theory]
    [InlineData("Detroit riverside at the Ambassador Bridge, about 300 m from Windsor", 42.3085, -83.0800)]
    [InlineData("Windsor, Ontario, the riverside at the Ambassador Bridge", 42.3035, -83.0800)]
    [InlineData("San Ysidro, 300 m from Tijuana", 32.5420, -117.0300)]
    [InlineData("Tijuana, across the line", 32.5395, -117.0290)]
    [InlineData("Alaska-Yukon border on the Alaska Highway", 62.6310, -141.0000)]
    [InlineData("Sweetgrass, Montana, border crossing", 48.9990, -111.9600)]
    [InlineData("El Paso, Rio Grande", 31.7570, -106.4900)]
    public void Points_near_a_land_border_are_in_the_band(string place, double latitude, double longitude)
    {
        var result = At(latitude, longitude);
        result.Kind.ShouldBe(CoverageKind.BorderBand, place);
        result.CountryCode.ShouldBe("US");
    }

    [Theory]
    [InlineData("Toronto", 43.6532, -79.3832)]
    [InlineData("Vancouver", 49.2827, -123.1207)]
    [InlineData("Monterrey", 25.6866, -100.3161)]
    [InlineData("London", 51.5074, -0.1278)]
    [InlineData("mid-Atlantic", 35.0, -40.0)]
    [InlineData("Gulf of Mexico", 25.0, -90.0)]
    [InlineData("the sea 1 km off Miami Beach", 25.79, -80.12)]
    [InlineData("Kyiv", 50.4501, 30.5234)]
    [InlineData("Tokyo", 35.6762, 139.6503)]
    public void Other_countries_and_the_sea_are_Outside(string place, double latitude, double longitude)
    {
        var result = At(latitude, longitude);
        result.Kind.ShouldBe(CoverageKind.Outside, place);
        result.CountryCode.ShouldBeNull();
    }

    [Fact]
    public void A_point_a_few_kilometres_from_the_border_is_Inside_on_the_US_side_and_Outside_on_the_other()
    {
        At(42.4500, -83.1500).Kind.ShouldBe(CoverageKind.Inside);   // Detroit, Palmer Park, about 12 km from the river
        At(42.2000, -82.9500).Kind.ShouldBe(CoverageKind.Outside);  // Ontario, about 15 km from the river
    }

    [Fact]
    public void A_zero_band_turns_the_band_off()
    {
        var locator = CoverageLocator.LoadEmbedded(borderBandMeters: 0);
        locator.Locate(42.3105, -83.0800).Kind.ShouldBe(CoverageKind.Inside);
    }

    [Fact]
    public void Invalid_points_are_Outside()
    {
        At(double.NaN, 0).Kind.ShouldBe(CoverageKind.Outside);
        At(95, 0).Kind.ShouldBe(CoverageKind.Outside);
    }

    [Fact]
    public void The_extract_knows_only_the_USA_in_version_1()
    {
        Locator.Countries.ShouldBe(new[] { "US" });
        Locator.BorderBandMeters.ShouldBe(1000);
    }

    [Fact]
    public void Locating_is_fast_enough_for_every_request()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 2000; i++) At(42.3085 + i * 1e-5, -83.0800);
        watch.Elapsed.TotalMilliseconds.ShouldBeLessThan(2000);
    }
}
