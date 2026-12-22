using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding;

/// <summary>
/// The geocoder of spec 5 and 6: routing by coverage, the chain with its guards (breaker, rate limit, timeout, deadline), the two cache levels. Every step is logged at debug
/// level with provider, outcome and milliseconds; no key and no URL is ever logged (the adapters never put one in a message, and nothing here formats a request).
/// </summary>
public sealed class Geocoder : IGeocoder
{
    /// <summary>The name of the meter a host adds to its telemetry to export the counters.</summary>
    public const string MeterName = "exs.geocoding";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> ProviderCalls = Meter.CreateCounter<long>("geocoding.provider.calls", description: "Calls to a provider, by provider and outcome");
    private static readonly Counter<long> CacheHits = Meter.CreateCounter<long>("geocoding.cache.hits", description: "Answers served from a cache, by level");

    private readonly GeocodingOptions mOptions;
    private readonly ICoverageLocator mLocator;
    private readonly IGeocodeCacheStore mStore;
    private readonly TimeProvider mTime;
    private readonly ILogger mLogger;
    private readonly Dictionary<string, Runtime> mProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly GeoMemoryCache<CachedAnswer> mMemory;
    private readonly bool mAnyMayStore;
    private readonly object mBudgetLock = new();
    private DateOnly mBudgetDay;
    private int mBudgetUsed;

