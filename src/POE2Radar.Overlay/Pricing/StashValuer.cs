using System.Text.Json;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Adds up the stash's fixed-price items: currency, omens, runes, essences, fragments and the other
/// exchange items poe.ninja prices by name. Items whose value depends on their mods (magic, rare, unique)
/// are left out. Read straight from the game's inventory list (see <see cref="Poe2Live.ReadStashInventories"/>).
/// <para>The game's inventory ids are not stable (the same tab comes back under another id after a zone change),
/// so tabs are matched by what they hold: an item entity seen before, else the same grid size with mostly the
/// same items. A matched tab's snapshot is replaced, never added to. Special tabs (currency, gems, fragments…)
/// each keep their own inventory once opened; the game keeps only the last few normal tabs opened, so normal
/// tabs are collected as the player flips through them.</para>
/// <para>What was read is saved, so a restart starts from it, and a snapshot of every item's count and price is
/// appended to a history file every 5 minutes when a count or price moved, and every 30 minutes otherwise: the
/// dashboard charts the value over time and splits a change into quantity and price.</para>
/// World thread writes, API thread reads: guarded by a lock.
/// </summary>
public sealed class StashValuer
{
    /// <summary><see cref="Fixed"/> = counted in the value (normal rarity or none, as on currency); the others
    /// only help recognise the tab.</summary>
    private readonly record struct Entry(string Name, int Stack, bool Fixed);

    private sealed class Tab
    {
        public int Cols, Rows;
        public bool Normal;
        public string? Name;   // the tab's name, once it was seen selected
        public nint Ptr;       // the game inventory it was last read from
        public DateTime Seen;  // when it was last read from the game
        public Dictionary<nint, Entry> Items = new();
    }

    /// <summary>One history point: when, the divine rate then, and per item [count, unit price in ex] at that time.</summary>
    public sealed record Snapshot(DateTime Utc, double ExPerDivine, Dictionary<string, double[]> Items);

    private sealed record SavedTab(int Cols, int Rows, bool Normal, Dictionary<string, int> Fixed, Dictionary<string, int> Other, string? Name = null, DateTime Seen = default);
    private sealed record Saved(int Version, List<SavedTab> Tabs);
    private const int SavedVersion = 2;

    private readonly object _gate = new();
    private readonly List<Tab> _tabs = new();
    private readonly List<Snapshot> _history = new();
    private readonly string? _cachePath, _historyPath;
    private DateTime _nextScanUtc = DateTime.MinValue, _lastSnapUtc = DateTime.MinValue, _quietUntilUtc = DateTime.MinValue;
    private string _lastSnapKey = "", _savedKey = "";
    private nint _nextRestoredKey = -1;   // restored items have no entity: negative keys keep them apart

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static readonly TimeSpan MinSnapGap = TimeSpan.FromMinutes(5), MaxSnapGap = TimeSpan.FromMinutes(30),
        QuietAfterClear = TimeSpan.FromMinutes(10);
    private const double SameTabLikeness = 0.5, CopyLikeness = 0.85, NameTabLikeness = 0.2;
    private const int MinCopyNames = 3;
    private Poe2Live.StashTabView? _lastView;

