using System.IO.Compression;
using System.Text.Json;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.IO.Converters;

namespace exs.Geocoding;

public enum CoverageKind
{
    /// <summary>Inside a covered country and farther than the border band from its land borders.</summary>
    Inside,
    /// <summary>Within the band of a covered country's land border with another country, on either side.</summary>
    BorderBand,
    /// <summary>Anywhere else: another country, the sea.</summary>
    Outside,
}

/// <param name="Kind">See <see cref="CoverageKind"/>.</param>
/// <param name="CountryCode">The covered country (ISO alpha-2) for Inside and BorderBand; null for Outside.</param>
public readonly record struct CoverageResult(CoverageKind Kind, string? CountryCode)
{
    public static CoverageResult Outside { get; } = new(CoverageKind.Outside, null);
}

/// <summary>Is a point where our own Nominatim has data? Knows only the covered countries (spec 5.1).</summary>
public interface ICoverageLocator
{
    CoverageResult Locate(double latitude, double longitude);
}

/// <summary>
/// Locates a point against the extract <c>Data/coverage.geojson.gz</c> (the outlines and land-border lines of the covered countries, cut from Natural Earth by
/// <c>tools/coverage-extract</c>). Distances are in metres (a local projection around the point), never degrees. The band is measured to the land-border
/// lines, not to the outline: the coast is not a border (a point at sea is Outside). The data is generalised (Natural Earth 1:10m): at some places its border line is
/// a kilometre from the real one (Blaine WA, the Detroit River), so BorderBandMeters should be checked against sampled points (spec 11, manual) before it is trusted.
/// </summary>
public sealed class CoverageLocator : ICoverageLocator
{
    private const double EarthRadiusMeters = 6371008.8;
    private const int ChunkSegments = 64;

    private readonly Country[] mCountries;
    private readonly double mBandMeters;

    private CoverageLocator(Country[] countries, double bandMeters)
    {
        mCountries = countries;
        mBandMeters = bandMeters;
    }

    public double BorderBandMeters => mBandMeters;
    public IReadOnlyList<string> Countries => mCountries.Select(c => c.Code).ToList();

    /// <summary>The extract embedded in this assembly.</summary>
    public static CoverageLocator LoadEmbedded(double borderBandMeters = 2000)
    {
        var assembly = typeof(CoverageLocator).Assembly;
        using var stream = assembly.GetManifestResourceStream("exs.Geocoding.Data.coverage.geojson.gz")
            ?? throw new InvalidOperationException("The coverage extract is not embedded in exs.geocoding. Run tools/coverage-extract to create exs.geocoding/Data/coverage.geojson.gz.");
        return Load(stream, borderBandMeters);
    }

