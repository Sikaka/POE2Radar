using System.Text.Json;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Adds up the stash's fixed-price items: currency, omens, runes, essences, fragments and the other
/// exchange items poe.ninja prices by name. Items whose value depends on their mods (magic, rare, unique)
/// are left out. Read straight from the game's inventory list (see <see cref="Poe2Live.ReadStashInventories"/>):
/// each special tab (currency, gems, fragments…) keeps its own inventory once opened, so its snapshot is
/// replaced on every scan; normal tabs share the inventories of the tab on screen, so their items are
/// collected as the player flips through them and stay until Clear.
/// <para>What was read is saved, so a restart starts from it, and a snapshot of every item's count and price is
/// appended to a history file every 5 minutes when a count or price moved, and every 30 minutes otherwise: the
/// dashboard charts the value over time and splits a change into quantity and price.</para>
/// World thread writes, API thread reads: guarded by a lock.
/// </summary>
public sealed class StashValuer
{
    private readonly record struct Entry(string Name, int Stack);

    /// <summary>One history point: when, the divine rate then, and per item [count, unit price in ex] at that time.</summary>
    public sealed record Snapshot(DateTime Utc, double ExPerDivine, Dictionary<string, double[]> Items);

    private sealed record Saved(Dictionary<int, Dictionary<string, int>> Special, Dictionary<string, int> Normal);

    private readonly object _gate = new();
    private readonly Dictionary<int, Dictionary<nint, Entry>> _special = new();
    private readonly Dictionary<nint, Entry> _normal = new();
    private readonly List<Snapshot> _history = new();
    private readonly string? _cachePath, _historyPath;
    private DateTime _nextScanUtc = DateTime.MinValue, _lastSnapUtc = DateTime.MinValue, _quietUntilUtc = DateTime.MinValue;
    private string _lastSnapKey = "", _savedKey = "";
    private nint _nextRestoredKey = -1;   // restored items have no entity: negative keys keep them apart

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static readonly TimeSpan MinSnapGap = TimeSpan.FromMinutes(5), MaxSnapGap = TimeSpan.FromMinutes(30),
        QuietAfterClear = TimeSpan.FromMinutes(10);

    public StashValuer(string? configDir = null)
    {
        if (configDir == null) return;
        _cachePath = Path.Combine(configDir, "stash_cache.json");
        _historyPath = Path.Combine(configDir, "stash_history.ndjson");
        try
        {
            if (File.Exists(_cachePath) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_cachePath)) is { } s)
            {
                foreach (var (id, items) in s.Special ?? new())
                    _special[id] = items.ToDictionary(_ => _nextRestoredKey--, kv => new Entry(kv.Key, kv.Value));
                foreach (var (name, n) in s.Normal ?? new()) _normal[_nextRestoredKey--] = new Entry(name, n);
            }
            if (File.Exists(_historyPath))
                foreach (var line in File.ReadLines(_historyPath))
                    try { if (JsonSerializer.Deserialize<Snapshot>(line) is { Items: not null } x) _history.Add(x); }
                    catch (JsonException) { }
            if (_history.Count > 0) _lastSnapUtc = _history[^1].Utc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public void Clear()
    {
        lock (_gate) { _special.Clear(); _normal.Clear(); _quietUntilUtc = DateTime.UtcNow + QuietAfterClear; }
        _nextScanUtc = DateTime.MinValue;
    }

    /// <summary>True every few seconds: the scan reads every stash cell the game holds.</summary>
    public bool Due()
    {
        var now = DateTime.UtcNow;
        if (now < _nextScanUtc) return false;
        _nextScanUtc = now.AddSeconds(2);
        return true;
    }

