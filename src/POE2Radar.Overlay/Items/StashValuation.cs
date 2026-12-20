using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Pricing;

namespace POE2Radar.Overlay.Items;

public sealed record SlotValueLabel(float X, float Y, float W, float H, string Text, bool Highlight, PriceTier Tier = PriceTier.None);
public sealed record StashValueRow(string Name, int Stack, double Exalted, string Value, bool LowConfidence);
public sealed record StashValuePanel(UiItemPanelKind Panel, double Exalted, string Total, int Priced, int Items,
    bool Complete, int LowConfidence, IReadOnlyList<StashValueRow> Top, float AnchorX, float AnchorY);
public sealed record StashValueSnapshot(IReadOnlyList<SlotValueLabel> Labels, IReadOnlyList<StashValuePanel> Panels)
{
    public static readonly StashValueSnapshot Empty = new([], []);
    public bool Open => Panels.Count > 0;
}

/// <summary>Build market estimates from visible item identities and fresh stack counts. No game access.</summary>
public static class StashValuation
{
    public sealed record PanelResult(StashValuePanel Panel, IReadOnlyList<SlotValueLabel> Labels,
        Poe2Live.UiItemSlot First, Poe2Live.UiItemSlot Last);

    public static IReadOnlyList<PanelResult> Build(Poe2Live.ItemPanelScan scan, StashValueSettings cfg,
        Func<Poe2Live.ItemDetails, PriceResult?> price, Func<double, string> format, int minQuantity,
        Func<double, string?, bool, PriceTier>? classifyTier = null)
    {
        var results = new List<PanelResult>();
        var distinct = scan.Slots.Where(s => s.InViewport && (s.Panel == UiItemPanelKind.Stash ||
            cfg.IncludeInventory && s.Panel == UiItemPanelKind.Inventory))
            .OrderBy(s => s.W * s.H).DistinctBy(s => s.Item.ItemAddr);
        foreach (var group in distinct.GroupBy(s => s.Panel).OrderBy(g => g.Key))
        {
            var slots = group.ToArray();
            var rows = new List<StashValueRow>();
            var labels = new List<SlotValueLabel>();
            foreach (var slot in slots)
            {
                if (price(slot.Item) is not { } entry || !double.IsFinite(entry.Exalted) || entry.Exalted <= 0) continue;
                var stack = Math.Max(1, slot.Item.Stack);
                var total = entry.Exalted * stack;
                if (!double.IsFinite(total)) continue;
                var thin = entry.Thin(minQuantity);
                var value = format(total) + (thin ? "?" : "");
                rows.Add(new(entry.Name, stack, total, value, thin));
                if (cfg.ShowSlotLabels && total >= cfg.MinLabelEx)
                {
                    var tier = classifyTier?.Invoke(total, value, thin) ?? PriceTier.None;
                    labels.Add(new(slot.X, slot.Y, slot.W, slot.H, value, total >= cfg.HighlightMinEx && !thin, tier));
                }
            }
            var ex = rows.Sum(r => r.Exalted);
            var anchorX = group.Key == UiItemPanelKind.Stash ? slots.Max(s => s.X + s.W) + 8f : slots.Min(s => s.X) - 8f;
            var panel = new StashValuePanel(group.Key, ex, format(ex), rows.Count, slots.Length, scan.Complete,
                rows.Count(r => r.LowConfidence), rows.OrderByDescending(r => r.Exalted).Take(cfg.TopCount).ToArray(), anchorX,
                slots.Min(s => s.Y));
            results.Add(new(panel, labels, slots[0], slots[^1]));
        }
        return results;
    }
}
