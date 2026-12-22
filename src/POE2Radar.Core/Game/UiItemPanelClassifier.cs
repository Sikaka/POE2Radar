namespace POE2Radar.Core.Game;

/// <summary>Identifies which external item-holding panel an open UI grid belongs to.</summary>
public enum UiItemPanelKind
{
    Unknown = 0,
    Npc = 1,
    Stash = 2,
    Inventory = 3,
}

/// <summary>
/// Classifies visible PoE2 item-slot grids into <see cref="UiItemPanelKind"/> using shared window
/// labels and screen geometry so player inventory, equipment, flask bar, and Ritual tribute shops
/// are never highlighted as NPC vendor or Stash slots.
/// </summary>
public static class UiItemPanelClassifier
{
    private static readonly string[] RitualKeywords =
    [
        "Rituals Remaining",
        "tribute to the king",
        "Tribute:",
        "Defer",
        "Currency Exchange",
        "Trade with",
    ];

    private static readonly string[] StashKeywords =
    [
        "Guild Stash",
        "Stash Tabs",
        "Stash",
        "Affinity",
        "倉庫",   // zh-TW client: 倉庫 / 公會倉庫
    ];

    private static readonly string[] NpcKeywords =
    [
        "Purchase Items",
        "Purchase",
        "Buy Items",
        "Vendor",
        "Gambling",
    ];

    internal static bool IsPotentialPanelLabel(string text, bool includeInventory = false) =>
        ContainsAny([text], StashKeywords) || ContainsAny([text], NpcKeywords) ||
        (includeInventory && IsInventoryTitle(text));

    private static bool IsInventoryTitle(string text) =>
        text.Equals("Inventory", StringComparison.OrdinalIgnoreCase) || text == "背包";   // zh-TW client

    public static UiItemPanelKind Classify(
        IReadOnlyList<string>? windowTexts,
        float gridX,
        float gridY,
        float gridW,
        float gridH,
        int slotCount,
        float winW,
        float winH,
        bool inventoryGrid = false)
    {
        if (slotCount <= 0 || winW <= 0f || winH <= 0f || !float.IsFinite(gridX) || !float.IsFinite(gridY) ||
            !float.IsFinite(gridW) || !float.IsFinite(gridH) || gridW <= 0 || gridH <= 0 || gridX < 0 || gridY < 0)
            return UiItemPanelKind.Unknown;

        // Inventory valuation requires an actual multi-cell grid and inventory caption; equipped
        // gear and other right-hand panels must not contribute to the backpack total.
        if (gridX >= winW * 0.48f)
            return inventoryGrid && windowTexts?.Any(IsInventoryTitle) == true
                ? UiItemPanelKind.Inventory : UiItemPanelKind.Unknown;

        // Reject bottom-HUD strips such as the flask bar or charm strip.
        if (slotCount < 4 && gridH < winH * 0.14f && gridY >= winH * 0.68f)
            return UiItemPanelKind.Unknown;

        if (windowTexts is not { Count: > 0 })
            return UiItemPanelKind.Unknown;

        if (ContainsAny(windowTexts, RitualKeywords))
            return UiItemPanelKind.Unknown;

        var hasStash = ContainsAny(windowTexts, StashKeywords);
        var hasNpc = ContainsAny(windowTexts, NpcKeywords);
        if (!hasStash && !hasNpc)
            return UiItemPanelKind.Unknown;

        if (hasStash) return UiItemPanelKind.Stash;
        return UiItemPanelKind.Npc;
    }

    private static bool ContainsAny(IReadOnlyList<string> texts, string[] keywords)
    {
        for (var i = 0; i < texts.Count; i++)
        {
            var t = texts[i];
            if (string.IsNullOrWhiteSpace(t)) continue;
            for (var k = 0; k < keywords.Length; k++)
                if (t.Contains(keywords[k], StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }
}