    /// <summary>Record the stash inventories now in memory. Only fixed-price candidates are kept (normal
    /// rarity, or none at all as on currency, with a name); pricing happens when the summary is read.</summary>
    public void Observe(Dictionary<int, List<Poe2Live.StashItem>> invs)
    {
        if (invs.Count == 0) return;
        static Dictionary<nint, Entry> Keep(IEnumerable<Poe2Live.StashItem> items)
        {
            var d = new Dictionary<nint, Entry>();
            foreach (var s in items)
                if (s.Rarity is Poe2Live.Rarity.Normal or Poe2Live.Rarity.NonMonster && s.Name is { Length: > 0 } name)
                    d[s.Item] = new Entry(name, Math.Max(1, s.Stack));
            return d;
        }
        lock (_gate)
        {
            foreach (var (id, items) in invs)
                if (id > 0) _special[id] = Keep(items);
            var normal = Keep(invs.Where(kv => kv.Key < 0).SelectMany(kv => kv.Value));
            if (normal.Count > 0)
            {
                // Restored normal-tab items stand in for tabs not flipped through yet; once the game shows a normal
                // tab, those of its items it now holds replace them by name.
                var shownNames = normal.Values.Select(e => e.Name).ToHashSet();
                foreach (var k in _normal.Where(kv => kv.Key < 0 && shownNames.Contains(kv.Value.Name)).Select(kv => kv.Key).ToList())
                    _normal.Remove(k);
                foreach (var (item, e) in normal) _normal[item] = e;
            }
            // An item now in a special tab is no longer in a normal one.
            foreach (var tab in _special.Values)
                foreach (var item in tab.Keys) _normal.Remove(item);
        }
    }