    public StashValuer(string? configDir = null)
    {
        if (configDir == null) return;
        _cachePath = Path.Combine(configDir, "stash_cache.json");
        // v2: the first history counted tabs that came back under a new id twice; its points are dropped.
        // v3: v2 counted one tab several times when the game showed it at another grid size; its points are dropped.
        _historyPath = Path.Combine(configDir, "stash_history_v3.ndjson");
        try
        {
            if (File.Exists(_cachePath) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_cachePath)) is { Version: SavedVersion, Tabs: { } tabs })
                foreach (var t in tabs)
                {
                    var tab = new Tab { Cols = t.Cols, Rows = t.Rows, Normal = t.Normal, Name = t.Name, Seen = t.Seen };
                    foreach (var (name, n) in t.Fixed ?? new()) tab.Items[_nextRestoredKey--] = new Entry(name, n, true);
                    foreach (var (name, n) in t.Other ?? new()) tab.Items[_nextRestoredKey--] = new Entry(name, n, false);
                    _tabs.Add(tab);
                }
            if (File.Exists(_historyPath))
                foreach (var line in File.ReadLines(_historyPath))
                    try { if (JsonSerializer.Deserialize<Snapshot>(line) is { Items: not null } x) _history.Add(x); }
                    catch (JsonException) { }
            if (_history.Count > 0) _lastSnapUtc = _history[^1].Utc;
            DropCopies();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public void Clear()
    {
        lock (_gate) { _tabs.Clear(); _quietUntilUtc = DateTime.UtcNow + QuietAfterClear; }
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

    /// <summary>0–1: how much two tabs hold the same items, by name and count.</summary>
    private static double Likeness(Dictionary<nint, Entry> a, Dictionary<nint, Entry> b)
    {
        var ca = a.Values.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack));
        var cb = b.Values.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack));
        double both = 0, any = 0;
        foreach (var n in ca.Keys.Union(cb.Keys))
        {
            var (x, y) = (ca.GetValueOrDefault(n), cb.GetValueOrDefault(n));
            both += Math.Min(x, y); any += Math.Max(x, y);
        }
        return any > 0 ? both / any : 0;
    }

    /// <summary>Record the stash inventories now in memory. <paramref name="view"/> is the tab on screen, when
    /// the stash is open: its name then identifies the stored tab for that inventory, whatever its id.</summary>
    public void Observe(List<Poe2Live.StashInventory> invs, Poe2Live.StashTabView? view = null)
    {
        if (invs.Count == 0) return;
        static Dictionary<nint, Entry> Named(IEnumerable<Poe2Live.StashItem> items)
        {
            var d = new Dictionary<nint, Entry>();
            foreach (var s in items)
                if (s.Name is { Length: > 0 } name)
                    d[s.Item] = new Entry(name, Math.Max(1, s.Stack), s.Rarity is Poe2Live.Rarity.Normal or Poe2Live.Rarity.NonMonster);
            return d;
        }
        // What the game holds now: each special inventory, and each normal-tab inventory (the game keeps the last
        // few normal tabs opened under negative ids). The same items under two ids are one tab.
        var seen = new List<Tab>();
        void Add(Tab t)
        {
            if (t.Items.Count == 0) return;
            if (seen.FirstOrDefault(s => s.Items.Keys.Any(t.Items.ContainsKey)) is { } dup)
            { foreach (var (k, e) in t.Items) dup.Items[k] = e; dup.Name ??= t.Name; return; }
            seen.Add(t);
        }
        foreach (var inv in invs)
            Add(new Tab { Cols = inv.Cols, Rows = inv.Rows, Normal = inv.Id < 0, Ptr = inv.Ptr, Items = Named(inv.Items),
                Name = view is { } v && v.Inventory == inv.Ptr ? v.Name : null });

        // Trust a name only when the same tab was on screen for two scans in a row: while the player switches tabs
        // the selected button and the page shown can briefly disagree.
        var stableView = view is { } cur && _lastView is { } last && cur == last ? view : null;
        _lastView = view;
        if (stableView == null) foreach (var t in seen) t.Name = null;

        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var matched = new HashSet<Tab>();
            foreach (var t in seen)
            {
                // Grid size and kind are not stable (the same items have been seen in a 53x4 and a 12x12 inventory),
                // so a tab is found by its name when on screen, else by any of these very items, else by content.
                // A name only confirms a match: one read while switching tabs can sit on the wrong tab, and matching by
                // it alone replaced that tab's items with another tab's.
                bool NameFits(Tab s) => s.Name == null || t.Name == null || s.Name == t.Name;
                var match = _tabs.FirstOrDefault(s => s.Items.Keys.Any(t.Items.ContainsKey))
                    ?? (t.Name != null ? _tabs.FirstOrDefault(s => s.Name == t.Name && !matched.Contains(s)
                        && s.Cols == t.Cols && s.Rows == t.Rows && Likeness(s.Items, t.Items) >= NameTabLikeness) : null)
                    ?? _tabs.Where(s => NameFits(s) && !matched.Contains(s))
                        .Select(s => (Tab: s, Like: Likeness(s.Items, t.Items))).Where(x => x.Like >= SameTabLikeness)
                        .OrderByDescending(x => x.Like).Select(x => x.Tab).FirstOrDefault();
                // A special tab whose contents changed a lot (a currency tab after crafting) is still the one tab of
                // its size, when only one is stored and only one is shown.
                if (match == null && !t.Normal
                    && _tabs.Where(s => !s.Normal && s.Cols == t.Cols && s.Rows == t.Rows && NameFits(s) && !matched.Contains(s)).ToList() is [var only]
                    && seen.Count(s => !s.Normal && s.Cols == t.Cols && s.Rows == t.Rows) == 1)
                    match = only;
                if (match == null) { match = new Tab(); _tabs.Add(match); }
                match.Items = t.Items; match.Ptr = t.Ptr; match.Seen = now;
                match.Cols = t.Cols; match.Rows = t.Rows; match.Normal = t.Normal;
                matched.Add(match);
                if (t.Name != null)
                {
                    match.Name = t.Name;
                    // Another stored tab holding this name got it by mistake; it keeps its items (a real copy of this
                    // tab is dropped below by its contents).
                    foreach (var s in _tabs)
                        if (!ReferenceEquals(s, match) && s.Name == t.Name) s.Name = null;
                }
                // Items that moved here from another tab leave it.
                foreach (var other in _tabs)
                    if (!ReferenceEquals(other, match))
                        foreach (var k in t.Items.Keys) other.Items.Remove(k);
            }
            // A stored copy of a tab just read (same items, under another size or id), not itself on screen now.
            _tabs.RemoveAll(s => !matched.Contains(s) && matched.Any(m => IsCopy(s, m)));
        }
    }

    /// <summary>Two stored tabs holding (almost) the same items are one tab read twice, whatever names they got
    /// (an older build could give a tab the name of the one beside it while switching); tiny tabs (a single
    /// waystone) are left alone, as two real tabs can hold the same one or two things.</summary>
    private static bool IsCopy(Tab a, Tab b)
        => a.Items.Values.Select(e => e.Name).Distinct().Count() >= MinCopyNames
           && b.Items.Values.Select(e => e.Name).Distinct().Count() >= MinCopyNames
           && Likeness(a.Items, b.Items) >= CopyLikeness;

    /// <summary>Drop stored copies, keeping the most recently read (named first).</summary>
    private void DropCopies()
    {
        lock (_gate)
        {
            var keep = new List<Tab>();
            foreach (var t in _tabs.OrderByDescending(t => t.Name != null).ThenByDescending(t => t.Seen))
                if (!keep.Any(k => IsCopy(k, t))) keep.Add(t);
            _tabs.RemoveAll(t => !keep.Contains(t));
        }
    }

    /// <summary>Counted item totals by name, over every tab collected.</summary>
    private Dictionary<string, int> Counts()
    {
        lock (_gate)
            return _tabs.SelectMany(t => t.Items.Values).Where(e => e.Fixed)
                .GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack));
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
        static Dictionary<string, int> Sum(IEnumerable<Entry> e) => e.GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Sum(x => x.Stack));
        lock (_gate)
            saved = new Saved(SavedVersion, _tabs.Where(t => t.Items.Count > 0)
                .Select(t => new SavedTab(t.Cols, t.Rows, t.Normal, Sum(t.Items.Values.Where(e => e.Fixed)), Sum(t.Items.Values.Where(e => !e.Fixed)), t.Name, t.Seen))
                .ToList());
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
        int specialTabs, normalTabs;
        lock (_gate) { specialTabs = _tabs.Count(t => !t.Normal && t.Items.Count > 0); normalTabs = _tabs.Count(t => t.Normal && t.Items.Count > 0); }
        var unpriced = 0;
        var rows = new List<(string Group, string Name, int Count, double Unit)>();
        foreach (var (name, n) in Counts())
        {
            if (Priced(book, name) is not { } pr) { unpriced++; continue; }
            rows.Add((groupOf(pr.Category), GameLocale.ItemName(pr.Name), n, pr.Exalted));
        }
        var total = rows.Sum(r => r.Count * r.Unit);
        List<(string? Name, bool Normal, Dictionary<string, int> Counts)> tabs;
        lock (_gate)
            tabs = _tabs.Where(t => t.Items.Count > 0).Select(t => (t.Name, t.Normal,
                t.Items.Values.Where(e => e.Fixed).GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Sum(e => e.Stack)))).ToList();
        var tabRows = tabs.Select(t => (t.Name, t.Normal, Ex: t.Counts.Sum(kv => Priced(book, kv.Key) is { } pr ? kv.Value * pr.Exalted : 0)))
            .OrderByDescending(t => t.Ex).ToList();
        return new
        {
            specialTabs,
            normalTabs,
            tabs = tabRows.Select(t => new { name = t.Name, normal = t.Normal, totalEx = t.Ex, total = book.Format(t.Ex) }),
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
