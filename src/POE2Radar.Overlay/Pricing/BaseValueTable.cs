namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Normal (white) bases worth picking up at a high item level. poe.ninja doesn't price bases, so these
/// come from a community price sheet ("POE2高价值底材", international realm). Prices in Chaos Orbs, so they
/// follow the Exalted rate; only bases worth at least 5 Chaos are kept. Update the date with the prices.
/// </summary>
public static class BaseValueTable
{
    public const string AsOf = "12.18";
    public const int MinItemLevel = 82;

    private static readonly Dictionary<string, double> ChaosByBase = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tasalian Greaves"] = 33, ["Greatsword"] = 22, ["Sekhema Sandals"] = 20, ["Gold Ring"] = 20,
        ["Warmonger Bow"] = 20, ["Gold Amulet"] = 15, ["Sandsworn Sandals"] = 10, ["Ancestral Tiara"] = 10,
        ["Abyssal Cuirass"] = 8, ["Vile Robe"] = 8, ["Warlord Cuirass"] = 7, ["Solar Amulet"] = 7,
        ["Prismatic Ring"] = 6, ["Warbow"] = 6, ["Storm Dagger"] = 5, ["Honed Dagger"] = 5,
        ["Plate Piercer"] = 5, ["Massive Greathammer"] = 5,
    };

    /// <summary>The sheet's price in Chaos for a white base at this item level, or null. The name may be
    /// the zh-TW client name.</summary>
    public static double? Chaos(string? baseName, int itemLevel)
    {
        if (string.IsNullOrWhiteSpace(baseName) || itemLevel < MinItemLevel) return null;
        if (ChaosByBase.TryGetValue(baseName.Trim(), out var c)) return c;
        return POE2Radar.Core.Game.GameLocale.ItemNameToEnglish(baseName) is { } en
            && ChaosByBase.TryGetValue(en, out c) ? c : null;
    }
}