    /// <summary>Item counts by name (everything collected, one count per entity).</summary>
    private Dictionary<string, int> Counts()
    {
        var all = new Dictionary<nint, Entry>();
        lock (_gate)
        {
            foreach (var (item, e) in _normal) all[item] = e;
            foreach (var tab in _special.Values)
                foreach (var (item, e) in tab) all[item] = e;
        }
        return all.Values.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack));
    }

    /// <summary>A priced fixed-price item, or null (unknown, unique, tablet, or no price).</summary>
    private static PriceResult? Priced(PriceBook book, string name)
        => book.TryByName(name) is { } pr && !pr.Category.StartsWith("Unique", StringComparison.Ordinal)
           && pr.Category != "PrecursorTablets" && pr.Exalted > 0 ? pr : null;

    /// <summary>World thread: save what was read when it changed, and append a history snapshot when due.</summary>
    public void Persist(PriceBook book)
    {
        if (_cachePath == null) return;
        var now = DateTime.UtcNow;
        Saved saved;
        lock (_gate)
            saved = new Saved(_special.ToDictionary(kv => kv.Key, kv => kv.Value.Values.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack))),
                _normal.Values.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack)));
        var key = JsonSerializer.Serialize(saved, Json);
        if (key != _savedKey)
        {
            try { File.WriteAllText(_cachePath, key); _savedKey = key; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        if (!book.IsLoaded || book.ExPerDivine <= 0 || now < _quietUntilUtc) return;
        var counts = Counts();
        if (counts.Count == 0) return;
        var since = now - _lastSnapUtc;
        if (since < MinSnapGap) return;
        var items = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var (name, n) in counts)
            if (Priced(book, name) is { } pr) items[name] = [n, Math.Round(pr.Exalted, 4)];
        if (items.Count == 0) return;
        // Every 5 minutes, unless nothing (count or price) moved since the last one: that would repeat it.
        var snapKey = string.Join(";", items.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value[0]}@{kv.Value[1]}"))
            + "|" + Math.Round(book.ExPerDivine, 2);
        if (snapKey == _lastSnapKey && since < MaxSnapGap) return;
        var snap = new Snapshot(now, book.ExPerDivine, items);
        lock (_gate) _history.Add(snap);
        _lastSnapUtc = now; _lastSnapKey = snapKey;
        try { File.AppendAllText(_historyPath!, JsonSerializer.Serialize(snap, Json) + "\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Dashboard summary: total, then per category the items with count, unit price and total.
    /// <paramref name="groupOf"/> maps a poe.ninja category to the category label shown.</summary>
    public object Summary(PriceBook book, Func<string, string> groupOf)
    {
        int specialTabs, normalItems;
        lock (_gate) { specialTabs = _special.Count(t => t.Value.Count > 0); normalItems = _normal.Count; }
        var unpriced = 0;
        var rows = new List<(string Group, string Name, int Count, double Unit)>();
        foreach (var (name, n) in Counts())
        {
            if (Priced(book, name) is not { } pr) { unpriced++; continue; }
            rows.Add((groupOf(pr.Category), GameLocale.ItemName(pr.Name), n, pr.Exalted));
        }
        var total = rows.Sum(r => r.Count * r.Unit);
        return new
        {
            specialTabs,
            normalItems,
            loaded = book.IsLoaded,
            totalEx = total,
            total = book.Format(total),
            unpriced,
            groups = rows.GroupBy(r => r.Group)
                .Select(g => new
                {
                    group = g.Key,
                    totalEx = g.Sum(r => r.Count * r.Unit),
                    total = book.Format(g.Sum(r => r.Count * r.Unit)),
                    share = total > 0 ? g.Sum(r => r.Count * r.Unit) / total : 0,
                    items = g.OrderByDescending(r => r.Count * r.Unit).Select(r => new
                    {
                        name = r.Name, count = r.Count, unit = book.Format(r.Unit), total = book.Format(r.Count * r.Unit),
                    }),
                })
                .OrderByDescending(g => g.totalEx),
        };
    }

    /// <summary>History for the chart over the last <paramref name="days"/> (0 = all), values in Divine at each
    /// snapshot's own rate, and what changed from its first to its last point: by category, by item, and the
    /// total split into quantity (count change at today's price) and price (the rest).</summary>
    public object History(double days, Func<string, string?> groupOfName, Func<string, string> itemName)
    {
        List<Snapshot> hist;
        lock (_gate) hist = _history.ToList();
        var from = days > 0 ? DateTime.UtcNow.AddDays(-days) : DateTime.MinValue;
        var pts = hist.Where(s => s.Utc >= from && s.ExPerDivine > 0).ToList();
        // A long range keeps the chart light: at most ~400 points, the last of each bucket.
        if (pts.Count > 400)
        {
            var step = (pts[^1].Utc - pts[0].Utc).TotalSeconds / 400;
            pts = pts.GroupBy(s => (long)((s.Utc - pts[0].Utc).TotalSeconds / step)).Select(g => g.Last()).ToList();
        }
        static double Div(Snapshot s, Func<KeyValuePair<string, double[]>, bool> pick)
            => s.Items.Where(pick).Sum(kv => kv.Value[0] * kv.Value[1]) / s.ExPerDivine;
        var points = pts.Select(s => new
        {
            t = s.Utc,
            div = Div(s, _ => true),
            groups = s.Items.GroupBy(kv => groupOfName(kv.Key) ?? "Other")
                .ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value[0] * kv.Value[1]) / s.ExPerDivine),
        }).ToList();
        if (pts.Count < 2) return new { points, change = (object?)null };

        var (a, b) = (pts[0], pts[^1]);
        double Count(Snapshot s, string n) => s.Items.TryGetValue(n, out var v) ? v[0] : 0;
        double ValueDiv(Snapshot s, string n) => s.Items.TryGetValue(n, out var v) ? v[0] * v[1] / s.ExPerDivine : 0;
        double UnitDiv(Snapshot s, string n) => s.Items.TryGetValue(n, out var v) ? v[1] / s.ExPerDivine : 0;
        var names = a.Items.Keys.Union(b.Items.Keys).ToList();
        // Quantity effect: the count change at the end price (start price for items gone by the end).
        double Qty(string n) => (Count(b, n) - Count(a, n)) * (b.Items.ContainsKey(n) ? UnitDiv(b, n) : UnitDiv(a, n));
        var totalA = Div(a, _ => true); var totalB = Div(b, _ => true);
        var qty = names.Sum(Qty);
        var items = names.Select(n => new { n, d = ValueDiv(b, n) - ValueDiv(a, n), q = Qty(n) })
            .Where(x => Math.Abs(x.d) >= 0.005).OrderByDescending(x => Math.Abs(x.d)).Take(12)
            .Select(x => new
            {
                name = itemName(x.n), group = groupOfName(x.n) ?? "Other",
                countFrom = Count(a, x.n), countTo = Count(b, x.n), deltaDiv = x.d, qtyDiv = x.q, priceDiv = x.d - x.q,
            });
        var groups = names.GroupBy(n => groupOfName(n) ?? "Other").Select(g => new
        {
            group = g.Key, fromDiv = g.Sum(n => ValueDiv(a, n)), toDiv = g.Sum(n => ValueDiv(b, n)),
            qtyDiv = g.Sum(Qty),
        }).Select(g => new { g.group, g.fromDiv, g.toDiv, deltaDiv = g.toDiv - g.fromDiv, g.qtyDiv, priceDiv = g.toDiv - g.fromDiv - g.qtyDiv })
            .Where(g => Math.Abs(g.deltaDiv) >= 0.005 || g.toDiv >= 0.005).OrderByDescending(g => Math.Abs(g.deltaDiv));
        return new
        {
            points,
            change = new
            {
                from = a.Utc, to = b.Utc, fromDiv = totalA, toDiv = totalB, deltaDiv = totalB - totalA,
                qtyDiv = qty, priceDiv = totalB - totalA - qty, groups, items,
            },
        };
    }
}