    /// <summary>From a gzipped GeoJSON stream of features with properties "code", "kind" ("outline" | "border") and, for borders, "neighbour".</summary>
    public static CoverageLocator Load(Stream gzippedGeoJson, double borderBandMeters = 2000)
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new GeoJsonConverterFactory());
        using var gzip = new GZipStream(gzippedGeoJson, CompressionMode.Decompress);
        var features = JsonSerializer.Deserialize<FeatureCollection>(gzip, options) ?? throw new InvalidDataException("The coverage extract is empty.");

        var countries = new List<Country>();
        foreach (var group in features.GroupBy(f => (string)f.Attributes["code"]))
        {
            var polygons = new List<IPreparedGeometry>();
            var outlineTree = new STRtree<IPreparedGeometry>();
            var borderSegments = new SegmentIndex();
            foreach (var feature in group)
            {
                var kind = (string)feature.Attributes["kind"];
                if (kind == "outline")
                {
                    for (var i = 0; i < feature.Geometry.NumGeometries; i++)
                    {
                        var polygon = (Polygon)feature.Geometry.GetGeometryN(i);
                        var prepared = PreparedGeometryFactory.Prepare(polygon);
                        polygons.Add(prepared);
                        outlineTree.Insert(polygon.EnvelopeInternal, prepared);
                    }
                }
                else if (kind == "border")
                {
                    for (var i = 0; i < feature.Geometry.NumGeometries; i++) borderSegments.Add((LineString)feature.Geometry.GetGeometryN(i));
                }
            }
            outlineTree.Build();
            borderSegments.Build();
            countries.Add(new Country(group.Key, outlineTree, borderSegments));
        }
        return new CoverageLocator(countries.ToArray(), borderBandMeters);
    }

    public CoverageResult Locate(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) || latitude is < -90 or > 90) return CoverageResult.Outside;
        longitude = ((longitude + 180) % 360 + 360) % 360 - 180;
        var point = new Coordinate(longitude, latitude);
        var geometryPoint = new Point(point);

        // the band first: on either side of a land border the outline cannot be trusted
        foreach (var country in mCountries)
            if (mBandMeters > 0 && country.Borders.Within(latitude, longitude, mBandMeters)) return new CoverageResult(CoverageKind.BorderBand, country.Code);

        foreach (var country in mCountries)
        {
            var found = false;
            foreach (var polygon in country.OutlineTree.Query(new Envelope(point)))
                if (polygon.Covers(geometryPoint)) { found = true; break; }
            if (found) return new CoverageResult(CoverageKind.Inside, country.Code);
        }

        return CoverageResult.Outside;
    }

    private sealed record Country(string Code, STRtree<IPreparedGeometry> OutlineTree, SegmentIndex Borders);

    /// <summary>Lines cut into chunks of a few dozen segments in an STRtree; distance to a point in metres by a local projection.</summary>
    private sealed class SegmentIndex
    {
        private readonly STRtree<Coordinate[]> mTree = new();
        private bool mAny;

        public void Add(LineString line)
        {
            var coordinates = line.Coordinates;
            for (var start = 0; start < coordinates.Length - 1; start += ChunkSegments)
            {
                var end = Math.Min(start + ChunkSegments, coordinates.Length - 1);
                var chunk = new Coordinate[end - start + 1];
                Array.Copy(coordinates, start, chunk, 0, chunk.Length);
                var envelope = new Envelope();
                foreach (var c in chunk) envelope.ExpandToInclude(c);
                mTree.Insert(envelope, chunk);
                mAny = true;
            }
        }

        public void Build() { if (mAny) mTree.Build(); }

        public bool Within(double latitude, double longitude, double meters)
        {
            if (!mAny) return false;
            var latitudeDegrees = meters / 111_320.0;
            var longitudeDegrees = meters / (111_320.0 * Math.Max(Math.Cos(latitude * Math.PI / 180), 0.01));
            var query = new Envelope(longitude - longitudeDegrees, longitude + longitudeDegrees, latitude - latitudeDegrees, latitude + latitudeDegrees);
            var cosine = Math.Cos(latitude * Math.PI / 180);
            foreach (var chunk in mTree.Query(query))
            {
                for (var i = 0; i < chunk.Length - 1; i++)
                    if (SegmentDistanceMeters(latitude, longitude, cosine, chunk[i], chunk[i + 1]) <= meters) return true;
            }
            return false;
        }

        // equirectangular projection around the point: exact enough for distances of a few kilometres
        private static double SegmentDistanceMeters(double latitude, double longitude, double cosine, Coordinate a, Coordinate b)
        {
            const double toRadians = Math.PI / 180;
            double ax = Wrap(a.X - longitude) * toRadians * cosine * EarthRadiusMeters, ay = (a.Y - latitude) * toRadians * EarthRadiusMeters;
            double bx = Wrap(b.X - longitude) * toRadians * cosine * EarthRadiusMeters, by = (b.Y - latitude) * toRadians * EarthRadiusMeters;
            double dx = bx - ax, dy = by - ay;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared == 0 ? 0 : Math.Clamp(-(ax * dx + ay * dy) / lengthSquared, 0, 1);
            double px = ax + t * dx, py = ay + t * dy;
            return Math.Sqrt(px * px + py * py);
        }

        private static double Wrap(double degrees) => degrees > 180 ? degrees - 360 : degrees < -180 ? degrees + 360 : degrees;
    }
}
