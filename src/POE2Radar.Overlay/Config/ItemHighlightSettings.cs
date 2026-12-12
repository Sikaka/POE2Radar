using System.Text.RegularExpressions;

namespace POE2Radar.Overlay.Config;

/// <summary>
/// A single highlight rule for open NPC vendor or Stash item slots. Matched items receive a colored
/// border and short badge directly on the overlay without touching game memory or sending input.
/// </summary>
public sealed class ItemHighlightRule
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    /// <summary>Target panel scope: <c>"Both"</c>, <c>"Npc"</c>, or <c>"Stash"</c>.</summary>
    public string Scope { get; set; } = "Both";

    public string Color { get; set; } = "#FFD926";

    /// <summary>Substrings/globs matched against item metadata path or base type name. Empty = any item.</summary>
    public List<string> ItemTypes { get; set; } = new();

    /// <summary>Rarity names (<c>"Normal"</c>, <c>"Magic"</c>, <c>"Rare"</c>, <c>"Unique"</c>). Empty = any rarity.</summary>
    public List<string> Rarities { get; set; } = new();

    /// <summary>
    /// OR-separated mod clauses; <c>+</c> inside a clause requires ALL terms on the same item.
    /// Each term supports an optional <c>&gt;=N</c> or <c>&lt;=N</c> numeric threshold.
    /// </summary>
    public List<string> ModClauses { get; set; } = new();

    public int MinQuality { get; set; }
    public int MinSockets { get; set; }

    /// <summary>When true and both MinQuality/MinSockets are set, matching EITHER qualifies (used by Salvage).</summary>
    public bool MatchAnyQualityOrSockets { get; set; }

    public ItemHighlightRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        Badge = Badge,
        Enabled = Enabled,
        Scope = Scope,
        Color = Color,
        ItemTypes = new List<string>(ItemTypes ?? new()),
        Rarities = new List<string>(Rarities ?? new()),
        ModClauses = new List<string>(ModClauses ?? new()),
        MinQuality = MinQuality,
        MinSockets = MinSockets,
        MatchAnyQualityOrSockets = MatchAnyQualityOrSockets,
    };
}

/// <summary>
/// Persisted configuration for NPC Vendor &amp; Stash item highlighting, synced across the in-game
/// Direct2D panel and the web dashboard.
/// </summary>
public sealed class ItemHighlightSettings
{
    private static readonly Regex HexColor = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public bool Enabled { get; set; } = true;
    public bool HighlightNpc { get; set; } = true;
    public bool HighlightStash { get; set; } = true;
    public bool ShowQuickBar { get; set; } = true;
    public List<ItemHighlightRule> Rules { get; set; } = new();

    public ItemHighlightSettings Clone() => new()
    {
        Enabled = Enabled,
        HighlightNpc = HighlightNpc,
        HighlightStash = HighlightStash,
        ShowQuickBar = ShowQuickBar,
        Rules = (Rules ?? new()).Select(r => r.Clone()).ToList(),
    };

    /// <summary>Create default settings preloaded with PoE2 campaign-friendly presets.</summary>
    public static ItemHighlightSettings CreateDefault() => new()
    {
        Enabled = true,
        HighlightNpc = true,
        HighlightStash = true,
        ShowQuickBar = true,
        Rules = BuildDefaultCampaignPresets(),
    };

    /// <summary>Build the five default PoE2 campaign presets (MS boots, +Skill, Spirit, Life+Res, Salvage).</summary>
    public static List<ItemHighlightRule> BuildDefaultCampaignPresets() => new()
    {
        new ItemHighlightRule
        {
            Id = "ms-boots",
            Name = "Movement Speed Boots",
            Badge = "MS",
            Enabled = true,
            Scope = "Both",
            Color = "#33FF99",
            ItemTypes = new() { "Boots" },
            ModClauses = new() { "Movement Speed>=10", "MovementVelocity>=10" },
        },
        new ItemHighlightRule
        {
            Id = "skill-level",
            Name = "+Skill Level Gear",
            Badge = "+Skill",
            Enabled = true,
            Scope = "Both",
            Color = "#FFD926",
            ModClauses = new() { "to Level of all>=1", "GemsLevel>=1", "SkillLevel>=1" },
        },
        new ItemHighlightRule
        {
            Id = "spirit-gear",
            Name = "Spirit Gear",
            Badge = "Spirit",
            Enabled = true,
            Scope = "Both",
            Color = "#33E0FF",
            ItemTypes = new() { "Sceptre", "Amulet", "BodyArmour" },
            ModClauses = new() { "Spirit>=10" },
        },
        new ItemHighlightRule
        {
            Id = "life-res",
            Name = "Life + Resistance",
            Badge = "Life+Res",
            Enabled = true,
            Scope = "Both",
            Color = "#FF6688",
            ModClauses = new() { "maximum Life>=25+Resistance>=10", "maximum Life>=40" },
        },
        new ItemHighlightRule
        {
            Id = "salvage",
            Name = "Salvage (Quality / Sockets)",
            Badge = "Salvage",
            Enabled = true,
            Scope = "Both",
            Color = "#FFA633",
            MinQuality = 5,
            MinSockets = 1,
            MatchAnyQualityOrSockets = true,
        },
    };

    /// <summary>Clamp values, normalize strings, and drop invalid entries after deserialization or HTTP edits.</summary>
    public void Sanitize()
    {
        Rules ??= new List<ItemHighlightRule>();
        if (Rules.Count > 32) Rules = Rules.Take(32).ToList();

        for (var i = 0; i < Rules.Count; i++)
        {
            var r = Rules[i] ?? new ItemHighlightRule();
            Rules[i] = r;

            r.Id = string.IsNullOrWhiteSpace(r.Id) ? $"rule-{i + 1}" : r.Id.Trim();
            if (r.Id.Length > 32) r.Id = r.Id[..32];

            r.Name = string.IsNullOrWhiteSpace(r.Name) ? r.Id : r.Name.Trim();
            if (r.Name.Length > 48) r.Name = r.Name[..48];

            r.Badge = string.IsNullOrWhiteSpace(r.Badge) ? r.Name[..Math.Min(8, r.Name.Length)] : r.Badge.Trim();
            if (r.Badge.Length > 12) r.Badge = r.Badge[..12];

            r.Scope = r.Scope switch
            {
                "Npc" or "npc" or "NPC" => "Npc",
                "Stash" or "stash" => "Stash",
                _ => "Both",
            };

            r.Color = r.Color != null && HexColor.IsMatch(r.Color) ? r.Color.ToUpperInvariant() : "#FFD926";
            r.MinQuality = Math.Clamp(r.MinQuality, 0, 30);
            r.MinSockets = Math.Clamp(r.MinSockets, 0, 6);

            r.ItemTypes = SanitizeTerms(r.ItemTypes, 12, 48);
            r.Rarities = SanitizeTerms(r.Rarities, 4, 16);
            r.ModClauses = SanitizeTerms(r.ModClauses, 12, 96);
        }
    }

    private static List<string> SanitizeTerms(List<string>? terms, int maxCount, int maxLen)
    {
        if (terms is null) return new List<string>();
        return terms
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => { var s = t.Trim(); return s.Length > maxLen ? s[..maxLen] : s; })
            .Take(maxCount)
            .ToList();
    }
}
