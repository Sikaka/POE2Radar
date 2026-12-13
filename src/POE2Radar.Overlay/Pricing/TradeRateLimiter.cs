using System.Globalization;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Thread-safe sliding-window and header-driven rate limiter for GGG's <c>trade2</c> API.
/// Parses <c>X-Rate-Limit-Ip</c> (<c>max:period:penalty</c>) and <c>X-Rate-Limit-Ip-State</c>
/// (<c>cur:period:activePenalty</c>) headers per bucket (<c>search</c>, <c>fetch</c>) and keeps a
/// safety headroom of 1 request per window to avoid triggering HTTP 429 penalties.
/// </summary>
public sealed class TradeRateLimiter
{
    public readonly record struct RateRule(int MaxHits, int PeriodSec, int PenaltySec);

    private sealed class BucketState
    {
        public List<RateRule> Rules { get; set; }
        public Queue<DateTime> LocalHits { get; } = new();
        public Dictionary<int, (int Current, int Max)> LastServerState { get; } = new();
        public DateTime BlockedUntilUtc { get; set; } = DateTime.MinValue;

        public BucketState(List<RateRule> defaults) => Rules = defaults;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, BucketState> _buckets = new(StringComparer.OrdinalIgnoreCase);

    public TradeRateLimiter()
    {
        // Conservative defaults matching GGG trade2 limits until the first response header arrives.
        _buckets["search"] = new BucketState(new List<RateRule>
        {
            new(5, 10, 60),
            new(15, 60, 300),
            new(30, 300, 1800),
            new(600, 21600, 3600),
        });
        _buckets["fetch"] = new BucketState(new List<RateRule>
        {
            new(12, 4, 60),
            new(16, 12, 300),
        });
    }

    /// <summary>Returns how long the caller must wait before issuing a request in <paramref name="bucket"/>.</summary>
    public TimeSpan GetDelayUntilAllowed(string bucket, DateTime utcNow)
    {
        lock (_gate)
        {
            var state = GetOrCreateBucket(bucket);
            var waitUntil = state.BlockedUntilUtc;
            var maxPeriod = 1;
            foreach (var r in state.Rules)
                if (r.PeriodSec > maxPeriod) maxPeriod = r.PeriodSec;

            PruneHits(state.LocalHits, utcNow, maxPeriod);

            foreach (var rule in state.Rules)
            {
                var effectiveMax = EffectiveMax(rule.MaxHits);
                var cutoff = utcNow.AddSeconds(-rule.PeriodSec);
                var count = 0;
                DateTime? oldest = null;
                foreach (var hit in state.LocalHits)
                {
                    if (hit >= cutoff)
                    {
                        count++;
                        if (oldest is null || hit < oldest.Value) oldest = hit;
                    }
                }
                if (count >= effectiveMax && oldest is { } firstHit)
                {
                    var candidate = firstHit.AddSeconds(rule.PeriodSec).AddMilliseconds(250);
                    if (candidate > waitUntil) waitUntil = candidate;
                }
            }

            return waitUntil > utcNow ? waitUntil - utcNow : TimeSpan.Zero;
        }
    }

    /// <summary>Record that a request in <paramref name="bucket"/> is about to be sent at <paramref name="utcNow"/>.</summary>
    public void RecordRequest(string bucket, DateTime utcNow)
    {
        lock (_gate)
        {
            var state = GetOrCreateBucket(bucket);
            state.LocalHits.Enqueue(utcNow);
            var maxPeriod = 1;
            foreach (var r in state.Rules)
                if (r.PeriodSec > maxPeriod) maxPeriod = r.PeriodSec;
            PruneHits(state.LocalHits, utcNow, maxPeriod);
        }
    }

