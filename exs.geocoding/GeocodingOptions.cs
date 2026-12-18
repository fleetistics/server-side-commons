using System.Text;

namespace exs.Geocoding;

/// <summary>The "Geocoding" configuration section (spec 8).</summary>
public sealed class GeocodingOptions
{
    public const string SectionName = "Geocoding";

    public bool Enabled { get; set; } = true;
    public Dictionary<string, GeocodingProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public GeocodingChains Chains { get; set; } = new();
    /// <summary>The width of the band along a covered country's land borders where our own Nominatim may not answer (spec 5.1).</summary>
    public int BorderBandMeters { get; set; } = 1000;
    public GeocodingBreakerOptions Breaker { get; set; } = new();
    /// <summary>The whole request stops after this many seconds (spec 5.3).</summary>
    public int DeadlineSeconds { get; set; } = 8;
    public GeocodingBulkOptions Bulk { get; set; } = new();
    public GeocodingCacheOptions Cache { get; set; } = new();

    public static string[] KnownTypes { get; } = { GeocodingProviderTypes.Nominatim, GeocodingProviderTypes.MapTiler, GeocodingProviderTypes.OpenWeather };

    /// <summary>
    /// Validates the section and resolves the keys (the setting, else the named environment variable). Throws <see cref="InvalidOperationException"/>
    /// with a message that names the setting, for an unknown type, a chain that names a missing provider, a number out of range. A provider
    /// without a key it needs is not an error: it is "not configured" and skipped.
    /// </summary>
    public GeocodingConfiguration Resolve(Func<string, string?>? getEnvironmentVariable = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;
        var resolved = new Dictionary<string, ResolvedProvider>(StringComparer.OrdinalIgnoreCase);
        if (!Enabled) return new GeocodingConfiguration(this, resolved);

        if (BorderBandMeters < 0) throw Bad("BorderBandMeters", "must not be negative");
        if (DeadlineSeconds < 1) throw Bad("DeadlineSeconds", "must be at least 1");
        if (Breaker.Failures < 1) throw Bad("Breaker:Failures", "must be at least 1");
        if (Breaker.OpenSeconds < 0) throw Bad("Breaker:OpenSeconds", "must not be negative");
        if (Bulk.MaxRequestsPerDay < 0) throw Bad("Bulk:MaxRequestsPerDay", "must not be negative");
        if (Cache.ReverseCellDecimals is < 0 or > 6) throw Bad("Cache:ReverseCellDecimals", "must be between 0 and 6");
        if (Cache.MemoryMinutes < 0 || Cache.MemoryEntries < 0 || Cache.ReverseDays < 0 || Cache.SearchDays < 0 || Cache.NotFoundHours < 0) throw Bad("Cache", "values must not be negative");

        foreach (var (name, provider) in Providers)
        {
            if (string.IsNullOrWhiteSpace(name)) throw Bad("Providers", "a provider has an empty name");
            var path = $"Providers:{name}";
            var type = KnownTypes.FirstOrDefault(t => string.Equals(t, provider.Type, StringComparison.OrdinalIgnoreCase))
                ?? throw Bad($"{path}:Type", $"'{provider.Type}' is not a known provider type. Allowed values: {string.Join(", ", KnownTypes)}");
            if (provider.RatePerSecond < 0) throw Bad($"{path}:RatePerSecond", "must not be negative");
            if (provider.TimeoutSeconds < 1) throw Bad($"{path}:TimeoutSeconds", "must be at least 1");
            if (provider.QueueSeconds < 0) throw Bad($"{path}:QueueSeconds", "must not be negative");

            var baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl) ? DefaultBaseUrl(type) : provider.BaseUrl.Trim();
            if (baseUrl == null) throw Bad($"{path}:BaseUrl", "is required for this type");
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw Bad($"{path}:BaseUrl", "must be an absolute http or https address");

            var countries = provider.Countries.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToUpperInvariant()).Distinct().ToList();
            if (countries.Count == 0) countries.Add("*");
            if (countries.Any(c => c != "*" && c.Length != 2)) throw Bad($"{path}:Countries", "must hold ISO 3166-1 alpha-2 codes or \"*\"");

            GeoPrecision? maxPrecision = null;
            if (!string.IsNullOrWhiteSpace(provider.MaxPrecision))
            {
                if (!Enum.TryParse<GeoPrecision>(provider.MaxPrecision.Trim(), true, out var parsed)) throw Bad($"{path}:MaxPrecision", $"'{provider.MaxPrecision}' is not a precision");
                maxPrecision = parsed;
            }

