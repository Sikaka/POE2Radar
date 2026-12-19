using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Adds up the stash's fixed-price items: currency, omens, runes, essences, fragments and the other
/// exchange items poe.ninja prices by name. Items whose value depends on their mods (magic, rare, unique)
/// are left out. Read straight from the game's inventory list (see <see cref="Poe2Live.ReadStashInventories"/>):
/// each special tab (currency, gems, fragments…) keeps its own inventory once opened, so its snapshot is
/// replaced on every scan; normal tabs share the inventories of the tab on screen, so their items are
/// collected as the player flips through them and stay until Clear. World thread writes, API thread reads.
/// </summary>
public sealed class StashValuer
{
    private readonly record struct Entry(string Name, int Stack);

    private readonly object _gate = new();
    private readonly Dictionary<int, Dictionary<nint, Entry>> _special = new();
    private readonly Dictionary<nint, Entry> _normal = new();
    private DateTime _nextScanUtc = DateTime.MinValue;

    public void Clear() { lock (_gate) { _special.Clear(); _normal.Clear(); } _nextScanUtc = DateTime.MinValue; }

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
            foreach (var (item, e) in Keep(invs.Where(kv => kv.Key < 0).SelectMany(kv => kv.Value)))
                _normal[item] = e;
            // An item now in a special tab is no longer in a normal one.
            foreach (var tab in _special.Values)
                foreach (var item in tab.Keys) _normal.Remove(item);
        }
    }

    /// <summary>Dashboard summary: total, then per category the items with count, unit price and total.</summary>
    public object Summary(PriceBook book, Func<string, string> groupOf)
    {
        var all = new Dictionary<nint, Entry>();
        int specialTabs, normalItems;
        lock (_gate)
        {
            foreach (var (item, e) in _normal) all[item] = e;
            foreach (var tab in _special.Values)
                foreach (var (item, e) in tab) all[item] = e;
            specialTabs = _special.Count(t => t.Value.Count > 0);
            normalItems = _normal.Count;
        }
        var unpriced = 0;
        var rows = new List<(string Group, string Name, int Count, double Unit)>();
        foreach (var byName in all.Values.GroupBy(e => e.Name))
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
}