    /// <summary>Update bucket rules, active server penalties, and window saturation from a GGG trade2 response.</summary>
    public void UpdateFromHeaders(
        string bucket,
        string? limitHeader,
        string? stateHeader,
        int statusCode,
        int? retryAfterSeconds,
        DateTime utcNow)
    {
        lock (_gate)
        {
            var state = GetOrCreateBucket(bucket);
            var parsedRules = ParseTriples(limitHeader);
            if (parsedRules.Count > 0)
            {
                state.Rules = parsedRules
                    .Select(t => new RateRule(t.First, t.Second, t.Third))
                    .ToList();
            }

            var parsedStates = ParseTriples(stateHeader);
            if (parsedStates.Count > 0)
            {
                state.LastServerState.Clear();
                foreach (var (curHits, periodSec, activePenalty) in parsedStates)
                {
                    if (activePenalty > 0)
                        AdvanceBlock(state, utcNow.AddSeconds(activePenalty + 1));

                    var rule = state.Rules.FirstOrDefault(r => r.PeriodSec == periodSec);
                    if (rule.PeriodSec <= 0) continue;

                    state.LastServerState[periodSec] = (curHits, rule.MaxHits);
                    var effectiveMax = EffectiveMax(rule.MaxHits);
                    if (curHits >= rule.MaxHits)
                    {
                        AdvanceBlock(state, utcNow.AddSeconds(periodSec + 1));
                    }
                    else if (curHits >= effectiveMax)
                    {
                        var cooldown = Math.Clamp(periodSec / 2, 2, 15);
                        AdvanceBlock(state, utcNow.AddSeconds(cooldown));
                    }
                }
            }

            if (statusCode == 429)
            {
                var retrySec = retryAfterSeconds is > 0 ? retryAfterSeconds.Value : 60;
                AdvanceBlock(state, utcNow.AddSeconds(retrySec + 1));
            }
        }
    }

    /// <summary>Concise human-readable status for the API/dashboard.</summary>
    public string Summary(DateTime utcNow)
    {
        lock (_gate)
        {
            var maxBlock = DateTime.MinValue;
            foreach (var b in _buckets.Values)
                if (b.BlockedUntilUtc > maxBlock) maxBlock = b.BlockedUntilUtc;

            if (maxBlock > utcNow)
            {
                var secs = Math.Ceiling((maxBlock - utcNow).TotalSeconds);
                return $"cooldown {secs:0}s";
            }

            if (_buckets.TryGetValue("search", out var search) && search.LastServerState.Count > 0)
            {
                var parts = search.LastServerState
                    .OrderBy(kv => kv.Key)
                    .Take(2)
                    .Select(kv => $"{kv.Value.Current}/{kv.Value.Max}@{kv.Key}s");
                return $"ok (search {string.Join(", ", parts)})";
            }

            return "idle";
        }
    }

    private BucketState GetOrCreateBucket(string bucket)
    {
        if (!_buckets.TryGetValue(bucket, out var state))
        {
            state = new BucketState(new List<RateRule> { new(5, 10, 60) });
            _buckets[bucket] = state;
        }
        return state;
    }

    private static int EffectiveMax(int maxHits) => maxHits > 1 ? maxHits - 1 : 1;

    private static void AdvanceBlock(BucketState state, DateTime untilUtc)
    {
        if (untilUtc > state.BlockedUntilUtc) state.BlockedUntilUtc = untilUtc;
    }

    private static void PruneHits(Queue<DateTime> hits, DateTime utcNow, int maxPeriodSec)
    {
        var cutoff = utcNow.AddSeconds(-(maxPeriodSec + 1));
        while (hits.Count > 0 && hits.Peek() < cutoff)
            hits.Dequeue();
    }

    private static List<(int First, int Second, int Third)> ParseTriples(string? header)
    {
        var result = new List<(int, int, int)>();
        if (string.IsNullOrWhiteSpace(header)) return result;
        foreach (var segment in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = segment.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length < 3) continue;
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) &&
                b > 0)
            {
                result.Add((a, b, c));
            }
        }
        return result;
    }
}