            var needsKey = type != GeocodingProviderTypes.Nominatim;
            string? key = null;
            string keySource;
            if (!needsKey) keySource = "no key needed";
            else if (!string.IsNullOrWhiteSpace(provider.ApiKey)) { key = provider.ApiKey.Trim(); keySource = "setting"; }
            else if (!string.IsNullOrWhiteSpace(provider.ApiKeyEnvironmentVariable) && !string.IsNullOrWhiteSpace(getEnvironmentVariable(provider.ApiKeyEnvironmentVariable)))
            { key = getEnvironmentVariable(provider.ApiKeyEnvironmentVariable)!.Trim(); keySource = $"environment variable {provider.ApiKeyEnvironmentVariable}"; }
            else keySource = string.IsNullOrWhiteSpace(provider.ApiKeyEnvironmentVariable) ? "missing (no ApiKey, no ApiKeyEnvironmentVariable)" : $"missing (environment variable {provider.ApiKeyEnvironmentVariable} is not set)";

            resolved[name] = new ResolvedProvider(name, type, provider, baseUrl, countries, maxPrecision, key, keySource, !needsKey || key != null);
        }

        checkChain("Reverse", Chains.Reverse, resolved, t => TypeInfo.Of(t).Reverse, "reverse geocoding", false);
        checkChain("Search", Chains.Search, resolved, t => TypeInfo.Of(t).Search, "search", false);
        checkChain("Autocomplete", Chains.Autocomplete, resolved, t => TypeInfo.Of(t).Autocomplete, "autocomplete", false);
        checkChain("Bulk", Chains.Bulk, resolved, t => TypeInfo.Of(t).Reverse || TypeInfo.Of(t).Search, "bulk use", true);
        return new GeocodingConfiguration(this, resolved);
    }

    internal static string? DefaultBaseUrl(string type) => type switch
    {
        GeocodingProviderTypes.MapTiler => "https://api.maptiler.com",
        GeocodingProviderTypes.OpenWeather => "https://api.openweathermap.org",
        _ => null,
    };

    private static void checkChain(string chain, List<string> names, Dictionary<string, ResolvedProvider> providers, Func<string, bool> supports, string what, bool requireBulk)
    {
        foreach (var name in names)
        {
            if (!providers.TryGetValue(name, out var provider)) throw Bad($"Chains:{chain}", $"names the provider '{name}', which is not under Providers");
            if (!supports(provider.Type)) throw Bad($"Chains:{chain}", $"names the provider '{name}' (type {provider.Type}), which does not support {what}");
            if (requireBulk && !provider.Options.AllowsBulk) throw Bad($"Chains:{chain}", $"names the provider '{name}', which does not have AllowsBulk");
        }
    }

    private static InvalidOperationException Bad(string setting, string problem) => new($"{SectionName}:{setting} {problem}.");
}

public static class GeocodingProviderTypes
{
    public const string Nominatim = "Nominatim";
    public const string MapTiler = "MapTiler";
    public const string OpenWeather = "OpenWeather";
}

internal sealed record TypeInfo(bool Reverse, bool Search, bool Autocomplete, bool Structured, GeoPrecision MaxPrecision)
{
    public static TypeInfo Of(string type) => type switch
    {
        GeocodingProviderTypes.Nominatim => new(true, true, false, true, GeoPrecision.House),
        GeocodingProviderTypes.MapTiler => new(true, true, true, false, GeoPrecision.House),
        _ => new(true, false, false, false, GeoPrecision.Locality),
    };
}

public sealed class GeocodingProviderOptions
{
    /// <summary>"Nominatim", "MapTiler" or "OpenWeather" (case-insensitive).</summary>
    public string Type { get; set; } = "";
    public string? BaseUrl { get; set; }
    /// <summary>Optional. When set (non-blank) it is used instead of the environment variable. Keep keys out of settings files.</summary>
    public string? ApiKey { get; set; }
    public string? ApiKeyEnvironmentVariable { get; set; }
    /// <summary>ISO 3166-1 alpha-2 codes the provider covers; "*" (or empty) = the world.</summary>
    public List<string> Countries { get; set; } = new();
    /// <summary>A precision name; empty = the type's own (OpenWeather: Locality).</summary>
    public string? MaxPrecision { get; set; }
    /// <summary>Its terms allow keeping results in our database. False unless set.</summary>
    public bool MayStore { get; set; }
    public bool AllowsBulk { get; set; }
    /// <summary>0 = no limit.</summary>
    public double RatePerSecond { get; set; }
    public int TimeoutSeconds { get; set; } = 4;
    /// <summary>How long a call may wait for a rate-limit permit before the provider is skipped (spec 5.3).</summary>
    public double QueueSeconds { get; set; } = 1;
    public string? UserAgent { get; set; }
    public string? Attribution { get; set; }
}

