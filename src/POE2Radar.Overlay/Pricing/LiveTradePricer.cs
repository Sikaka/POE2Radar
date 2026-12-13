using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Real-time selective price verifier backed by GGG's official <c>trade2</c> API.
/// Verifies hovered uniques and high-value ground uniques by <c>(name, baseType)</c> on a single
/// background worker thread while strictly obeying <see cref="TradeRateLimiter"/> so the overlay
/// never triggers IP blocks.
/// </summary>
public sealed class LiveTradePricer : IDisposable
{
    public readonly record struct LiveQuote(
        string Name,
        string? BaseType,
        double Exalted,
        int TotalListings,
        int SampleCount,
        DateTime FetchedUtc,
        bool Found);

    private readonly record struct LookupJob(string League, string Name, string? BaseType, string Key);
    private readonly record struct QueryOutcome(LiveQuote Quote, bool CacheResult);

    private const int MaxNormalQueueSize = 64;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly PriceBook _priceBook;
    private readonly TradeRateLimiter _limiter;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, LiveQuote> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<LookupJob> _highQueue = new();
    private readonly ConcurrentQueue<LookupJob> _normalQueue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private volatile bool _disposed;

    public int CacheMinutes { get; set; } = 15;
    public int NotFoundCacheMinutes { get; set; } = 5;
    public string Status { get; private set; } = "idle";
    public int CachedCount => _cache.Count;
    public int QueuedCount => _highQueue.Count + _normalQueue.Count;
    public string RateLimitSummary => _limiter.Summary(DateTime.UtcNow);

