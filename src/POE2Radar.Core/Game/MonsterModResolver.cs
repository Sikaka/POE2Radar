using System.Reflection;
using System.Text;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Resolves internal PoE2 monster mod identifiers (e.g. <c>MonsterDamageGainedAsFire1</c>,
/// <c>MonsterManaSiphonAura1</c>) to readable English wiki/in-game names for the dashboard's
/// searchable monster-mod dropdown. Adapted from Sunkyoku's PR #16.
/// </summary>
public sealed class MonsterModResolver
{
    public sealed record MonsterModEntry(string Id, string Label, bool Seen);

    private static readonly Lazy<MonsterModResolver> LazyShared = new(() => new MonsterModResolver());
    public static MonsterModResolver Shared => LazyShared.Value;

    // Curated PoE2 wiki / in-game English names for well-known monster affixes, auras, and hazards.
    private static readonly Dictionary<string, string> CuratedEnglish = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MonsterDamageGainedAsFire1"]              = "Extra Fire Damage",
        ["MonsterDamageGainedAsCold1"]              = "Extra Cold Damage",
        ["MonsterDamageGainedAsLightning1"]         = "Extra Lightning Damage",
        ["MonsterDamageGainedAsChaos1"]             = "Extra Chaos Damage",
        ["MonsterAdditionalProjectiles1"]           = "Extra Projectiles",
        ["MonsterManaSiphonAura1"]                  = "Mana Siphoner",
        ["MonsterIncreasedSpeedAura1"]              = "Haste Aura",
        ["MonsterTemporalAura1"]                    = "Temporal Bubble",
        ["MonsterResistanceAura1"]                  = "Elemental Resistance Aura",
        ["MonsterImmuneAura1"]                      = "Invulnerability Aura",
        ["MonsterPhysicalDamageAura1"]              = "Physical Damage Aura",
        ["MonsterEnergyShieldAura1"]                = "Energy Shield Aura",
        ["MonsterVolatilePlants1"]                  = "Volatile Plants",
        ["MonsterFlameBeacons1"]                    = "Flame Beacons",
        ["MonsterLightningMirage1"]                 = "Lightning Mirage",
        ["MonsterBurningGroundOnDeath1"]            = "Burning Ground on Death",
        ["MonsterBurningGroundTrail1"]              = "Burning Ground Trail",
        ["MonsterChilledGroundOnDeath1"]            = "Chilled Ground on Death",
        ["MonsterChilledGroundOnDeathMinion1"]      = "Chilled Ground on Death (Minions)",
        ["MonsterChilledGroundTrail1"]              = "Chilled Ground Trail",
        ["MonsterShockedGroundOnDeath1"]            = "Shocked Ground on Death",
        ["MonsterShockedGroundTrail1"]              = "Shocked Ground Trail",
        ["MonsterIgniteChanceIncrease1"]            = "Increased Ignite Chance",
        ["MonsterShockChanceIncrease1"]             = "Increased Shock Chance",
        ["MonsterFreezeChanceIncrease1"]            = "Increased Freeze Buildup",
        ["MonsterBleedOnHitChance"]                 = "Bleed on Hit",
        ["MonsterPoisonOnHit1"]                     = "Poison on Hit",
        ["MonsterArmourPenetration1"]               = "Armour Breaker",
        ["MonsterCriticalStrikeChance1"]            = "Increased Critical Strike Chance",
        ["MonsterIncreasedSpeed1"]                  = "Hasted",
        ["MonsterIncreasedAccuracy1"]               = "Accurate",
        ["MonsterFireResistance1"]                  = "Fire Resistant",
        ["MonsterColdResistance1"]                  = "Cold Resistant",
        ["MonsterLightningResistance1"]             = "Lightning Resistant",
        ["MonsterChaosResistance1"]                 = "Chaos Resistant",
        ["MonsterExtraArmour1"]                     = "Armoured",
        ["MonsterExtraEvasion1"]                    = "Evasive",
        ["MonsterExtraEnergyShield1"]               = "Extra Energy Shield",
        ["MonsterExtraLife1"]                       = "Extra Life",
        ["MonsterLifeRegeneration1"]                = "Life Regeneration",
        ["MonsterStunDamageIncrease1"]              = "Increased Stun Buildup",
        ["MonsterStunResilience1"]                  = "Stun Resistant",
        ["MonsterMinionsTakeLifeInstead1"]          = "Minion Life Link",
        ["MonsterMinionsTakeLifeInsteadMinions1"]   = "Minion Life Link (Minions)",
        ["MonsterModReducedCritMulti1"]             = "Reduced Extra Damage from Critical Hits",
        ["MonsterCannotBeDamaged"]                  = "Cannot Be Damaged",
        ["ImmuneToKnockback"]                       = "Immune to Knockback",
        ["MonsterProximalTangibility1"]             = "Proximal Tangibility",
        ["MonsterSoulEater1"]                       = "Soul Eater",
        ["MonsterHasted1"]                          = "Hasted",
        ["MonsterPeriodicFireNova1"]                = "Periodic Fire Nova",
        ["MonsterPeriodicColdNova1"]                = "Periodic Cold Nova",
        ["MonsterPeriodicLightningNova1"]           = "Periodic Lightning Nova",
    };

    private readonly string[] _embeddedMonsterModIds;

    private MonsterModResolver()
    {
        _embeddedMonsterModIds = LoadEmbeddedMonsterModIds();
    }

    /// <summary>
    /// Resolve an internal monster mod id to a human-readable English display label.
    /// Precedence: curated PoE2 wiki dictionary → humanized PascalCase id.
    /// </summary>
    public string GetEnglishLabel(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId)) return string.Empty;
        var trimmed = modId.Trim();
        if (CuratedEnglish.TryGetValue(trimmed, out var curated))
            return curated;

        // Try matching curated table ignoring a trailing tier digit (both unnumbered and "...1" variants).
        var withoutDigits = StripTrailingDigits(trimmed);
        if (withoutDigits.Length != trimmed.Length)
        {
            if (CuratedEnglish.TryGetValue(withoutDigits, out var curatedUnnumbered))
                return curatedUnnumbered;
            if (CuratedEnglish.TryGetValue(withoutDigits + "1", out var curatedTier1))
                return curatedTier1;
        }

        return HumanizeModId(trimmed);
    }

    /// <summary>
    /// Build a deduplicated, English-labeled catalog merging curated PoE2 monster mods,
    /// embedded <c>Monster*</c> mods from <c>poe2_mod_stats.json</c>, and any live-observed mod ids.
    /// </summary>
    public IReadOnlyList<MonsterModEntry> BuildCatalog(IEnumerable<string>? liveSeenMods)
    {
        var seenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (liveSeenMods != null)
            foreach (var m in liveSeenMods)
                if (!string.IsNullOrWhiteSpace(m)) seenSet.Add(m.Trim());

        var allIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in CuratedEnglish.Keys) allIds.Add(id);
        foreach (var id in _embeddedMonsterModIds) allIds.Add(id);
        foreach (var id in seenSet) allIds.Add(id);

        var list = new List<MonsterModEntry>(allIds.Count);
        foreach (var id in allIds)
            list.Add(new MonsterModEntry(id, GetEnglishLabel(id), seenSet.Contains(id)));

        // Sort curated / live-seen mods cleanly by English label, then raw id for deterministic order.
        list.Sort((a, b) =>
        {
            var seenCmp = b.Seen.CompareTo(a.Seen);
            if (seenCmp != 0) return seenCmp;
            var curA = CuratedEnglish.ContainsKey(a.Id);
            var curB = CuratedEnglish.ContainsKey(b.Id);
            var curCmp = curB.CompareTo(curA);
            if (curCmp != 0) return curCmp;
            var lblCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
            return lblCmp != 0 ? lblCmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });
        return list;
    }

    public static string HumanizeModId(string modId)
    {
        var original = modId.Trim();
        var s = original;
        if (s.StartsWith("MonsterMod", StringComparison.Ordinal) && s.Length > 10)
            s = s[10..];
        else if (s.StartsWith("Monster", StringComparison.Ordinal) && s.Length > 7)
            s = s[7..];

        s = StripTrailingDigits(s);
        if (s.Length == 0 || s.All(c => char.IsDigit(c) || c == '_')) return original;

        var sb = new StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '_')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            if (i > 0 && char.IsUpper(c) &&
                (char.IsLower(s[i - 1]) || (i + 1 < s.Length && char.IsLower(s[i + 1]) && char.IsUpper(s[i - 1]))))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            else if (i > 0 && char.IsDigit(c) && !char.IsDigit(s[i - 1]))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string StripTrailingDigits(string s)
    {
        var end = s.Length;
        while (end > 0 && (char.IsDigit(s[end - 1]) || s[end - 1] == '_')) end--;
        return end > 0 ? s[..end] : s;
    }

    private static string[] LoadEmbeddedMonsterModIds()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var res = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("poe2_mod_stats"));
            if (res == null) return Array.Empty<string>();
            using var stream = asm.GetManifestResourceStream(res);
            if (stream == null) return Array.Empty<string>();
            using var doc = JsonDocument.Parse(stream);
            var ids = new List<string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.StartsWith("Monster", StringComparison.Ordinal) &&
                    !prop.Name.Contains("Implicit", StringComparison.OrdinalIgnoreCase) &&
                    !prop.Name.Contains("Inherent", StringComparison.OrdinalIgnoreCase) &&
                    !prop.Name.Contains("MapBoss", StringComparison.OrdinalIgnoreCase))
                    ids.Add(prop.Name);
            }
            return ids.ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