public sealed class GeocodingChains
{
    public List<string> Reverse { get; set; } = new();
    public List<string> Search { get; set; } = new();
    public List<string> Autocomplete { get; set; } = new();
    public List<string> Bulk { get; set; } = new();
}

public sealed class GeocodingBreakerOptions
{
    public int Failures { get; set; } = 5;
    public int OpenSeconds { get; set; } = 60;
}

public sealed class GeocodingBulkOptions
{
    /// <summary>The most MapTiler requests the Bulk chain may make per UTC day; 0 = no limit (spec 10).</summary>
    public int MaxRequestsPerDay { get; set; } = 5000;
}

public sealed class GeocodingCacheOptions
{
    public int ReverseCellDecimals { get; set; } = 4;
    public int ReverseDays { get; set; } = 90;
    public int SearchDays { get; set; } = 30;
    public int NotFoundHours { get; set; } = 24;
    public int MemoryMinutes { get; set; } = 10;
    public int MemoryEntries { get; set; } = 50000;
}

/// <summary>A provider after validation: its type, its address, its countries and its key, if it needs one. The key never leaves this assembly and is never printed.</summary>
public sealed class ResolvedProvider
{
    internal ResolvedProvider(string name, string type, GeocodingProviderOptions options, string baseUrl, IReadOnlyList<string> countries, GeoPrecision? maxPrecision, string? apiKey, string keySource, bool configured)
    {
        Name = name; Type = type; Options = options; BaseUrl = baseUrl; Countries = countries; MaxPrecision = maxPrecision ?? TypeInfo.Of(type).MaxPrecision;
        ApiKey = apiKey; KeySource = keySource; Configured = configured;
    }

    public string Name { get; }
    public string Type { get; }
    public GeocodingProviderOptions Options { get; }
    public string BaseUrl { get; }
    public IReadOnlyList<string> Countries { get; }
    public GeoPrecision MaxPrecision { get; }
    /// <summary>Where the key comes from, in words; never the key.</summary>
    public string KeySource { get; }
    /// <summary>False when the provider needs a key that is not there: it is skipped.</summary>
    public bool Configured { get; }
    internal string? ApiKey { get; }

    public GeoProviderInfo CreateInfo()
    {
        var t = TypeInfo.Of(Type);
        return new GeoProviderInfo
        {
            Type = Type, Reverse = t.Reverse, Search = t.Search, Autocomplete = t.Autocomplete, Structured = t.Structured,
            Countries = Countries, MaxPrecision = MaxPrecision, MayStore = Options.MayStore, AllowsBulk = Options.AllowsBulk,
            Attribution = Options.Attribution ?? DefaultAttribution(Type),
        };
    }

    internal static string DefaultAttribution(string type) => type switch
    {
        GeocodingProviderTypes.Nominatim => "© OpenStreetMap contributors",
        GeocodingProviderTypes.MapTiler => "© MapTiler © OpenStreetMap contributors",
        _ => "OpenWeather",
    };

    public override string ToString() => $"{Name} ({Type})";
}

/// <summary>The validated configuration. <see cref="Describe"/> is for the startup log and never prints a key.</summary>
public sealed class GeocodingConfiguration
{
    internal GeocodingConfiguration(GeocodingOptions options, IReadOnlyDictionary<string, ResolvedProvider> providers)
    {
        Options = options;
        Providers = providers;
    }

    public GeocodingOptions Options { get; }
    public IReadOnlyDictionary<string, ResolvedProvider> Providers { get; }

    public string Describe()
    {
        var text = new StringBuilder();
        if (!Options.Enabled) return "Geocoding is disabled (Geocoding:Enabled is false).";
        text.Append("Geocoding is enabled. Providers:");
        foreach (var provider in Providers.Values)
        {
            text.Append("\n  ").Append(provider.Name).Append(" (").Append(provider.Type).Append(", ").Append(string.Join('/', provider.Countries)).Append("): ")
                .Append(provider.Configured ? "configured" : "NOT CONFIGURED, skipped").Append(", key: ").Append(provider.KeySource);
        }
        text.Append("\n  Chains: Reverse=[").Append(string.Join(", ", Options.Chains.Reverse)).Append("] Search=[").Append(string.Join(", ", Options.Chains.Search))
            .Append("] Autocomplete=[").Append(string.Join(", ", Options.Chains.Autocomplete)).Append("] Bulk=[").Append(string.Join(", ", Options.Chains.Bulk)).Append(']');
        return text.ToString();
    }
}
