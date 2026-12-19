using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Adds up the stash's fixed-price items: currency, omens, runes, essences, fragments and the other
/// exchange items poe.ninja prices by name. Items whose value depends on their mods (magic, rare, unique)
/// are left out. The game only holds the open tab's items, so while recording, every tab the player opens
/// is remembered (one snapshot per tab grid, replaced when the tab is seen again). World thread writes,
/// API thread reads: guarded by a lock.
/// </summary>
public sealed class StashValuer
{
    private readonly record struct Entry(nint Item, string Name, int Stack);

    private readonly object _gate = new();
    private readonly Dictionary<nint, List<Entry>> _tabs = new();
    private readonly Dictionary<nint, nint> _tabOf = new();   // item → grid it was last seen in
    private DateTime _nextScanUtc = DateTime.MinValue;

    public bool Recording { get; private set; }

    public void Start() { lock (_gate) Recording = true; }
    public void Stop() { lock (_gate) Recording = false; }
    public void Clear() { lock (_gate) { _tabs.Clear(); _tabOf.Clear(); } }

    /// <summary>True when a scan is due (recording, and the throttle elapsed).</summary>
    public bool Due()
    {
        if (!Recording) return false;
        var now = DateTime.UtcNow;
        if (now < _nextScanUtc) return false;
        _nextScanUtc = now.AddMilliseconds(400);
        return true;
    }

    /// <summary>Record the items now shown. Only fixed-price candidates are kept (normal rarity, or no
    /// rarity at all as on currency, with a name); pricing happens when the summary is read, so it follows poe.ninja's refreshes.</summary>
    public void Observe(IReadOnlyList<Poe2Live.ShownItem> shown)
    {
        if (shown.Count == 0) return;
        lock (_gate)
        {
            if (!Recording) return;
            foreach (var g in shown.GroupBy(s => s.Grid))
            {
                var list = new List<Entry>();
                foreach (var s in g)
                {
                    if (s.Rarity is not (Poe2Live.Rarity.Normal or Poe2Live.Rarity.NonMonster) || s.Name is not { Length: > 0 } name) continue;
                    list.Add(new Entry(s.Item, name, Math.Max(1, s.Stack)));
                }
                // An item that moved from another tab leaves that tab's snapshot.
                foreach (var e in list)
                    if (_tabOf.TryGetValue(e.Item, out var old) && old != g.Key && _tabs.TryGetValue(old, out var ol))
                        ol.RemoveAll(x => x.Item == e.Item);
                if (_tabs.TryGetValue(g.Key, out var prev))
                    foreach (var e in prev) _tabOf.Remove(e.Item);
                if (list.Count == 0) { _tabs.Remove(g.Key); continue; }
                _tabs[g.Key] = list;
                foreach (var e in list) _tabOf[e.Item] = g.Key;
            }
        }
    }

    /// <summary>Dashboard summary: total, then per category the items with count, unit price and total.</summary>
    public object Summary(PriceBook book, Func<string, string> groupOf)
    {
        List<Entry> all;
        int tabs;
        bool recording;
        lock (_gate)
        {
            all = _tabs.Values.SelectMany(t => t).ToList();
            tabs = _tabs.Count(t => t.Value.Count > 0);
            recording = Recording;
        }
        var unpriced = 0;
        var rows = new List<(string Group, string Name, int Count, double Unit)>();
        foreach (var byName in all.GroupBy(e => e.Name))
        {
            var p = book.TryByName(byName.Key);
            if (p is not { } pr || pr.Category.StartsWith("Unique", StringComparison.Ordinal)
                || pr.Category == "PrecursorTablets" || pr.Exalted <= 0)
            { unpriced++; continue; }
            rows.Add((groupOf(pr.Category), GameLocale.ItemName(pr.Name), byName.Sum(e => e.Stack), pr.Exalted));
        }
        var total = rows.Sum(r => r.Count * r.Unit);
        return new
        {
            recording,
            tabs,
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
}
