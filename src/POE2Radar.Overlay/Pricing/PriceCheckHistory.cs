using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Learns rare prices from the user's own Exiled-Exchange-2 checks. EE2 (shanhq96 fork) appends every
/// finished rare/magic price check to <c>price-checks.ndjson</c> (item text + listings); the radar knows
/// which items were hovered just before, so it pairs the two and stores the item's mod ids with the price
/// in <c>price_checks.ndjson</c> next to the other config. No trade request is ever made from here.
/// All calls come from the world thread.
/// </summary>
public sealed class PriceCheckHistory
{
    /// <summary>One priced item. <see cref="Ex"/> = its price in Exalted Orbs (see <see cref="Rate"/>),
    /// <see cref="LowEx"/> = the cheapest ask, <see cref="Agree"/> (0–1) = how close together the cheapest asks are.</summary>
    public sealed record Entry(DateTime Utc, string League, string Base, int ItemLevel, string[] ModIds, int[][] Values, double Ex, int Total, int StatFilters = 0, double? ListedDays = null,
        double? LowEx = null, double? Agree = null, string? Step = null)
    {
        /// <summary>0–1, how much a market stands behind the price: full from 20 listings that sell within a day
        /// and ask about the same.
        /// Asking prices that sit unsold (<see cref="ListedDays"/> = how long that price has been up) are too high.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public double Liquidity => Math.Min(1, Math.Sqrt(Total / 20.0)) * Math.Clamp(Math.Pow(0.5, ((ListedDays ?? 0) - 1) / 3), 0.25, 1) * (Agree ?? 1);

        /// <summary>Too few listings to call it a market price: one seller can ask anything.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Thin => Total < MinListings;

        /// <summary>So many matches that the search describes a common item, not this one: a floor only.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Loose => Total >= LooseListings;

        /// <summary>A search EE2's smart price check widened on its own (lower rolls or fewer mods): the items it
        /// found are worse than this one, so their price is a floor.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Widened => Step is "relaxed" or "drop" or "core" or "tight_relaxed";
    }

    /// <summary>One item listed on the trade site, seen among the results of a check: its own ask and its mods as
    /// trade stat ids with their tiers. <see cref="Base"/> = the checked item's base (the search's slot).</summary>
    public sealed record Sample(DateTime Utc, string League, string Base, string? Id, double Ex, double? Hours, string[] Stats, int[] Tiers);

    /// <summary>Exact = this very item was checked. Same = items with the same mods at the same tiers. Similar =
    /// close to that. Combo = inferred from what items sharing some of its mods were worth.</summary>
    /// <summary>Score = only the build fit of its mods, through what such fits were worth.</summary>
    public enum Basis { Exact, Same, Similar, Combo, Score }

    /// <summary>What an item is worth. For <see cref="Basis.Exact"/>: <see cref="Floor"/> = only checked by a loose
    /// search, so worth at least <see cref="Ex"/>; <see cref="AskEx"/> = what the <see cref="AskCount"/> closest matches
    /// ask when they are too few to be a market (<see cref="Ex"/> is 0 when that is all there is). Otherwise Ex is the
    /// median of <see cref="Count"/> items priced from Low to High. <see cref="Confidence"/> (0–1) falls as checks age,
    /// and is lower for few or disagreeing ones, few listings, or listings that don't sell; <see cref="AgeDays"/> = age
    /// of the newest check behind it. <see cref="ListedDays"/> / <see cref="AskListedDays"/> = how long those listings
    /// had been up, <see cref="Listings"/> = how many there were, <see cref="LowestAsk"/> = the cheapest of them.</summary>
    public readonly record struct Estimate(double Ex, int Count, Basis Basis, double Low, double High, double Confidence,
        double AgeDays, bool Floor = false, double AskEx = 0, int AskCount = 0,
        int Listings = 0, double ListedDays = 0, double AskListedDays = 0, double LowestAsk = 0)
    {
        /// <summary>Nobody has paid this price for days, so the item is worth less.</summary>
        public bool Unsold => ListedDays >= UnsoldDays;
        public bool AskUnsold => AskListedDays >= UnsoldDays;
        public bool Exact => Basis == Basis.Exact;
        public Level Trust => Confidence >= 0.6 ? Level.High : Confidence >= 0.3 ? Level.Medium : Level.Low;
    }

    public enum Level { Low, Medium, High }

    /// <summary>A mod combination and what items of one slot that have it were worth. <see cref="Band"/>: 1 = every
    /// listed mod T1–T2, 2 = T1–T4. <see cref="Ex"/> = median of those items (inside Low–High); <see cref="Rank"/> =
    /// that median pulled towards the slot's usual price when the items are few, used only to order the list.</summary>
    public sealed record Combo(string Slot, string[] Mods, int Band, double Ex, double Low, double High, int Count, double Confidence, double Rank);

    /// <summary>One checked item, reduced to what prices depend on: mod types and tiers, not the exact rolls.</summary>
    private sealed record Item(string Base, string Slot, bool Tiered, List<RareItemScorer.ValuedMod> Mods, double Ex, double Weight, DateTime Utc, bool Sample = false);

    /// <summary>log2(price) ≈ <see cref="A"/> + <see cref="B"/> × build value + the slot's offset, typically off by
    /// <see cref="Sd"/> (log2), fitted on <see cref="N"/> items.</summary>
    private sealed record Fit(double A, double B, Dictionary<string, double> Offsets, double Sd, int N);

