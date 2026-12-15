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
    /// <summary>One priced item. <see cref="Ex"/> = median of the cheapest listings, in Exalted Orbs.</summary>
    public sealed record Entry(DateTime Utc, string League, string Base, int ItemLevel, string[] ModIds, int[][] Values, double Ex, int Total, int StatFilters = 0)
    {
        /// <summary>Too few listings to call it a market price: one seller can ask anything.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Thin => Total < MinListings;

        /// <summary>So many matches that the search describes a common item, not this one: a floor only.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Loose => Total >= LooseListings;
    }

    /// <summary><see cref="Exact"/> = this very item was checked (<see cref="Floor"/>: only by a loose search, so
    /// worth at least <see cref="Ex"/>; <see cref="AskEx"/>: what the <see cref="AskCount"/> closest matches ask when
    /// they are too few to be a market; <see cref="Ex"/> is 0 when that is all there is). Otherwise <see cref="Ex"/> is the median of
    /// <see cref="Count"/> similar items priced from <see cref="Low"/> to <see cref="High"/>.</summary>
    public readonly record struct Estimate(double Ex, int Count, bool Exact, double Low, double High,
        bool Floor = false, double AskEx = 0, int AskCount = 0);

    private sealed record Seen(DateTime Utc, string Base, int ItemLevel, ItemModRoll[] Mods);

    private const int MinListings = 3;
    private const int LooseListings = 500;
    private const int CheapestListings = 5;                        // median of the N cheapest: shrugs off one bait price
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);
    private static readonly TimeSpan HoverWindow = TimeSpan.FromMinutes(10);

    private readonly string _storePath, _ee2Path;
    private readonly Func<string, double?> _toEx;                  // currency name → Exalted per unit
    private readonly List<Entry> _entries = new();
    private readonly List<Seen> _recent = new();
    private long _offset = -1;
    private DateTime _nextPollUtc;
    private int _version;
    private (string Key, int Version, Estimate? Result) _last = ("", -1, null);

    public static string DefaultEe2Path => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "exiled-exchange-2", "apt-data", "price-checks.ndjson");

    public PriceCheckHistory(string storePath, string ee2Path, Func<string, double?> currencyToEx)
    {
        _storePath = storePath; _ee2Path = ee2Path; _toEx = currencyToEx;
        try
        {
            if (File.Exists(storePath))
                foreach (var line in File.ReadLines(storePath))
                    try { if (JsonSerializer.Deserialize<Entry>(line) is { ModIds: not null, Values: not null } e) Keep(e); }
                    catch (JsonException) { /* skip a torn line */ }
        }
        catch (IOException) { }
    }

    public int Count => _entries.Count;

    /// <summary>Remember an identified item the cursor is on, so a following EE2 check can be paired with it.</summary>
    public void NoteHover(string baseMeta, int itemLevel, ItemModRoll[] mods)
    {
        var now = DateTime.UtcNow;
        _recent.RemoveAll(s => now - s.Utc > HoverWindow
            || (s.Base == baseMeta && s.ItemLevel == itemLevel && SameMods(s.Mods, mods)));
        _recent.Add(new Seen(now, baseMeta, itemLevel, mods));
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

    private bool Learn(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            // A search on one mod or none prices the base, not this item.
            if (r.GetProperty("statFilters").GetInt32() < 2) return false;
            var filters = r.GetProperty("statFilters").GetInt32();
            var ilvl = r.GetProperty("itemLevel").GetInt32();
            var prices = new List<double>();
            foreach (var p in r.GetProperty("prices").EnumerateArray())
            {
                var amount = p.GetProperty("amount").GetDouble();
                if (amount > 0 && ToEx(p.GetProperty("currency").GetString() ?? "") is { } rate) prices.Add(amount * rate);
            }
            if (prices.Count == 0 || FindHovered(ilvl, r.GetProperty("rawText").GetString() ?? "") is not { } seen) return false;

            prices.Sort();
            var entry = new Entry(DateTimeOffset.FromUnixTimeMilliseconds(r.GetProperty("ts").GetInt64()).UtcDateTime, r.GetProperty("league").GetString() ?? "", seen.Base, ilvl,
                seen.Mods.Select(m => m.Id).ToArray(), seen.Mods.Select(m => m.Values).ToArray(),
                Median(prices.Take(CheapestListings).ToList()),
                prices.Count < MinListings ? prices.Count : r.GetProperty("total").GetInt32(), filters);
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
            && e.StatFilters == entry.StatFilters && SameMods(ToRolls(e), mods));
        _entries.Add(entry);
    }

    /// <summary>One item's searches → its price. Every filter dropped lets worse items in, so a loose search is
    /// only a floor: the strictest search that still found a market (≥<see cref="MinListings"/> listings) is the
    /// price, and a stricter one with fewer listings shows what the closest matches ask.</summary>
    private static (Entry? Market, Entry? Closest) Judge(IEnumerable<Entry> checks)
    {
        var byStrict = checks.OrderByDescending(e => e.StatFilters).ThenByDescending(e => e.Utc).ToList();
        var market = byStrict.FirstOrDefault(e => !e.Thin);
        var closest = byStrict.FirstOrDefault(e => e.Thin && (market == null || e.StatFilters > market.StatFilters));
        return (market, closest);
    }

    /// <summary>The hovered item the copied text describes: same item level, and most of its rolls present in
    /// the text as whole numbers. The text is localized, so numbers are the only common ground.</summary>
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
            var hit = s.Mods.Count(m => m.Values.Length > 0 && m.Values.All(v => numbers.Contains(Math.Abs(v))));
            var share = hit / (double)s.Mods.Length;
            if (share > bestShare) { best = s; bestShare = share; }
        }
        return bestShare >= 0.6 ? best : null;
    }

    /// <summary>What the user's checks say this item is worth, or null when nothing comparable was checked.</summary>
    public Estimate? Lookup(string baseMeta, int itemLevel, ItemModRoll[] mods)
    {
        if (_entries.Count == 0) return null;
        var key = $"{baseMeta}|{itemLevel}|{ModKey(mods)}";
        if (_last.Key == key && _last.Version == _version) return _last.Result;
        var result = Compute(baseMeta, itemLevel, mods);
        _last = (key, _version, result);
        return result;
    }

    private Estimate? Compute(string baseMeta, int itemLevel, ItemModRoll[] mods)
    {
        var cutoff = DateTime.UtcNow - MaxAge;
        var league = _entries[^1].League;
        var live = _entries.Where(e => e.Utc >= cutoff && e.League == league).ToList();
        var (market, closest) = Judge(live.Where(e => e.Base == baseMeta && e.ItemLevel == itemLevel && SameMods(ToRolls(e), mods)));
        if (market != null || closest != null)
            return new Estimate(market?.Ex ?? 0, 1, true, market?.Ex ?? 0, market?.Ex ?? 0,
                market?.Loose == true, closest?.Ex ?? 0, closest?.Total ?? 0);

        var mine = RareItemScorer.ValuedMods(baseMeta, mods);
        if (mine.Count < 2) return null;
        var slot = Slot(baseMeta);
        var near = live.Where(e => Slot(e.Base) == slot)
            .GroupBy(e => $"{e.Base}|{e.ItemLevel}|{ModKey(ToRolls(e))}")      // one vote per item, not per search
            .Select(g => Judge(g).Market)
            .Where(e => e is { Loose: false } && Similar(mine, RareItemScorer.ValuedMods(e.Base, ToRolls(e))))
            .Select(e => e!.Ex).OrderBy(x => x).ToList();
        return near.Count == 0 ? null : new Estimate(Median(near), near.Count, false, near[0], near[^1]);
    }

    /// <summary>Comparable price: the same key mods within one tier of each other (one missing key mod can
    /// change the price many times over), and the mods overall ≥80% alike by weight.</summary>
    private static bool Similar(List<RareItemScorer.ValuedMod> a, List<RareItemScorer.ValuedMod> b)
    {
        if (a.Count == 0 || b.Count == 0 || !KeysMatch(a, b) || !KeysMatch(b, a)) return false;
        double shared = 0;
        foreach (var m in a)
            if (b.FindIndex(x => x.Type == m.Type) is >= 0 and var i)
                shared += Math.Min(m.Weight, b[i].Weight) * Math.Abs(b[i].Tier - m.Tier) switch { 0 => 1.0, 1 => 0.9, 2 => 0.6, _ => 0 };
        return shared / Math.Max(a.Sum(m => m.Weight), b.Sum(m => m.Weight)) >= 0.8;
    }

    private static bool KeysMatch(List<RareItemScorer.ValuedMod> a, List<RareItemScorer.ValuedMod> b)
        => a.Where(m => m.Key).All(m => b.Any(x => x.Type == m.Type && Math.Abs(x.Tier - m.Tier) <= 1));

    private static string ModKey(ItemModRoll[] mods) => string.Join(',', mods.Select(m => m.Id + ":" + string.Join('/', m.Values)));

    // "…/Weapons/TwoHandWeapons/Bows/FourBow1" → "…/Weapons/TwoHandWeapons/Bows"
    private static string Slot(string baseMeta) => baseMeta[..Math.Max(0, baseMeta.LastIndexOf('/'))];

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
