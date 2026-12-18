namespace exs.Geocoding;

/// <summary>Loads the embedded extract on the first point, so that a host with geocoding switched off does not pay for it.</summary>
public sealed class LazyCoverageLocator : ICoverageLocator
{
    private readonly Lazy<CoverageLocator> mLocator;

    public LazyCoverageLocator(int borderBandMeters) => mLocator = new Lazy<CoverageLocator>(() => CoverageLocator.LoadEmbedded(borderBandMeters), LazyThreadSafetyMode.ExecutionAndPublication);

    public CoverageResult Locate(double latitude, double longitude) => mLocator.Value.Locate(latitude, longitude);
}
