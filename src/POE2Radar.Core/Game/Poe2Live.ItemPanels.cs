using System.Diagnostics;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    public readonly record struct ItemModInfo(string ModId, IReadOnlyList<int> Values, IReadOnlyList<string> TranslatedLines);
    public readonly record struct ItemDetails(nint ItemAddr, Rarity Rarity, bool Identified, string Metadata,
        string? BaseName, int Sockets, IReadOnlyList<ItemModInfo> Mods);
    public readonly record struct UiItemSlot(UiItemPanelKind Panel, nint Element, ItemDetails Item, float X, float Y, float W, float H);

    // Reuse the shared current item-slot offsets and inspection reader (PR #17).
    public IReadOnlyList<UiItemSlot> ReadOpenItemPanels(nint inGameState, float winW, float winH, CancellationToken ct = default)
    {
        var root = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (root == 0 || winW <= 0 || winH <= 0) return [];
        var watch = Stopwatch.StartNew();
        var queue = new Queue<nint>();
        var visited = new HashSet<nint>();
        var texts = new Dictionary<nint, string>();
        var children = new Dictionary<nint, List<nint>>();
        var slots = new Dictionary<nint, List<(nint Element, nint Item)>>();
        var visibleElements = new List<nint>();
        queue.Enqueue(root);
        while (queue.Count > 0 && visited.Count < 6000 && watch.ElapsedMilliseconds < 250 && !ct.IsCancellationRequested)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            if (el != root && (Ptr(el + Poe2.UiElement.Self) != el || !IsVisible(el))) continue;
            if (el != root) visibleElements.Add(el);
            var text = ReadStdWString(el + Poe2.UiElement.Text).Trim();
            if (text.Length is > 0 and <= 80) texts[el] = text;
            if (!ChildSpan(el, out var first, out var count) || count > 512) continue;
            var kids = children[el] = new List<nint>((int)count);
            for (var i = 0; i < count && queue.Count < 6000; i++)
            {
                var child = Ptr(first + (nint)(i * 8));
                if (child == 0) continue;
                kids.Add(child);
                queue.Enqueue(child);
            }
        }
        // Most scans run while gameplay UI alone is open. Skip the item-offset probes in that case.
        if (!texts.Values.Any(UiItemPanelClassifier.IsPotentialPanelLabel)) return [];
        foreach (var el in visibleElements)
        {
            if (ct.IsCancellationRequested || watch.ElapsedMilliseconds >= 300) break;
            var item = TileItem(el);
            if (item == 0) continue;
            var parent = Ptr(el + Poe2.UiElement.Parent);
            if (parent == 0) continue;
            if (!slots.TryGetValue(parent, out var items)) slots[parent] = items = new();
            items.Add((el, item));
        }

        var result = new List<UiItemSlot>();
        var itemCache = new Dictionary<nint, ItemDetails>();
        foreach (var (grid, group) in slots)
        {
            if (ct.IsCancellationRequested || watch.ElapsedMilliseconds >= 400 || result.Count >= 256) break;
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cur = grid;
            for (var up = 0; cur != 0 && cur != root && up < 6; cur = Ptr(cur + Poe2.UiElement.Parent), up++)
            {
                if (texts.TryGetValue(cur, out var own)) labels.Add(own);
                if (!children.TryGetValue(cur, out var kids)) continue;
                foreach (var child in kids)
                {
                    if (texts.TryGetValue(child, out var label)) labels.Add(label);
                    if (children.TryGetValue(child, out var grandkids))
                        foreach (var g in grandkids)
                            if (texts.TryGetValue(g, out var caption)) labels.Add(caption);
                }
            }
            if (labels.Count == 0) continue;
            var rects = new List<(nint Element, nint Item, float X, float Y, float W, float H)>();
            foreach (var (el, item) in group.Take(256))
                if (TryUiElementRect(el, winW, winH, out var x, out var y, out var w, out var h) &&
                    float.IsFinite(w) && float.IsFinite(h) && w > 2 && h > 2 &&
                    x >= 0 && y >= 0 && x + w <= winW && y + h <= winH)
                    rects.Add((el, item, x, y, w, h));
            if (rects.Count == 0) continue;
            var left = rects.Min(r => r.X);
            var top = rects.Min(r => r.Y);
            var width = rects.Max(r => r.X + r.W) - left;
            var height = rects.Max(r => r.Y + r.H) - top;
            var kind = UiItemPanelClassifier.Classify(labels.ToArray(), left, top, width, height, rects.Count, winW, winH);
            if (kind == UiItemPanelKind.Unknown) continue;
            foreach (var r in rects)
            {
                if (ct.IsCancellationRequested || watch.ElapsedMilliseconds >= 400 || result.Count >= 256) break;
                if (!itemCache.TryGetValue(r.Item, out var details))
                {
                    var metadata = ReadMetadata(r.Item);
                    if (!metadata.StartsWith("Metadata/Items/", StringComparison.Ordinal)) continue;
                    var (rarity, _, identified, name) = ReadIdentityFromItem(r.Item);
                    var inspection = InspectItem(r.Item, identified);
                    var mods = inspection?.Affixes.Select(a => new ItemModInfo(a.Id, a.Values,
                        ItemModTranslator.Shared.RenderMod(a.Id, a.Values))).ToArray() ?? [];
                    details = new ItemDetails(r.Item, rarity, identified, metadata, name, inspection?.SocketCount ?? 0, mods);
                    itemCache[r.Item] = details;
                }
                result.Add(new UiItemSlot(kind, r.Element, details, r.X, r.Y, r.W, r.H));
            }
        }
        return result;
    }

    /// <summary>Cheap read-only stale-slot check before drawing a cached highlight.</summary>
    public bool ItemSlotStillVisible(nint el, nint item)
    {
        if (el == 0 || item == 0 || Ptr(el + Poe2.UiElement.Self) != el ||
            (Ptr(el + Poe2.Ritual.TileSlotItem) != item && Ptr(el + Poe2.Ritual.AlternateTileSlotItem) != item)) return false;
        var cur = el;
        for (var depth = 0; cur != 0 && depth < 16; depth++)
        {
            if (!IsVisible(cur)) return false;
            var parent = Ptr(cur + Poe2.UiElement.Parent);
            if (parent == cur) return true;
            cur = parent;
        }
        return cur == 0;
    }
}
