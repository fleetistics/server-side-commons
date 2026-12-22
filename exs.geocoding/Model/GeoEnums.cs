namespace exs.Geocoding;

/// <summary>How exact a place is. The order is the order of the chain's check (finest first), see spec 5.3.</summary>
public enum GeoPrecision
{
    House = 0,
    Street = 1,
    Locality = 2,
    PostalCode = 3,
    Region = 4,
    Country = 5,
    Other = 6,
}

public enum GeoOutcome { Found, NotFound, Failed }

/// <summary>Why a provider answer is <see cref="GeoOutcome.Failed"/>; for logs and the breaker.</summary>
public enum GeoFailure
{
    None,
    Timeout,
    RateLimited,
    HttpError,
    BadAnswer,
    NotConfigured,
    /// <summary>401 or 403: the key is wrong, restricted or out of quota.</summary>
    Unauthorized,
    /// <summary>400, 413, 414 or 422: the provider does not accept this request; it says nothing about the provider's health.</summary>
    Rejected,
}

/// <summary>Autocomplete = the user is still typing.</summary>
public enum GeoSearchMode { Full, Autocomplete }

/// <summary>Interactive calls use the Reverse/Search/Autocomplete chains, bulk (background) calls use the Bulk chain and its daily budget (spec 10).</summary>
public enum GeoUsage { Interactive, Bulk }

/// <summary>What the geocoder says to its caller. NotFound is a normal answer ("no address here"); Failed means every eligible provider failed.</summary>
public enum GeoResultStatus { Found, NotFound, Failed }