    public LiveTradePricer(PriceBook priceBook, HttpMessageHandler? handler = null, TradeRateLimiter? rateLimiter = null)
    {
        _priceBook = priceBook;
        _limiter = rateLimiter ?? new TradeRateLimiter();
        _http = handler is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(10) }
            : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("POE2Radar-LiveTrade/1.0");
        _worker = Task.Run(WorkerLoopAsync);
    }

    /// <summary>Try reading a fresh cached live trade quote (lock-free).</summary>
    public bool TryGetQuote(string? league, string? name, string? baseType, out LiveQuote quote)
    {
        quote = default;
        if (string.IsNullOrWhiteSpace(league) || string.IsNullOrWhiteSpace(name)) return false;
        var key = CacheKey(league, name, baseType);
        if (!_cache.TryGetValue(key, out var entry)) return false;
        var ttlMinutes = entry.Found ? CacheMinutes : NotFoundCacheMinutes;
        if (DateTime.UtcNow - entry.FetchedUtc > TimeSpan.FromMinutes(Math.Max(1, ttlMinutes)))
            return false;
        quote = entry;
        return true;
    }

    /// <summary>
    /// Enqueue a background live trade check if not already cached or queued.
    /// <paramref name="highPriority"/> jumps ahead of ground-loot checks (used for item hover).
    /// </summary>
    public bool RequestQuote(string? league, string? name, string? baseType, bool highPriority = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(league) || string.IsNullOrWhiteSpace(name))
            return false;
        if (TryGetQuote(league, name, baseType, out _))
            return false;

        var lg = league.Trim();
        var nm = name.Trim();
        var bt = string.IsNullOrWhiteSpace(baseType) ? null : baseType.Trim();
        var key = CacheKey(lg, nm, bt);

        if (_inFlight.TryGetValue(key, out var existingPrio))
        {
            if (!highPriority || existingPrio >= 2) return false;
            _inFlight[key] = 2;
            _highQueue.Enqueue(new LookupJob(lg, nm, bt, key));
            TryReleaseSignal();
            return true;
        }

        if (!highPriority && _normalQueue.Count >= MaxNormalQueueSize)
            return false;

        if (!_inFlight.TryAdd(key, highPriority ? (byte)2 : (byte)1))
            return false;

        var job = new LookupJob(lg, nm, bt, key);
        if (highPriority) _highQueue.Enqueue(job);
        else _normalQueue.Enqueue(job);

        TryReleaseSignal();
        return true;
    }

    /// <summary>
    /// Estimate a live trade price in Exalted from listing prices while ignoring cheap price-fixing
    /// outliers at the front of the book.
    /// </summary>
    public static double ComputeRobustPriceEx(IReadOnlyList<double> pricesEx)
    {
        if (pricesEx.Count == 0) return 0;
        var valid = new List<double>(pricesEx.Count);
        foreach (var p in pricesEx)
        {
            if (double.IsFinite(p) && p > 0) valid.Add(p);
        }
        if (valid.Count == 0) return 0;
        valid.Sort();

        if (valid.Count == 1) return valid[0];
        if (valid.Count == 2) return (valid[0] + valid[1]) * 0.5;

        // Skip the lowest 1 listing for tiny samples (3-4) and the lowest 2 for larger samples (5+),
        // then take the median of the next up-to-5 listings to resist decoy/price-fixer listings.
        var skip = valid.Count >= 5 ? 2 : 1;
        var take = Math.Min(valid.Count - skip, 5);
        var mid = skip + take / 2;
        if ((take & 1) == 1) return valid[mid];
        return (valid[mid - 1] + valid[mid]) * 0.5;
    }

    /// <summary>Execute one live search + fetch cycle against GGG's <c>trade2</c> API.</summary>
    public async Task<LiveQuote> QueryOnceAsync(string league, string name, string? baseType, CancellationToken ct)
    {
        var outcome = await ExecuteQueryAsync(league, name, baseType, ct).ConfigureAwait(false);
        return outcome.Quote;
    }

    private async Task WorkerLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
                if (!TryDequeueJob(out var job)) continue;

                try
                {
                    if (TryGetQuote(job.League, job.Name, job.BaseType, out _))
                        continue;

                    Status = $"checking {job.Name}...";
                    var outcome = await ExecuteQueryAsync(job.League, job.Name, job.BaseType, ct).ConfigureAwait(false);
                    if (outcome.CacheResult)
                        _cache[job.Key] = outcome.Quote;

                    if (outcome.Quote.Found)
                        Status = $"ok: {job.Name} = {_priceBook.Format(outcome.Quote.Exalted)} ({outcome.Quote.TotalListings})";
                    else if (!outcome.CacheResult)
                        Status = $"rate/net pause ({RateLimitSummary})";
                    else
                        Status = $"not found: {job.Name}";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Status = $"error: {ex.Message}";
                }
                finally
                {
                    _inFlight.TryRemove(job.Key, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Expected if disposed concurrently during shutdown.
        }
    }

    private bool TryDequeueJob(out LookupJob job)
        => _highQueue.TryDequeue(out job) || _normalQueue.TryDequeue(out job);

    private async Task<QueryOutcome> ExecuteQueryAsync(string league, string name, string? baseType, CancellationToken ct)
    {
        var failNoCache = new QueryOutcome(new LiveQuote(name, baseType, 0, 0, 0, DateTime.UtcNow, false), false);
        var notFoundCache = new QueryOutcome(new LiveQuote(name, baseType, 0, 0, 0, DateTime.UtcNow, false), true);

        await WaitForBucketAsync("search", ct).ConfigureAwait(false);

        var searchUrl = $"https://www.pathofexile.com/api/trade2/search/poe2/{Uri.EscapeDataString(league)}";
        object queryObj = string.IsNullOrWhiteSpace(baseType)
            ? new { status = new { option = "available" }, name }
            : new { status = new { option = "available" }, name, type = baseType.Trim() };
        var payload = JsonSerializer.Serialize(new { query = queryObj, sort = new { price = "asc" } });

        _limiter.RecordRequest("search", DateTime.UtcNow);
        using var searchContent = new StringContent(payload, Encoding.UTF8, "application/json");
        using var searchRes = await _http.PostAsync(searchUrl, searchContent, ct).ConfigureAwait(false);
        UpdateLimiter("search", searchRes);

        if ((int)searchRes.StatusCode == 429) return failNoCache;
        if ((int)searchRes.StatusCode == 400) return notFoundCache;
        if (!searchRes.IsSuccessStatusCode) return failNoCache;

        var searchJson = await searchRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var searchDto = JsonSerializer.Deserialize<TradeSearchResponse>(searchJson, Json);
        if (searchDto is null || string.IsNullOrWhiteSpace(searchDto.Id) || searchDto.Result is null || searchDto.Result.Count == 0)
            return new QueryOutcome(new LiveQuote(name, baseType, 0, searchDto?.Total ?? 0, 0, DateTime.UtcNow, false), true);

        var ids = searchDto.Result.Take(10).ToArray();
        await WaitForBucketAsync("fetch", ct).ConfigureAwait(false);

        var fetchUrl = $"https://www.pathofexile.com/api/trade2/fetch/{string.Join(",", ids)}?query={Uri.EscapeDataString(searchDto.Id)}&realm=poe2";
        _limiter.RecordRequest("fetch", DateTime.UtcNow);
        using var fetchRes = await _http.GetAsync(fetchUrl, ct).ConfigureAwait(false);
        UpdateLimiter("fetch", fetchRes);

        if (!fetchRes.IsSuccessStatusCode) return failNoCache;

        var fetchJson = await fetchRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var fetchDto = JsonSerializer.Deserialize<TradeFetchResponse>(fetchJson, Json);
        if (fetchDto?.Result is null || fetchDto.Result.Count == 0)
            return new QueryOutcome(new LiveQuote(name, baseType, 0, searchDto.Total, 0, DateTime.UtcNow, false), true);

        var converted = new List<double>(fetchDto.Result.Count);
        foreach (var entry in fetchDto.Result)
        {
            var price = entry.Listing?.Price;
            if (price is null || price.Amount <= 0) continue;
            if (_priceBook.TryCurrencyToExalted(price.Currency, out var exUnit) && exUnit > 0)
            {
                var ex = price.Amount * exUnit;
                if (double.IsFinite(ex) && ex > 0) converted.Add(ex);
            }
        }

        var robustEx = ComputeRobustPriceEx(converted);
        if (robustEx <= 0)
            return new QueryOutcome(new LiveQuote(name, baseType, 0, searchDto.Total, 0, DateTime.UtcNow, false), true);

        return new QueryOutcome(
            new LiveQuote(name, baseType, robustEx, searchDto.Total, converted.Count, DateTime.UtcNow, true),
            true);
    }

    private async Task WaitForBucketAsync(string bucket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = _limiter.GetDelayUntilAllowed(bucket, DateTime.UtcNow);
            if (delay <= TimeSpan.Zero) return;
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private void UpdateLimiter(string bucket, HttpResponseMessage res)
    {
        var limit = ReadHeader(res.Headers, "X-Rate-Limit-Ip");
        var state = ReadHeader(res.Headers, "X-Rate-Limit-Ip-State");
        int? retryAfter = null;
        if (res.Headers.RetryAfter?.Delta is { } delta)
            retryAfter = (int)Math.Ceiling(delta.TotalSeconds);
        _limiter.UpdateFromHeaders(bucket, limit, state, (int)res.StatusCode, retryAfter, DateTime.UtcNow);
    }

    private static string? ReadHeader(HttpResponseHeaders headers, string name)
        => headers.TryGetValues(name, out var vals) ? string.Join(",", vals) : null;

    private static string CacheKey(string league, string name, string? baseType)
        => string.IsNullOrWhiteSpace(baseType)
            ? $"{league.Trim()}|{name.Trim()}"
            : $"{league.Trim()}|{name.Trim()}|{baseType.Trim()}";

    private void TryReleaseSignal()
    {
        try { if (!_disposed) _signal.Release(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _worker.Wait(500); } catch { }
        _cts.Dispose();
        _signal.Dispose();
        _http.Dispose();
    }

    // ── trade2 JSON DTOs ────────────────────────────────────────────────────────

    private sealed class TradeSearchResponse
    {
        public string? Id { get; set; }
        public int Total { get; set; }
        public List<string>? Result { get; set; }
    }

    private sealed class TradeFetchResponse
    {
        public List<TradeFetchEntry>? Result { get; set; }
    }

    private sealed class TradeFetchEntry
    {
        public TradeListing? Listing { get; set; }
    }

    private sealed class TradeListing
    {
        public TradePrice? Price { get; set; }
    }

    private sealed class TradePrice
    {
        public double Amount { get; set; }
        public string? Currency { get; set; }
    }
}
