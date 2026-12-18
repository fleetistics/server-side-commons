// Prep tool of the geocoding library (spec 5.1). Downloads Natural Earth admin-0 countries 1:10m (public domain) once, keeps the covered countries,
// computes their land-border lines (the parts of their outlines shared with neighbouring countries) and writes exs.geocoding/Data/coverage.geojson.gz.
//
//   dotnet run --project tools/coverage-extract -- [--countries US,CA] [--out <path>] [--cache <folder>] [--buffer-degrees 0.002] [--decimals 5]
//
// The 24 MB source goes to a cache folder outside the repository (default: %TEMP%/geocoding-coverage-ne) and is never committed.
// The territories (Puerto Rico, Guam, ...) are open point 3 of the spec and are not added: pass them in --countries when they are decided.

using System.IO.Compression;
using System.Text.Json;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Converters;

const string SourceUrl = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/ne_10m_admin_0_countries.geojson";

var countries = new List<string> { "US" };
var cache = Path.Combine(Path.GetTempPath(), "geocoding-coverage-ne");
var bufferDegrees = 0.002;
var decimals = 5;
string? output = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--countries": countries = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c => c.ToUpperInvariant()).ToList(); break;
        case "--out": output = args[++i]; break;
        case "--cache": cache = args[++i]; break;
        case "--buffer-degrees": bufferDegrees = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--decimals": decimals = int.Parse(args[++i]); break;
        default: Console.Error.WriteLine($"Unknown argument {args[i]}"); return 2;
    }
}
output ??= Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "exs.geocoding", "Data", "coverage.geojson.gz"));

Directory.CreateDirectory(cache);
var source = Path.Combine(cache, "ne_10m_admin_0_countries.geojson");
if (!File.Exists(source))
{
    Console.WriteLine($"Downloading {SourceUrl}");
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    using var response = await http.GetAsync(SourceUrl, HttpCompletionOption.ResponseHeadersRead);
    response.EnsureSuccessStatusCode();
    await using var file = File.Create(source + ".part");
    await response.Content.CopyToAsync(file);
    file.Close();
    File.Move(source + ".part", source);
}
Console.WriteLine($"Source: {source} ({new FileInfo(source).Length / 1024 / 1024.0:F1} MB)");

var jsonOptions = new JsonSerializerOptions();
jsonOptions.Converters.Add(new GeoJsonConverterFactory());
FeatureCollection all;
await using (var stream = File.OpenRead(source)) all = JsonSerializer.Deserialize<FeatureCollection>(stream, jsonOptions)!;

string codeOf(IFeature f)
{
    foreach (var key in new[] { "ISO_A2_EH", "ISO_A2" })
        if (f.Attributes.Exists(key) && f.Attributes[key] is string s && s.Length == 2 && s != "-9") return s.ToUpperInvariant();
    return "";
}
var byCode = all.Where(f => codeOf(f) != "").GroupBy(codeOf).ToDictionary(g => g.Key, g => g.First());
Console.WriteLine($"{all.Count} features, {byCode.Count} with a code");

var factory = new GeometryFactory(new PrecisionModel(Math.Pow(10, decimals)), 4326);
var reduced = factory;
var result = new FeatureCollection();
foreach (var code in countries)
{
    if (!byCode.TryGetValue(code, out var country)) { Console.Error.WriteLine($"Country {code} is not in the source"); return 1; }
    var outline = country.Geometry;
    Console.WriteLine($"{code}: {outline.NumPoints} points, {outline.NumGeometries} polygons");
    result.Add(new Feature(NetTopologySuite.Precision.GeometryPrecisionReducer.Reduce(outline, reduced.PrecisionModel), new AttributesTable { { "code", code }, { "kind", "outline" } }));

    // The land borders are the parts of an outline shared with a neighbour: the outline of each of our polygons, cut with a small buffer of each neighbouring polygon next to it.
    // The pairs are chosen by envelope, polygon by polygon: the outline of the USA spans the date line, so its whole envelope is the world.
    foreach (var (otherCode, other) in byCode.Where(p => p.Key != code).OrderBy(p => p.Key))
    {
        var lines = new List<LineString>();
        for (var i = 0; i < outline.NumGeometries; i++)
        {
            var mine = outline.GetGeometryN(i);
            var window = mine.EnvelopeInternal.Copy();
            window.ExpandBy(bufferDegrees * 2);
            for (var j = 0; j < other.Geometry.NumGeometries; j++)
            {
                var theirs = other.Geometry.GetGeometryN(j);
                if (!theirs.EnvelopeInternal.Intersects(window)) continue;
                var shared = mine.Boundary.Intersection(theirs.Buffer(bufferDegrees));
                if (shared.IsEmpty) continue;
                var merger = new NetTopologySuite.Operation.Linemerge.LineMerger();
                merger.Add(shared);
                lines.AddRange(merger.GetMergedLineStrings().Cast<LineString>().Where(l => l.Length > 0));
            }
        }
        if (lines.Count == 0) continue;
        var multi = (Geometry)NetTopologySuite.Precision.GeometryPrecisionReducer.Reduce(factory.CreateMultiLineString(lines.ToArray()), reduced.PrecisionModel);
        Console.WriteLine($"  border with {otherCode}: {lines.Count} lines, {lines.Sum(l => l.NumPoints)} points");
        result.Add(new Feature(multi, new AttributesTable { { "code", code }, { "kind", "border" }, { "neighbour", otherCode } }));
    }
}

Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var writeOptions = new JsonSerializerOptions { WriteIndented = false };
writeOptions.Converters.Add(new GeoJsonConverterFactory(new GeometryFactory(new PrecisionModel(Math.Pow(10, decimals)), 4326), false, "geometry"));
var json = JsonSerializer.SerializeToUtf8Bytes(result, writeOptions);
await using (var file = File.Create(output))
await using (var gzip = new GZipStream(file, CompressionLevel.SmallestSize))
    await gzip.WriteAsync(json);
Console.WriteLine($"Wrote {output}: {json.Length / 1024} KB json, {new FileInfo(output).Length / 1024.0:F0} KB gzipped");
return 0;