    private sealed record Model(int Version, int Profiles, DateTime BuiltUtc, double TtlDays, List<Item> Items, List<Combo> Combos, Fit? Fit = null)
    {
        public static readonly Model Empty = new(-1, -1, DateTime.MinValue, 0, [], []);
    }

    private sealed record Seen(DateTime Utc, string Base, int ItemLevel, ItemModRoll[] Mods, string? Name);

    private const int MinListings = 3;
    private const int LooseListings = 500;
    private const int CheapestListings = 5;                        // the asks that matter: what is dearer doesn't sell before them
    private const double BaitGap = 3;                              // a lone ask this many times below the next is no price
    private const int MaxBaits = 2;
    private const double SameTime = 1.25;                          // ages within this factor (or an hour) are the same
    private const double UnsoldDays = 3;
    private const int MinComboItems = 3, MaxCombosPerSlot = 5;
    private static readonly TimeSpan HoverWindow = TimeSpan.FromMinutes(10);
    private const double SampleWeight = 0.35;                      // one seller's ask against a whole search's price
    private const int MinFitItems = 15;
    private const double HalfBand = 0.674;                         // ± this many sd holds half of the prices
    // Prices inferred from other items stay low confidence. A walk-forward backtest on 331 checked items (2026-12-20)
    // put them a median 4.3x off the checked price, no closer than the slot's median price; the "same tiers" and
    // "similar" ones that rated medium or high were 7-8x off. Low confidence shows the guess without letting it
    // decide whether an item is worth keeping.
    private const double InferredMaxConfidence = 0.25;

    private readonly string _samplePath, _statMapPath;
    private readonly List<Sample> _samples = new();
    private readonly HashSet<string> _sampleIds = new(StringComparer.Ordinal);
    // trade stat id ("explicit.stat_123") → mod type → times a checked item's roll matched it
    private readonly Dictionary<string, Dictionary<string, int>> _statMap = new(StringComparer.Ordinal);

    private readonly string _storePath, _ee2Path;
    private readonly Func<string, double?> _toEx;                  // currency name → Exalted per unit
    private readonly List<Entry> _entries = new();
    private readonly List<Seen> _recent = new();
    private long _offset = -1;
    private bool _rerated;
    private DateTime _nextPollUtc;
    private int _version;
    private (string Key, Model? Model, int Version, Estimate? Result) _last = ("", null, -1, null);
    private volatile Model _model = Model.Empty;
    private volatile bool _building;
    private volatile int _ttlDays = 7;
    // Prices move fast in a league: a check of a busy market is high confidence for a day (0.6), medium until about day 2.4
    // (0.3), then low until the TTL drops it.
    private const double HalfLifeDays = 1.357;

    /// <summary>Checks older than this many days no longer count at all.</summary>
    public int TtlDays { get => _ttlDays; set => _ttlDays = Math.Clamp(value, 1, 90); }

    /// <summary>The most valuable mod combinations per slot (any thread).</summary>
    public IReadOnlyList<Combo> Combos => _model.Combos;

    /// <summary>Items still inside the TTL that the learned prices come from (any thread).</summary>
    public int LiveItems => _model.Items.Count;

