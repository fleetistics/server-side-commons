using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

/// <summary>What the three adapters share: building a URL with every value encoded, one GET that never throws for a bad answer, reading JSON values, the display label.</summary>
internal static class ProviderSupport
{
    /// <summary>A coordinate as the URL wants it: a decimal point whatever the culture of the machine, about 1 cm of resolution, a double (never a float).</summary>
    public static string Coordinate(double value) => value.ToString("0.#######", CultureInfo.InvariantCulture);

    /// <summary>A query string. Every value is encoded as UTF-8 percent-encoding, so '&amp;', '#', '+' and non-ASCII letters survive (MF5 defect M3). Empty values are left out.</summary>
    public sealed class Query
    {
        private readonly StringBuilder mText = new();

        public Query Add(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return this;
            if (mText.Length > 0) mText.Append('&');
            mText.Append(name).Append('=').Append(Uri.EscapeDataString(value.Trim()));
            return this;
        }

        public Query Add(string name, double value) => Add(name, Coordinate(value));
        public Query Add(string name, int value) => Add(name, value.ToString(CultureInfo.InvariantCulture));
        public override string ToString() => mText.ToString();
    }

    /// <summary>
    /// One GET, answered as JSON or as a failure kind. A 429 is RateLimited, 401/403 Unauthorized, 400/413/414/422 Rejected, any other status that is not a success is HttpError, a body that is not JSON (an HTML
    /// error page) is BadAnswer, a timeout of the client is Timeout (MF5 defect M4). Cancellation by the caller is rethrown. Nothing here logs the URL: it can carry a key.
    /// </summary>
    public static async Task<(GeoFailure Failure, JsonDocument? Json)> GetJsonAsync(HttpClient client, string url, ILogger logger, string provider, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode == 429) return (GeoFailure.RateLimited, null);
            if ((int)response.StatusCode is 401 or 403) return (GeoFailure.Unauthorized, null);
            if ((int)response.StatusCode is 400 or 413 or 414 or 422) return (GeoFailure.Rejected, null);
            if (!response.IsSuccessStatusCode) return (GeoFailure.HttpError, null);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) return (GeoFailure.BadAnswer, null);
            try
            {
                return (GeoFailure.None, JsonDocument.Parse(body));
            }
            catch (JsonException)
            {
                return (GeoFailure.BadAnswer, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (GeoFailure.Timeout, null);
        }
        catch (HttpRequestException exception)
        {
            // the type only: the message of a network error can name the host and the port, and some carry the URL
            logger.LogDebug("Geocoding provider {Provider}: the request failed ({ExceptionType})", provider, exception.GetType().Name);
            return (GeoFailure.HttpError, null);
        }
    }

    public static string? Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>A number that the provider sends as a number or as a string ("lat": "32.78"), read with the invariant culture; null when it is neither.</summary>
    public static double? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return Number(value);
    }

    public static double? Number(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
        if (value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) return parsed;
        return null;
    }

    public static bool ValidPoint(double latitude, double longitude) => latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;

    /// <summary>"houseNumber street, locality, STATE postcode" for the USA, the provider's own line elsewhere (spec 4.5).</summary>
    public static string Label(GeoAddress address, string? providerLabel)
    {
        if (string.Equals(address.CountryCode, "US", StringComparison.OrdinalIgnoreCase))
        {
            var street = Join(' ', address.HouseNumber, address.Street);
            var state = StateAbbreviation(address) ?? address.State;
            var region = Join(' ', state, address.PostalCode);
            var line = Join(", ", street, address.Locality ?? address.District, region);
            if (line.Length > 0) return line;
        }
        if (!string.IsNullOrWhiteSpace(providerLabel)) return providerLabel.Trim();
        return Join(", ", Join(' ', address.HouseNumber, address.Street), address.District, address.Locality, address.County,
            Join(' ', address.State, address.PostalCode), address.Country);
    }

    public static string? StateAbbreviation(GeoAddress address) =>
        address.StateCode is { Length: > 3 } code && code[2] == '-' ? code[3..] : null;

    public static string Join(char separator, params string?[] parts) => string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    public static string Join(string separator, params string?[] parts) => string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    public static string? Country(string? code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant();
}