    public Geocoder(IEnumerable<IGeocodingProvider> providers, GeocodingOptions options, ICoverageLocator locator, IGeocodeCacheStore store, TimeProvider time, ILogger<Geocoder> logger)
    {
        mOptions = options;
        mLocator = locator;
        mStore = store;
        mTime = time;
        mLogger = logger;
        mMemory = new GeoMemoryCache<CachedAnswer>(time, options.Cache.MemoryEntries);
        foreach (var provider in providers)
        {
            options.Providers.TryGetValue(provider.Name, out var settings);
            settings ??= new GeocodingProviderOptions();
            mProviders[provider.Name] = new Runtime(provider,
                new ProviderBreaker(options.Breaker.Failures, TimeSpan.FromSeconds(options.Breaker.OpenSeconds), time),
                new TokenBucket(settings.RatePerSecond, time),
                TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)),
                TimeSpan.FromSeconds(Math.Max(0, settings.QueueSeconds)));
        }
        mAnyMayStore = mProviders.Values.Any(r => r.Provider.Info.MayStore);
    }

    private sealed record Runtime(IGeocodingProvider Provider, ProviderBreaker Breaker, TokenBucket Bucket, TimeSpan Timeout, TimeSpan Queue);

    /// <param name="Countries">The country filter this provider is called with (search); empty = none.</param>
    /// <param name="Limited">The provider only knows some countries and was tried as the last resort (spec 5.2).</param>
    private sealed record Candidate(Runtime Runtime, IReadOnlyList<string> Countries, bool Limited);

    private sealed class ChainResult
    {
        public List<GeoPlace>? Places;
        public Candidate? Winner;
        public readonly List<Runtime> NotFoundBy = new();
        public bool AnyFailed;
        public bool BudgetExhausted;
        public bool Good;
    }

    /// <param name="Exhausted">Reverse only: the usage whose whole chain ran without a failure, so there is nothing finer to ask for; null = the chain stopped early or a provider failed.</param>
    private sealed record CachedAnswer(GeoResultStatus Status, IReadOnlyList<GeoPlace> Places, IReadOnlyList<string>? Limited, GeoUsage? Exhausted = null);

    // ---------------------------------------------------------------------------------------------------------------------------------- reverse

    public async Task<GeoReverseResult> ReverseAsync(GeoReverseRequest request, CancellationToken cancellationToken)
    {
        if (request.Latitude is < -90 or > 90 || double.IsNaN(request.Latitude)) throw new ArgumentOutOfRangeException(nameof(request), "Latitude must be between -90 and 90.");
        if (request.Longitude is < -180 or > 180 || double.IsNaN(request.Longitude)) throw new ArgumentOutOfRangeException(nameof(request), "Longitude must be between -180 and 180.");
        var language = GeoLanguage.Normalize(request.Language);
        var (cellLat, cellLon) = GeocodeCacheKeys.ReverseCell(request.Latitude, request.Longitude, mOptions.Cache.ReverseCellDecimals);
        var memoryKey = $"r|{cellLat}|{cellLon}|{language}";

        // a cached answer is used when it is as fine as the caller wants, or when it is coarser but the whole chain has nothing finer (open road).
        // The Bulk chain is shorter than the interactive one, so what it exhausted is final for bulk callers only.
        bool satisfies(CachedAnswer a) => a.Status == GeoResultStatus.NotFound || a.Places[0].Precision <= request.MinPrecision
            || a.Exhausted == GeoUsage.Interactive || a.Exhausted == request.Usage;

        if (mMemory.TryGet(memoryKey, out var cached) && cached != null && satisfies(cached))
        {
            CacheHits.Add(1, new KeyValuePair<string, object?>("level", "memory"));
            return ToReverse(cached, true);
        }
        if (mAnyMayStore)
        {
            var fromStore = await ReadStoreAsync(() => mStore.GetReverseAsync(cellLat, cellLon, language, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (fromStore != null)
            {
                mMemory.Set(memoryKey, fromStore, MemoryLifetime(fromStore.Status));
                if (satisfies(fromStore))
                {
                    CacheHits.Add(1, new KeyValuePair<string, object?>("level", "store"));
                    return ToReverse(fromStore, true);
                }
            }
        }

        var coverage = mLocator.Locate(request.Latitude, request.Longitude);
        var names = request.Usage == GeoUsage.Bulk ? mOptions.Chains.Bulk : mOptions.Chains.Reverse;
        var candidates = new List<Candidate>();
        foreach (var name in names)
        {
            if (!mProviders.TryGetValue(name, out var runtime)) continue;
            var info = runtime.Provider.Info;
            if (!info.Reverse || (request.Usage == GeoUsage.Bulk && !info.AllowsBulk)) continue;
            // a provider of some countries only answers a point inside one of them: our Nominatim has no data anywhere else (spec 5.2)
            if (!info.IsGlobal && !(coverage.Kind == CoverageKind.Inside && coverage.CountryCode != null && info.Countries.Contains(coverage.CountryCode))) continue;
            candidates.Add(new Candidate(runtime, Array.Empty<string>(), false));
        }
        mLogger.LogDebug("Geocoding reverse: point is {Coverage} {CountryCode}, chain {Chain}", coverage.Kind, coverage.CountryCode, string.Join(',', candidates.Select(c => c.Runtime.Provider.Name)));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(mOptions.DeadlineSeconds), mTime);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var result = await RunChainAsync("reverse", candidates, request.Usage,
            (c, token) => c.Runtime.Provider.ReverseAsync(request with { Language = language }, token),
            place => place.Precision <= request.MinPrecision,
            (c, place) => KeepPlace(c.Runtime.Provider.Info, place) && !(coverage.Kind == CoverageKind.Inside && place.Address.CountryCode is { } code && code != coverage.CountryCode),
            true, overall.Token, cancellationToken).ConfigureAwait(false);

        if (result.Places is { Count: > 0 })
        {
            // not Good = the loop went through every candidate; a failure or a used-up budget on the way means a finer answer may still exist
            GeoUsage? exhausted = !result.Good && !result.AnyFailed && !result.BudgetExhausted ? request.Usage : null;
            var answer = new CachedAnswer(GeoResultStatus.Found, result.Places, null, exhausted);
            mMemory.Set(memoryKey, answer, MemoryLifetime(answer.Status));
            if (result.Winner!.Runtime.Provider.Info.MayStore)
                await WriteStoreAsync(() => mStore.SetReverseAsync(cellLat, cellLon, language, Entry(result.Winner.Runtime.Provider.Name, result.Places, null, mOptions.Cache.ReverseDays, exhausted == GeoUsage.Interactive), cancellationToken), cancellationToken).ConfigureAwait(false);
            return ToReverse(answer, false);
        }
        if (result.NotFoundBy.Count > 0)
        {
            // a "nothing here" counts only when no provider failed on the way: a failure may have hidden the real answer
            if (!result.AnyFailed)
            {
                var answer = new CachedAnswer(GeoResultStatus.NotFound, Array.Empty<GeoPlace>(), null);
                mMemory.Set(memoryKey, answer, MemoryLifetime(answer.Status));
                var storing = result.NotFoundBy.FirstOrDefault(r => r.Provider.Info.MayStore);
                if (storing != null)
                    await WriteStoreAsync(() => mStore.SetReverseAsync(cellLat, cellLon, language, Entry(storing.Provider.Name, null, null, 0), cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            return new GeoReverseResult { Status = GeoResultStatus.NotFound };
        }
        return new GeoReverseResult { Status = GeoResultStatus.Failed, BudgetExhausted = result.BudgetExhausted };
    }

    private static GeoReverseResult ToReverse(CachedAnswer answer, bool fromCache) => answer.Status == GeoResultStatus.Found
        ? new GeoReverseResult { Status = GeoResultStatus.Found, Place = answer.Places[0], FromCache = fromCache }
        : new GeoReverseResult { Status = GeoResultStatus.NotFound, FromCache = fromCache };

    // ---------------------------------------------------------------------------------------------------------------------------------- search

    public async Task<GeoSearchResult> SearchAsync(GeoSearchRequest request, CancellationToken cancellationToken)
    {
        var structured = request.IsStructured;
        var hasQuery = !string.IsNullOrWhiteSpace(request.Query);
        if (structured && hasQuery) throw new ArgumentException("A search takes a query or the structured parts, never both.", nameof(request));
        if (!structured && !hasQuery) throw new ArgumentException("A search needs a query or structured parts.", nameof(request));
        var limit = Math.Clamp(request.Limit, 1, 10);
        var language = GeoLanguage.Normalize(request.Language);
        var countries = request.Countries.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToUpperInvariant()).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
        var autocomplete = request.Mode == GeoSearchMode.Autocomplete && request.Usage != GeoUsage.Bulk;
        var key = GeocodeCacheKeys.SearchKey(request with { Countries = countries }, language, limit);
        var memoryKey = "s|" + key;

        if (mMemory.TryGet(memoryKey, out var cached) && cached != null)
        {
            CacheHits.Add(1, new KeyValuePair<string, object?>("level", "memory"));
            return ToSearch(cached, true);
        }
        // the durable store never holds autocomplete (spec 6)
        if (mAnyMayStore && !autocomplete)
        {
            var fromStore = await ReadStoreAsync(() => mStore.GetSearchAsync(key, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (fromStore != null)
            {
                mMemory.Set(memoryKey, fromStore, MemoryLifetime(fromStore.Status));
                CacheHits.Add(1, new KeyValuePair<string, object?>("level", "store"));
                return ToSearch(fromStore, true);
            }
        }

        var chain = request.Usage == GeoUsage.Bulk ? mOptions.Chains.Bulk : autocomplete ? mOptions.Chains.Autocomplete : mOptions.Chains.Search;
        var eligible = chain.Select(n => mProviders.GetValueOrDefault(n)).Where(r => r != null).Select(r => r!)
            .Where(r => r.Provider.Info.Search && (!autocomplete || r.Provider.Info.Autocomplete) && (request.Usage != GeoUsage.Bulk || r.Provider.Info.AllowsBulk)).ToList();

        // (spec 5.2) countries that a limited provider covers entirely: it and the global ones, in chain order, with the countries as the filter.
        // Otherwise only the global providers: a US-only provider would quietly turn "Toronto" into Toronto, Ohio.
        var main = new List<Candidate>();
        foreach (var runtime in eligible)
        {
            var info = runtime.Provider.Info;
            if (info.IsGlobal) main.Add(new Candidate(runtime, countries, false));
            else if (countries.Count > 0 && countries.All(c => info.Countries.Contains(c))) main.Add(new Candidate(runtime, countries, false));
        }
        mLogger.LogDebug("Geocoding search ({Mode}): chain {Chain}", request.Mode, string.Join(',', main.Select(c => c.Runtime.Provider.Name)));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(mOptions.DeadlineSeconds), mTime);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var result = await RunSearchChainAsync(request, language, limit, main, overall.Token, cancellationToken).ConfigureAwait(false);

        // nobody answered (no global provider configured, or all failed): the limited providers are tried last with their own country filter, and the result says so
        if (result.Places == null && result.NotFoundBy.Count == 0 && !overall.IsCancellationRequested)
        {
            var last = new List<Candidate>();
            foreach (var runtime in eligible.Where(r => !r.Provider.Info.IsGlobal))
            {
                var info = runtime.Provider.Info;
                var filter = countries.Count == 0 ? info.Countries.ToList() : countries.Where(c => info.Countries.Contains(c)).ToList();
                if (filter.Count > 0) last.Add(new Candidate(runtime, filter, true));
            }
            if (last.Count > 0)
            {
                mLogger.LogDebug("Geocoding search: nothing answered, trying the limited providers {Chain}", string.Join(',', last.Select(c => c.Runtime.Provider.Name)));
                var limited = await RunSearchChainAsync(request, language, limit, last, overall.Token, cancellationToken).ConfigureAwait(false);
                limited.AnyFailed |= result.AnyFailed;
                limited.BudgetExhausted |= result.BudgetExhausted;
                result = limited;
            }
        }

        if (result.Places is { Count: > 0 })
        {
            IReadOnlyList<string>? limitedTo = result.Winner!.Limited ? result.Winner.Countries : null;
            var answer = new CachedAnswer(GeoResultStatus.Found, result.Places.Take(limit).ToList(), limitedTo);
            mMemory.Set(memoryKey, answer, MemoryLifetime(answer.Status));
            if (!autocomplete && result.Winner.Runtime.Provider.Info.MayStore)
                await WriteStoreAsync(() => mStore.SetSearchAsync(key, language, Entry(result.Winner.Runtime.Provider.Name, answer.Places, limitedTo, mOptions.Cache.SearchDays), cancellationToken), cancellationToken).ConfigureAwait(false);
            return ToSearch(answer, false);
        }
        if (result.NotFoundBy.Count > 0)
        {
            if (!result.AnyFailed)
            {
                var answer = new CachedAnswer(GeoResultStatus.NotFound, Array.Empty<GeoPlace>(), null);
                mMemory.Set(memoryKey, answer, MemoryLifetime(answer.Status));
                var storing = result.NotFoundBy.FirstOrDefault(r => r.Provider.Info.MayStore);
                if (!autocomplete && storing != null)
                    await WriteStoreAsync(() => mStore.SetSearchAsync(key, language, Entry(storing.Provider.Name, null, null, 0), cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            return new GeoSearchResult { Status = GeoResultStatus.NotFound };
        }
        return new GeoSearchResult { Status = GeoResultStatus.Failed, BudgetExhausted = result.BudgetExhausted };
    }

    private Task<ChainResult> RunSearchChainAsync(GeoSearchRequest request, string language, int limit, IReadOnlyList<Candidate> candidates, CancellationToken overall, CancellationToken caller) =>
        RunChainAsync("search", candidates, request.Usage,
            (c, token) => c.Runtime.Provider.SearchAsync(request with { Language = language, Limit = limit, Countries = c.Countries, Mode = request.Usage == GeoUsage.Bulk ? GeoSearchMode.Full : request.Mode }, token),
            _ => true,
            (c, place) => KeepPlace(c.Runtime.Provider.Info, place),
            false, overall, caller);

    private static GeoSearchResult ToSearch(CachedAnswer answer, bool fromCache) => answer.Status == GeoResultStatus.Found
        ? new GeoSearchResult { Status = GeoResultStatus.Found, Places = answer.Places, Limited = answer.Limited, FromCache = fromCache }
        : new GeoSearchResult { Status = GeoResultStatus.NotFound, FromCache = fromCache };

    // ---------------------------------------------------------------------------------------------------------------------------------- the chain (spec 5.3)

    /// <summary>A place outside the provider's countries is dropped (spec 5.2): a place without a country code cannot be checked and stays.</summary>
    private static bool KeepPlace(GeoProviderInfo info, GeoPlace place) =>
        info.IsGlobal || place.Address.CountryCode == null || info.Countries.Contains(place.Address.CountryCode);

    private async Task<ChainResult> RunChainAsync(string operation, IReadOnlyList<Candidate> candidates, GeoUsage usage,
        Func<Candidate, CancellationToken, Task<GeoProviderAnswer>> call, Func<GeoPlace, bool> isGood, Func<Candidate, GeoPlace, bool> keepPlace,
        bool precisionMatters, CancellationToken overall, CancellationToken caller)
    {
        var result = new ChainResult();
        foreach (var candidate in candidates)
        {
            caller.ThrowIfCancellationRequested();
            if (overall.IsCancellationRequested)
            {
                mLogger.LogDebug("Geocoding {Operation}: the deadline of {Seconds} s is over, the chain stops", operation, mOptions.DeadlineSeconds);
                result.AnyFailed = true;      // the providers not asked may have had the answer
                break;
            }
            var runtime = candidate.Runtime;
            var info = runtime.Provider.Info;
            var name = runtime.Provider.Name;

            // a provider that cannot be finer than what is already kept would only spend a call
            if (precisionMatters && result.Places is { Count: > 0 } && info.MaxPrecision >= result.Places[0].Precision)
            {
                mLogger.LogDebug("Geocoding {Operation}: {Provider} skipped, it cannot be finer than the answer kept", operation, name);
                continue;
            }
            if (!runtime.Breaker.TryEnter())
            {
                mLogger.LogDebug("Geocoding {Operation}: {Provider} skipped, its breaker is open", operation, name);
                result.AnyFailed = true;
                continue;
            }

            var abandoned = true;
            try
            {
                bool permit;
                try
                {
                    permit = await runtime.Bucket.TryAcquireAsync(runtime.Queue, overall).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!caller.IsCancellationRequested)
                {
                    result.AnyFailed = true;
                    break;      // the deadline came while waiting for the permit
                }
                if (!permit)
                {
                    mLogger.LogDebug("Geocoding {Operation}: {Provider} skipped, no rate-limit permit within {Seconds} s", operation, name, runtime.Queue.TotalSeconds);
                    result.AnyFailed = true;
                    continue;
                }
                if (usage == GeoUsage.Bulk && info.Type == GeocodingProviderTypes.MapTiler && !TryTakeBudget())
                {
                    mLogger.LogDebug("Geocoding {Operation}: {Provider} skipped, the daily bulk budget of {Max} is used up", operation, name, mOptions.Bulk.MaxRequestsPerDay);
                    result.BudgetExhausted = true;
                    continue;
                }

                var started = mTime.GetTimestamp();
                GeoProviderAnswer answer;
                using var timeout = new CancellationTokenSource(runtime.Timeout, mTime);
                using var step = CancellationTokenSource.CreateLinkedTokenSource(overall, timeout.Token);
                try
                {
                    answer = await call(candidate, step.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    caller.ThrowIfCancellationRequested();
                    if (!timeout.IsCancellationRequested)
                    {
                        mLogger.LogDebug("Geocoding {Operation}: {Provider} cut short by the deadline", operation, name);
                        result.AnyFailed = true;
                        break;
                    }
                    answer = GeoProviderAnswer.Fail(GeoFailure.Timeout);
                }
                catch (Exception exception)
                {
                    // the type only: the message of an exception can name a host, and some carry a URL
                    mLogger.LogDebug("Geocoding {Operation}: {Provider} threw {ExceptionType}", operation, name, exception.GetType().Name);
                    answer = GeoProviderAnswer.Fail(GeoFailure.BadAnswer);
                }
                var milliseconds = (long)mTime.GetElapsedTime(started).TotalMilliseconds;

                abandoned = false;
                Record(runtime, operation, answer);
                ProviderCalls.Add(1, new KeyValuePair<string, object?>("provider", name), new KeyValuePair<string, object?>("outcome", answer.Outcome == GeoOutcome.Failed ? "failed:" + answer.Failure : answer.Outcome.ToString()));
                mLogger.LogDebug("Geocoding {Operation}: {Provider} {Outcome} {Failure} in {Milliseconds} ms", operation, name, answer.Outcome, answer.Failure, milliseconds);

                switch (answer.Outcome)
                {
                    case GeoOutcome.Failed:
                        result.AnyFailed = true;
                        break;
                    case GeoOutcome.NotFound:
                        result.NotFoundBy.Add(runtime);
                        break;
                    default:
                        var places = answer.Places.Where(p => keepPlace(candidate, p)).ToList();
                        if (places.Count == 0)
                        {
                            mLogger.LogDebug("Geocoding {Operation}: {Provider} answered only places outside its countries, as NotFound", operation, name);
                            result.NotFoundBy.Add(runtime);
                            break;
                        }
                        if (result.Places == null || places[0].Precision < result.Places[0].Precision || isGood(places[0]) && !result.Good)
                        {
                            result.Places = places;
                            result.Winner = candidate;
                        }
                        if (isGood(places[0]))
                        {
                            result.Good = true;
                            return result;
                        }
                        break;
                }
            }
            finally
            {
                if (abandoned) runtime.Breaker.Abandon();
            }
        }
        return result;
    }

    /// <summary>
    /// Tells the breaker how the call went, and says at Information or Warning level what an operator has to know: a refused key, a provider switched off, a provider
    /// back. A rejected request is the fault of the request, not of the provider, so it does not count: one user's bad input must not switch a provider off for all.
    /// </summary>
    private void Record(Runtime runtime, string operation, GeoProviderAnswer answer)
    {
        var name = runtime.Provider.Name;
        if (answer.Outcome != GeoOutcome.Failed)
        {
            if (runtime.Breaker.Success()) mLogger.LogInformation("Geocoding: {Provider} answers again", name);
            return;
        }
        if (answer.Failure == GeoFailure.Rejected)
        {
            mLogger.LogInformation("Geocoding {Operation}: {Provider} rejected the request as invalid", operation, name);
            runtime.Breaker.Abandon();
            return;
        }
        if (answer.Failure == GeoFailure.Unauthorized)
            mLogger.LogWarning("Geocoding {Operation}: {Provider} refused access (401/403): check its API key and quota", operation, name);
        if (runtime.Breaker.Failure())
            mLogger.LogWarning("Geocoding: {Provider} is switched off for {Seconds} s after repeated failures, the last one {Failure}", name, mOptions.Breaker.OpenSeconds, answer.Failure);
    }

    private bool TryTakeBudget()
    {
        var max = mOptions.Bulk.MaxRequestsPerDay;
        if (max <= 0) return true;
        lock (mBudgetLock)
        {
            var today = DateOnly.FromDateTime(mTime.GetUtcNow().UtcDateTime);
            if (today != mBudgetDay) { mBudgetDay = today; mBudgetUsed = 0; }
            if (mBudgetUsed >= max) return false;
            mBudgetUsed++;
            return true;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------------------- caches

    private TimeSpan MemoryLifetime(GeoResultStatus status)
    {
        var memory = TimeSpan.FromMinutes(mOptions.Cache.MemoryMinutes);
        return status == GeoResultStatus.NotFound ? Min(memory, TimeSpan.FromHours(mOptions.Cache.NotFoundHours)) : memory;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private GeocodeCacheEntry Entry(string provider, IReadOnlyList<GeoPlace>? places, IReadOnlyList<string>? limited, int days, bool final = false)
    {
        var now = mTime.GetUtcNow().UtcDateTime;
        return places == null
            ? new GeocodeCacheEntry(null, provider, now, now.AddHours(mOptions.Cache.NotFoundHours))
            : new GeocodeCacheEntry(GeocodeCacheJson.Write(places, limited, final), provider, now, now.AddDays(days));
    }

    private async Task<CachedAnswer?> ReadStoreAsync(Func<Task<GeocodeCacheEntry?>> read, CancellationToken cancellationToken)
    {
        try
        {
            var entry = await read().ConfigureAwait(false);
            if (entry == null || entry.ExpiresUtc <= mTime.GetUtcNow().UtcDateTime) return null;
            if (entry.ResultJson == null) return new CachedAnswer(GeoResultStatus.NotFound, Array.Empty<GeoPlace>(), null);
            var stored = GeocodeCacheJson.Read(entry.ResultJson);      // an entry of another version is a miss
            return stored == null ? null : new CachedAnswer(GeoResultStatus.Found, stored.Places, stored.Limited, stored.Final == true ? GeoUsage.Interactive : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            mLogger.LogWarning("Geocoding: the cache store could not be read ({ExceptionType}); the request goes on without it", exception.GetType().Name);
            return null;
        }
    }

    private async Task WriteStoreAsync(Func<Task> write, CancellationToken cancellationToken)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            mLogger.LogWarning("Geocoding: the cache store could not be written ({ExceptionType})", exception.GetType().Name);
        }
    }
}

/// <summary>The language of a request (spec 4.3): the primary subtag of what the client sends, lower case ("uk-UA" gives "uk"); "en" when there is none.</summary>
public static class GeoLanguage
{
    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "en";
        var text = language.Trim();
        var end = text.IndexOfAny(new[] { '-', '_' });
        var primary = (end < 0 ? text : text[..end]).ToLowerInvariant();
        return primary.Length is >= 2 and <= 3 && primary.All(char.IsAsciiLetter) ? primary : "en";
    }
}