    public static string DefaultEe2Path => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "exiled-exchange-2", "apt-data", "price-checks.ndjson");

    public PriceCheckHistory(string storePath, string ee2Path, Func<string, double?> currencyToEx)
    {
        _storePath = storePath; _ee2Path = ee2Path; _toEx = currencyToEx;
        var dir = Path.GetDirectoryName(storePath) ?? "";
        _samplePath = Path.Combine(dir, "price_samples.ndjson");
        _statMapPath = Path.Combine(dir, "trade_stat_map.json");
        try
        {
            if (File.Exists(storePath))
                foreach (var line in File.ReadLines(storePath))
                    try { if (JsonSerializer.Deserialize<Entry>(line) is { ModIds: not null, Values: not null } e) Keep(e); }
                    catch (JsonException) { /* skip a torn line */ }
            var oldest = DateTime.UtcNow.AddDays(-90);
            if (File.Exists(_samplePath))
                foreach (var line in File.ReadLines(_samplePath))
                    try
                    {
                        if (JsonSerializer.Deserialize<Sample>(line) is { Stats: not null, Tiers: not null } x && x.Utc >= oldest
                            && (x.Id == null || _sampleIds.Add(x.Id)))
                            _samples.Add(x);
                    }
                    catch (JsonException) { }
            if (File.Exists(_statMapPath)
                && JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(File.ReadAllText(_statMapPath)) is { } map)
                foreach (var (k, v) in map) _statMap[k] = new Dictionary<string, int>(v, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>Listed items seen in checks (any thread reads the count only).</summary>
    public int SampleCount => _samples.Count;

    /// <summary>"stat.explicit.stat_1|2" → "explicit.stat_1": EE2 and the trade site spell ids a little differently.</summary>
    private static string NormStat(string id)
    {
        if (id.StartsWith("stat.", StringComparison.Ordinal)) id = id[5..];
        var bar = id.IndexOf('|');
        return bar >= 0 ? id[..bar] : id;
    }

    /// <summary>The mod type a trade stat stands for, once checked items agree on it.</summary>
    private string? TypeOfStat(string id)
    {
        if (!_statMap.TryGetValue(id, out var votes) || votes.Count == 0) return null;
        var (type, n) = votes.MaxBy(kv => kv.Value);
        return n * 3 >= votes.Values.Sum() * 2 ? type : null;
    }

    /// <summary>The trade site's tier "P1" / "S3" / "P1+S2" → its best number (1 = best), or 0.</summary>
    private static int ParseTier(string? tier)
    {
        var best = 0;
        foreach (Match m in Regex.Matches(tier ?? "", @"\d+"))
            if (int.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && (best == 0 || n < best)) best = n;
        return best;
    }

    /// <summary>Which trade stat each of the checked item's rolls is: the one roll value only one of its mods has.</summary>
    private bool LearnStats(JsonElement record, Seen seen)
    {
        if (!record.TryGetProperty("stats", out var stats) || stats.ValueKind != JsonValueKind.Array) return false;
        var table = ItemTierTable.Shared;
        var changed = false;
        foreach (var st in stats.EnumerateArray())
        {
            if (!st.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } raw
                || !st.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number) continue;
            var id = NormStat(raw);
            if (id.StartsWith("pseudo.", StringComparison.Ordinal)) continue;
            var v = (int)Math.Round(Math.Abs(vEl.GetDouble()));
            if (v == 0) continue;
            var types = seen.Mods.Where(m => m.Values.Any(x => Math.Abs(x) == v)).Select(m => table.TypeOf(m.Id))
                .Where(t => t != null).Distinct().ToList();
            if (types.Count != 1) continue;
            if (!_statMap.TryGetValue(id, out var votes)) _statMap[id] = votes = new(StringComparer.Ordinal);
            votes[types[0]!] = votes.GetValueOrDefault(types[0]!) + 1;
            changed = true;
        }
        return changed;
    }

    /// <summary>Keep every listed item of a check that shows its mods: each is one more priced item of this slot.</summary>
    private int LearnSamples(JsonElement record, Seen seen, DateTime utc, string league)
    {
        if (!ItemTierTable.Shared.KnowsBase(seen.Base)) return 0;
        var added = new List<Sample>();
        foreach (var p in record.GetProperty("prices").EnumerateArray())
        {
            if (!p.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Array) continue;
            var id = p.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (id != null && _sampleIds.Contains(id)) continue;
            var amount = p.GetProperty("amount").GetDouble();
            if (!(amount > 0) || ToEx(p.GetProperty("currency").GetString() ?? "") is not { } rate) continue;
            var stats = new List<string>(); var tiers = new List<int>();
            foreach (var m in mods.EnumerateArray())
                if (m.TryGetProperty("h", out var h) && h.GetString() is { } hs)
                {
                    stats.Add(NormStat(hs));
                    tiers.Add(ParseTier(m.TryGetProperty("t", out var t) ? t.GetString() : null));
                }
            if (stats.Count == 0) continue;
            double? hours = p.TryGetProperty("listedHours", out var lh) && lh.ValueKind == JsonValueKind.Number ? lh.GetDouble() : null;
            var x = new Sample(utc, league, seen.Base, id, Math.Round(amount * rate, 3), hours, stats.ToArray(), tiers.ToArray());
            if (id != null) _sampleIds.Add(id);
            _samples.Add(x);
            added.Add(x);
        }
        if (added.Count > 0)
            File.AppendAllLines(_samplePath, added.Select(x => JsonSerializer.Serialize(x)));
        return added.Count;
    }

    public int Count => _entries.Count;

    /// <summary>Remember an identified item the cursor is on, so a following EE2 check can be paired with it.
    /// <paramref name="name"/> = its base-type name in the client's language.</summary>
    public void NoteHover(string baseMeta, int itemLevel, ItemModRoll[] mods, string? name)
    {
        var now = DateTime.UtcNow;
        _recent.RemoveAll(s => now - s.Utc > HoverWindow
            || (s.Base == baseMeta && s.ItemLevel == itemLevel && SameMods(s.Mods, mods)));
        _recent.Add(new Seen(now, baseMeta, itemLevel, mods, name));
        if (_recent.Count > 60) _recent.RemoveAt(0);
    }

    /// <summary>Pick up new EE2 checks (at most once a second). Returns how many were learned.</summary>
    public int Poll()
    {
        var now = DateTime.UtcNow;
        if (now < _nextPollUtc) return 0;
        _nextPollUtc = now.AddSeconds(1);
        try
        {
            RerateOld();
            var info = new FileInfo(_ee2Path);
            var len = info.Exists ? info.Length : 0;
            // Checks made before the radar started can't be paired with a hover: begin at the end.
            if (_offset < 0) { _offset = len; return 0; }
            if (len < _offset) _offset = 0;
            if (len == _offset) return 0;
            using var fs = new FileStream(_ee2Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(_offset, SeekOrigin.Begin);
            var buf = new byte[len - _offset];
            var read = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            var end = Array.LastIndexOf(buf, (byte)'\n');
            if (read == 0 || end < 0) return 0;                    // half-written line: wait for the rest
            _offset += end + 1;
            var learned = 0;
            foreach (var line in Encoding.UTF8.GetString(buf, 0, end).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (Learn(line)) learned++;
            return learned;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>What a search says its item sells for: the cheapest ask, since dearer ones that are still up are
    /// the ones nobody buys. Two exceptions: a lone ask far below the next one is a bait or a mistake, so the next one
    /// counts; and when the asks went up at about the same time nothing shows yet which of them sell, so it is the
    /// median of the cheapest few.</summary>
    private static (double Ex, double LowEx, double Agree, double? ListedDays) Rate(List<(double Ex, double? Hours)> prices)
    {
        prices.Sort((a, b) => a.Ex.CompareTo(b.Ex));
        var first = 0;
        while (first < MaxBaits && prices.Count - first >= MinListings && prices[first + 1].Ex >= prices[first].Ex * BaitGap) first++;
        var (ex, hours) = prices[first];
        var near = prices.Skip(first).Take(CheapestListings).ToList();
        var waits = near.Skip(1).Where(p => p.Hours != null).Select(p => p.Hours!.Value).Order().ToList();
        if (hours is { } mine && waits.Count >= MinListings - 1
            && Median(waits) is var others && (Math.Abs(others - mine) <= 1 || Math.Max(others, mine) <= Math.Min(others, mine) * SameTime))
            (ex, hours) = (Median(near.Select(p => p.Ex).ToList()), Median(waits.Append(mine).Order().ToList()));
        return (ex, prices[0].Ex, Math.Round(Agreement(prices.Take(CheapestListings).Select(p => (p.Ex, 1.0)).ToList(), ex), 2),
            hours is { } h ? Math.Round(h / 24, 2) : null);
    }

    private List<(double Ex, double? Hours)> Prices(JsonElement record)
    {
        var prices = new List<(double Ex, double? Hours)>();
        foreach (var p in record.GetProperty("prices").EnumerateArray())
        {
            var amount = p.GetProperty("amount").GetDouble();
            if (amount > 0 && ToEx(p.GetProperty("currency").GetString() ?? "") is { } rate)
                prices.Add((amount * rate, p.TryGetProperty("listedHours", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : null));
        }
        return prices;
    }

    /// <summary>Checks stored before <see cref="Rate"/> existed hold the median of the five cheapest: price them again
    /// from EE2's own record of the same check. Once per run, as soon as currency rates are known.</summary>
    private void RerateOld()
    {
        if (_rerated || ToEx("divine") is null || ToEx("chaos") is null) return;
        _rerated = true;
        var old = new Dictionary<long, int>();
        for (var i = 0; i < _entries.Count; i++)
            if (_entries[i].LowEx == null) old[new DateTimeOffset(_entries[i].Utc).ToUnixTimeMilliseconds()] = i;
        if (old.Count == 0 || !File.Exists(_ee2Path)) return;
        using var fs = new FileStream(_ee2Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        while (reader.ReadLine() is { } line)
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!old.TryGetValue(doc.RootElement.GetProperty("ts").GetInt64(), out var i) || Prices(doc.RootElement) is not { Count: > 0 } prices) continue;
                var rate = Rate(prices);
                _entries[i] = _entries[i] with { Ex = rate.Ex, LowEx = rate.LowEx, Agree = rate.Agree, ListedDays = rate.ListedDays };
                _version++;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { /* not a check */ }
    }

    private bool Learn(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            var filters = r.GetProperty("statFilters").GetInt32();
            var ilvl = r.GetProperty("itemLevel").GetInt32();
            var prices = Prices(r);
            if (prices.Count == 0 || FindHovered(ilvl, r.GetProperty("rawText").GetString() ?? "") is not { } seen) return false;
            // A search on one mod or none prices the base, not this item (unless one mod is all it has).
            if (filters < Math.Min(2, seen.Mods.Length)) return false;

            var utc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetProperty("ts").GetInt64()).UtcDateTime;
            var league = r.GetProperty("league").GetString() ?? "";
            var step = r.TryGetProperty("smart", out var sm) && sm.ValueKind == JsonValueKind.String ? sm.GetString() : null;
            if (LearnStats(r, seen))
                File.WriteAllText(_statMapPath, JsonSerializer.Serialize(_statMap));
            LearnSamples(r, seen, utc, league);

            var rate = Rate(prices);
            // Many listings by one or two sellers are still one or two opinions.
            var opinions = r.TryGetProperty("sellers", out var sel) && sel.TryGetInt32(out var n) ? Math.Min(n, prices.Count) : prices.Count;
            var entry = new Entry(utc, league, seen.Base, ilvl,
                seen.Mods.Select(m => m.Id).ToArray(), seen.Mods.Select(m => m.Values).ToArray(),
                rate.Ex,
                opinions < MinListings ? opinions : r.GetProperty("total").GetInt32(), filters,
                rate.ListedDays, rate.LowEx, rate.Agree, step is "exact" ? null : step);
            Keep(entry);
            _version++;
            File.AppendAllText(_storePath, JsonSerializer.Serialize(entry) + "\n");
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Store a check. One answer is kept per item and number of filters: a re-check with the same
    /// count replaces the old one, a looser or stricter search stands beside it (see <see cref="Judge"/>).</summary>
    private void Keep(Entry entry)
    {
        var mods = ToRolls(entry);
        _entries.RemoveAll(e => e.Base == entry.Base && e.ItemLevel == entry.ItemLevel && e.League == entry.League
            && e.StatFilters == entry.StatFilters && e.Step == entry.Step && SameMods(ToRolls(e), mods));
        _entries.Add(entry);
    }

    /// <summary>One item's searches → its price. Every filter dropped lets worse items in, so a loose search is
    /// only a floor: the strictest search that still found a market (≥<see cref="MinListings"/> listings) is the
    /// price, and a stricter one with fewer listings shows what the closest matches ask.</summary>
    private static (Entry? Market, Entry? Closest) Judge(IEnumerable<Entry> checks)
    {
        // The same mods at lower rolls is looser than the user's search with as many filters.
        var byStrict = checks.OrderByDescending(e => e.StatFilters).ThenBy(e => e.Widened).ThenByDescending(e => e.Utc).ToList();
        var market = byStrict.FirstOrDefault(e => !e.Thin);
        var closest = byStrict.FirstOrDefault(e => e.Thin && (market == null || e.StatFilters > market.StatFilters));
        return (market, closest);
    }

    /// <summary>The hovered item the copied text describes: same item level and base name, and most of its rolls
    /// present in the text as whole numbers (the mod texts are localized, so numbers are the common ground).</summary>
    private Seen? FindHovered(int ilvl, string text)
    {
        var numbers = new HashSet<int>();
        foreach (Match m in Regex.Matches(text, @"(?<![\d.])\d+(?![\d.])"))
            if (int.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) numbers.Add(n);
        Seen? best = null; var bestShare = 0.0;
        for (var i = _recent.Count - 1; i >= 0; i--)               // newest first wins a tie
        {
            var s = _recent[i];
            if (s.ItemLevel != ilvl || s.Mods.Length == 0) continue;
            // The copied text is in the client's language, like the name: rules out another item with the same numbers.
            if (s.Name is { Length: > 0 } name && !text.Contains(name, StringComparison.Ordinal)) continue;
            // A 0 is a stat the roll doesn't grant, so the text doesn't mention it ("1 additional Rogue Exile" = [1,0,0]).
            var hit = s.Mods.Count(m => m.Values.Any(v => v != 0) && m.Values.All(v => v == 0 || numbers.Contains(Math.Abs(v))));
            var share = hit / (double)s.Mods.Length;
            if (share > bestShare) { best = s; bestShare = share; }
        }
        return bestShare >= 0.6 ? best : null;
    }

    /// <summary>What the user's checks say this item is worth, or null when nothing comparable was checked.</summary>
    public Estimate? Lookup(string baseMeta, int itemLevel, ItemModRoll[] mods)
    {
        if (_entries.Count == 0) return null;
        RebuildIfDue();
        var model = _model;
        var key = $"{baseMeta}|{itemLevel}|{ModKey(mods)}";
        if (_last.Key == key && _last.Version == _version && ReferenceEquals(_last.Model, model)) return _last.Result;
        var result = Compute(model, baseMeta, itemLevel, mods);
        _last = (key, model, _version, result);
        return result;
    }

    private static double Recency(DateTime utc) => Math.Pow(0.5, Math.Max(0, (DateTime.UtcNow - utc).TotalDays) / HalfLifeDays);

    private Estimate? Compute(Model model, string baseMeta, int itemLevel, ItemModRoll[] mods)
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddDays(-TtlDays);
        var league = _entries[^1].League;
        var (market, closest) = Judge(_entries.Where(e => e.Utc >= cutoff && e.League == league
            && e.Base == baseMeta && e.ItemLevel == itemLevel && SameMods(ToRolls(e), mods)));
        if ((market ?? closest) is { } best)
            return new Estimate(market?.Ex ?? 0, 1, Basis.Exact, market?.Ex ?? 0, market?.Ex ?? 0,
                Recency(best.Utc) * best.Liquidity * (market?.Loose == true || market?.Widened == true ? 0.6 : 1), (now - best.Utc).TotalDays,
                market?.Loose == true || market?.Widened == true, closest?.Ex ?? 0, closest?.Total ?? 0,
                market?.Total ?? 0, market?.ListedDays ?? 0, closest?.ListedDays ?? 0, market?.LowEx ?? 0);

        var mine = Features(baseMeta, mods, out var tiered);
        if (mine.Count < (tiered ? 2 : 1)) return tiered && mine.Count > 0 ? ByFit(model, baseMeta, mine) : null;
        var near = new List<(Item Item, double W, bool Same)>();
        foreach (var it in model.Items)
            if (it.Tiered == tiered && (tiered ? it.Slot == Slot(baseMeta) : it.Base == baseMeta) && Likeness(mine, it.Mods) is var like && like >= 0.8)
                near.Add((it, it.Weight * like * like, it.Mods.Count == mine.Count && like > 0.999));
        // Same mods at the same tiers cost about the same whatever the rolls: those items alone decide when there are any.
        var same = near.Where(x => x.Same).ToList();
        if (same.Count > 0) return Inferred(Summarize(same.Select(x => (x.Item, x.W)).ToList(), Basis.Same, 0.5));
        if (near.Count > 0) return Inferred(Summarize(near.Select(x => (x.Item, x.W)).ToList(), Basis.Similar, 1.5));
        // Nothing alike was checked or listed: what items wanted this much by builds were worth (a wide guess; the
        // learned mod combinations tested worse than this, so they stay on the dashboard only).
        return tiered ? ByFit(model, baseMeta, mine) : null;
    }

    private static Estimate Inferred(Estimate e) => e with { Confidence = Math.Min(e.Confidence, InferredMaxConfidence) };

    private static Estimate? ByFit(Model model, string baseMeta, List<RareItemScorer.ValuedMod> mine)
    {
        if (model.Fit is not { } f) return null;
        var p = f.A + f.B * RareItemScorer.Value(baseMeta, mine) + f.Offsets.GetValueOrDefault(Slot(baseMeta));
        return new Estimate(Math.Pow(2, p), f.N, Basis.Score, Math.Pow(2, p - HalfBand * f.Sd), Math.Pow(2, p + HalfBand * f.Sd), 0.1, 0);
    }

    /// <summary>log2(price) against build value, one offset per slot pulled towards 0 when the slot has few items.</summary>
    private static Fit? FitPrices(List<Item> items)
    {
        var pts = items.Where(it => it.Tiered && it.Ex > 0)
            .Select(it => (it.Slot, X: RareItemScorer.Value(it.Base, it.Mods), Y: Math.Log2(Math.Max(0.1, it.Ex)), W: Math.Max(1e-3, it.Weight))).ToList();
        if (pts.Count < MinFitItems) return null;
        double sw = pts.Sum(p => p.W), mx = pts.Sum(p => p.W * p.X) / sw, my = pts.Sum(p => p.W * p.Y) / sw;
        var sxx = pts.Sum(p => p.W * (p.X - mx) * (p.X - mx));
        var b = sxx > 1e-9 ? Math.Max(0, pts.Sum(p => p.W * (p.X - mx) * (p.Y - my)) / sxx) : 0;
        var a = my - b * mx;
        var offsets = pts.GroupBy(p => p.Slot).ToDictionary(g => g.Key, g => g.Sum(p => p.Y - (a + b * p.X)) / (g.Count() + 3));
        // Every item counts the same for the spread: weighting it to the well-checked ones made the band too narrow.
        var sd = Math.Sqrt(pts.Sum(p => Math.Pow(p.Y - (a + b * p.X + offsets[p.Slot]), 2)) / Math.Max(1, pts.Count - 2));
        return new Fit(a, b, offsets, Math.Max(1, sd), pts.Count);
    }

    /// <summary>Weighted median + confidence: total evidence w (recency × search quality) against
    /// <paramref name="half"/> (the evidence that earns 50%), cut when the prices disagree.</summary>
    private static Estimate Summarize(List<(Item Item, double W)> items, Basis basis, double half)
    {
        // Listed items are single asks, dearer than what sells: the more of the evidence they are, the lower the pick.
        var share = items.Where(x => x.Item.Sample).Sum(x => x.W) / Math.Max(1e-9, items.Sum(x => x.W));
        var mid = WeightedQuantile(items.Select(x => (x.Item.Ex, x.W)).ToList(), 0.5 - 0.2 * share);
        // The listings of one search are much the same evidence: together they count as one checked item at most.
        var w = items.Where(x => !x.Item.Sample).Sum(x => x.W)
            + items.Where(x => x.Item.Sample).GroupBy(x => x.Item.Utc).Sum(g => Math.Min(g.Sum(x => x.W), g.Max(x => x.W) / SampleWeight));
        var confidence = w / (w + half) * Agreement(items.Select(x => (x.Item.Ex, x.W)).ToList(), mid);
        // Asks alone, nothing anyone paid: medium at best.
        if (share > 0.999) confidence = Math.Min(confidence, 0.5);
        return new Estimate(mid, items.Count, basis, items.Min(x => x.Item.Ex), items.Max(x => x.Item.Ex),
            confidence, items.Min(x => (DateTime.UtcNow - x.Item.Utc).TotalDays));
    }

    // 1 when all prices agree, 0.5 when they are typically a factor of 4 off the median.
    private static double Agreement(List<(double Ex, double W)> items, double mid)
        => 1 / (1 + items.Sum(x => x.W * Math.Abs(Math.Log2(Math.Max(0.1, x.Ex) / Math.Max(0.1, mid)))) / items.Sum(x => x.W) / 2);

    private static double WeightedQuantile(List<(double Ex, double W)> v, double q)
    {
        if (Math.Abs(q - 0.5) < 1e-9) return WeightedMedian(v);
        v.Sort((a, b) => a.Ex.CompareTo(b.Ex));
        double target = v.Sum(x => x.W) * q, acc = 0;
        foreach (var x in v)
        {
            acc += x.W;
            if (acc >= target) return x.Ex;
        }
        return v[^1].Ex;
    }

    private static double WeightedMedian(List<(double Ex, double W)> v)
    {
        v.Sort((a, b) => a.Ex.CompareTo(b.Ex));
        double half = v.Sum(x => x.W) / 2, acc = 0;
        for (var i = 0; i < v.Count; i++)
        {
            acc += v[i].W;
            if (Math.Abs(acc - half) < 1e-9 && i + 1 < v.Count) return (v[i].Ex + v[i + 1].Ex) / 2;
            if (acc > half) return v[i].Ex;
        }
        return v[^1].Ex;
    }

    /// <summary>The mods that decide a price. Gear: mods some build wants, with their tier. Jewels and tablets have
    /// no tier table, so every mod counts and the number ending its id stands in for the tier.</summary>
    private static List<RareItemScorer.ValuedMod> Features(string baseMeta, ItemModRoll[] mods, out bool tiered)
    {
        tiered = ItemTierTable.Shared.KnowsBase(baseMeta);
        if (tiered) return RareItemScorer.ValuedMods(baseMeta, mods);
        return mods.Select(m =>
        {
            var stem = m.Id.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            return new RareItemScorer.ValuedMod(stem, int.TryParse(m.Id.AsSpan(stem.Length), out var n) ? n : 1, 3);
        }).ToList();
    }

    /// <summary>0–1. The same key mods within one tier of each other are required (one missing key mod can change the
    /// price many times over); then the shared share of the mods' weight, full only at the same tier.</summary>
    private static double Likeness(List<RareItemScorer.ValuedMod> a, List<RareItemScorer.ValuedMod> b)
    {
        if (a.Count == 0 || b.Count == 0 || !KeysMatch(a, b) || !KeysMatch(b, a)) return 0;
        double shared = 0;
        foreach (var m in a)
            if (b.FindIndex(x => x.Type == m.Type) is >= 0 and var i)
                shared += Math.Min(m.Weight, b[i].Weight) * Math.Abs(b[i].Tier - m.Tier) switch { 0 => 1.0, 1 => 0.9, 2 => 0.6, _ => 0 };
        return shared / Math.Max(a.Sum(m => m.Weight), b.Sum(m => m.Weight));
    }

    private static bool KeysMatch(List<RareItemScorer.ValuedMod> a, List<RareItemScorer.ValuedMod> b)
        => a.Where(m => m.Key).All(m => b.Any(x => x.Type == m.Type && Math.Abs(x.Tier - m.Tier) <= 1));

    // ── learned combinations ──────────────────────────────────────────────────────────────────

    /// <summary>Rebuild the learned prices in the background when checks, builds, TTL or (hourly) ages changed.</summary>
    public void RebuildIfDue()
    {
        var m = _model;
        if (_building || (m.Version == _version && m.Profiles == RareItemScorer.ProfilesVersion && m.TtlDays == TtlDays
            && DateTime.UtcNow - m.BuiltUtc < TimeSpan.FromHours(1))) return;
        _building = true;
        var (snapshot, samples, stats, version) = (_entries.ToArray(), _samples.ToArray(), StatTypes(), _version);
        _ = Task.Run(() => { try { _model = Build(snapshot, samples, stats, version); } finally { _building = false; } });
    }

    /// <summary>The same, synchronously.</summary>
    public void Rebuild() => _model = Build(_entries.ToArray(), _samples.ToArray(), StatTypes(), _version);

    private Dictionary<string, string> StatTypes()
    {
        var r = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in _statMap.Keys)
            if (TypeOfStat(id) is { } t) r[id] = t;
        return r;
    }

    private Model Build(Entry[] entries, Sample[] samples, Dictionary<string, string> statTypes, int version)
    {
        var (profiles, ttl) = (RareItemScorer.ProfilesVersion, TtlDays);
        var items = new List<Item>();
        if (entries.Length > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-ttl);
            var league = entries[^1].League;
            foreach (var g in entries.Where(e => e.Utc >= cutoff && e.League == league)
                         .GroupBy(e => $"{e.Base}|{e.ItemLevel}|{ModKey(ToRolls(e))}"))      // one vote per item, not per search
                if (Judge(g).Market is { Loose: false, Widened: false } e && Features(e.Base, ToRolls(e), out var tiered) is { Count: > 0 } f)
                    items.Add(new Item(e.Base, Slot(e.Base), tiered, f, e.Ex, Recency(e.Utc) * e.Liquidity, e.Utc));
            foreach (var x in samples.Where(x => x.Utc >= cutoff && x.League == league))
            {
                var typed = new List<(string, int)>();
                for (var i = 0; i < x.Stats.Length; i++)
                    if (x.Tiers[i] > 0 && statTypes.TryGetValue(x.Stats[i], out var type)) typed.Add((type, x.Tiers[i]));
                // An ask that has sat for days is a wish, and a listing whose mods we can't read says little.
                if (RareItemScorer.ValuedTypes(x.Base, typed) is { Count: >= 2 } f)
                    items.Add(new Item(x.Base, Slot(x.Base), true, f, x.Ex,
                        SampleWeight * Recency(x.Utc) * Math.Clamp(Math.Pow(0.5, ((x.Hours ?? 0) / 24 - 1) / 3), 0.25, 1), x.Utc, Sample: true));
            }
        }
        var combos = new List<Combo>();
        foreach (var slot in items.Where(x => x.Tiered && !x.Sample).GroupBy(x => x.Slot))
        {
            var kept = new List<Combo>();
            foreach (var c in AllCombos(slot.ToList(), null).OrderByDescending(c => c.Rank * c.Confidence).ThenBy(c => c.Mods.Length))
            {
                // The same items described with more or fewer mods is the same finding.
                if (kept.Any(k => k.Mods.All(c.Mods.Contains) || c.Mods.All(k.Mods.Contains))) continue;
                kept.Add(c);
                if (kept.Count == MaxCombosPerSlot) break;
            }
            combos.AddRange(kept);
        }
        return new Model(version, profiles, DateTime.UtcNow, ttl, items, combos, FitPrices(items));
    }

    /// <summary>Best tier (T4 or better) per kind of mod: "+Life", "Ele Res", …</summary>
    private static Dictionary<string, int> Labels(List<RareItemScorer.ValuedMod> mods)
    {
        var r = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in mods)
            if (m.Tier <= 4 && RareItemScorer.Family(m.Type) is var f) r[f] = Math.Min(m.Tier, r.GetValueOrDefault(f, 99));
        return r;
    }

    /// <summary>Every pair and triple of mods that ≥3 of one slot's items share, priced. For ordering, few items are pulled towards
    /// the slot's usual price, so a lone lucky sale doesn't top the list. <paramref name="within"/> limits it to
    /// combinations that item has.</summary>
    private static List<Combo> AllCombos(List<Item> items, Dictionary<string, int>? within)
    {
        var found = new Dictionary<(string Mods, int Band), List<(Item, double)>>();
        foreach (var it in items)
        {
            var have = Labels(it.Mods);
            var names = have.Keys.Where(k => within == null || within.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
            void Note(params string[] set)
            {
                var key = string.Join('\n', set);
                for (var band = 1; band <= 2; band++)
                {
                    if (band == 1 && set.Any(n => have[n] > 2 || within?[n] > 2)) continue;
                    if (!found.TryGetValue((key, band), out var l)) found[(key, band)] = l = [];
                    l.Add((it, it.Weight));
                }
            }
            for (var a = 0; a < names.Length; a++)
                for (var b = a + 1; b < names.Length; b++)
                {
                    Note(names[a], names[b]);
                    for (var c = b + 1; c < names.Length; c++) Note(names[a], names[b], names[c]);
                }
        }
        if (found.Count == 0) return [];
        var usual = Math.Max(0.1, WeightedMedian(items.Select(x => (x.Ex, x.Weight)).ToList()));
        return found.Where(f => f.Value.Count >= MinComboItems).Select(f =>
        {
            var e = Summarize(f.Value, Basis.Combo, 2);
            var w = f.Value.Sum(x => x.Item2);
            var rank = Math.Exp((w * Math.Log(Math.Max(0.1, e.Ex)) + Math.Log(usual)) / (w + 1));
            return new Combo(items[0].Slot[(items[0].Slot.LastIndexOf('/') + 1)..], f.Key.Mods.Split('\n'), f.Key.Band, e.Ex, e.Low, e.High, e.Count, e.Confidence, rank);
        }).ToList();
    }

    private static string ModKey(ItemModRoll[] mods) => string.Join(',', mods.Select(m => m.Id + ":" + string.Join('/', m.Values)));

    // "…/Weapons/TwoHandWeapons/Bows/FourBow1" → "…/Weapons/TwoHandWeapons/Bows". Quarterstaves share the caster
    // staves' folder but are a melee weapon with other mods, so they get a slot of their own.
    private static string Slot(string baseMeta)
    {
        var slot = baseMeta[..Math.Max(0, baseMeta.LastIndexOf('/'))];
        if (slot.EndsWith("/Staves", StringComparison.Ordinal) && ItemTierTable.Shared.TagsOf(baseMeta)?.Contains("warstaff") == true)
            return slot[..^"Staves".Length] + "Quarterstaves";
        return slot.EndsWith("/Talisman", StringComparison.Ordinal) ? slot + "s" : slot;
    }

    private static ItemModRoll[] ToRolls(Entry e)
        => e.ModIds.Select((id, i) => new ItemModRoll(id, i < e.Values.Length ? e.Values[i] : [])).ToArray();

    private static bool SameMods(ItemModRoll[] a, ItemModRoll[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i].Id != b[i].Id || !a[i].Values.AsSpan().SequenceEqual(b[i].Values)) return false;
        return true;
    }

    private static double Median(List<double> sorted)
        => sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;

    // Trade-site currency ids, as EE2 reports them (it abbreviates the greater/perfect ones).
    private static readonly Dictionary<string, string> CurrencyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["divine"] = "Divine Orb", ["chaos"] = "Chaos Orb", ["annul"] = "Orb of Annulment", ["mirror"] = "Mirror of Kalandra",
        ["regal"] = "Regal Orb", ["alch"] = "Orb of Alchemy", ["vaal"] = "Vaal Orb", ["aug"] = "Orb of Augmentation",
        ["transmute"] = "Orb of Transmutation", ["chance"] = "Orb of Chance",
        ["G. chaos"] = "Greater Chaos Orb", ["P. chaos"] = "Perfect Chaos Orb",
        ["G. regal"] = "Greater Regal Orb", ["P. regal"] = "Perfect Regal Orb",
        ["G. exalted"] = "Greater Exalted Orb", ["P. exalted"] = "Perfect Exalted Orb",
        ["G. aug"] = "Greater Orb of Augmentation", ["P. aug"] = "Perfect Orb of Augmentation",
        ["G. transmute"] = "Greater Orb of Transmutation", ["P. transmute"] = "Perfect Orb of Transmutation",
    };

    private double? ToEx(string currency)
        => currency.Equals("exalted", StringComparison.OrdinalIgnoreCase) ? 1
            : CurrencyNames.TryGetValue(currency, out var name) ? _toEx(name) : null;
}
