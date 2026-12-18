using System.Reflection;
using System.Text.Json;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// "Is this rare worth keeping?" for identified magic/rare gear, judged by whether a popular build would
/// wear it. Each profile in <c>build_profiles.json</c> (community ladder build profiles and broad fallbacks) weights the mods it wants per slot. An item's
/// fit for a build is the sum of weight × tier factor (T1 1.0, T2 0.85, T3 0.65, T4 0.4, T5 0.2, worse 0); it is
/// worth keeping when the best fit reaches <see cref="RareScoringSettings.MinScore"/>. On top of that:
/// <list type="bullet">
///   <item>a weapon only suits builds using its class, and needs one of the build's core damage mods;</item>
///   <item>boots need movement speed;</item>
///   <item>armour only suits builds that use every defence type on the base;</item>
///   <item>mods that multiply each other (% physical + flat physical + attack speed, …) earn a combo bonus;</item>
///   <item>wide demand adds up to 1 point (the ladder share of all builds it nearly suits).</item>
/// </list>
/// Adapted from PR #25. Scores describe build fit; the profile data is bundled locally.
/// </summary>
public static class RareItemScorer
{
    private sealed record Build(string Name, double Share, string[] Defence, string[][] Weapons, HashSet<string> Core,
        Dictionary<string, Dictionary<string, double>> Slots, Combo[] Combos);

    /// <summary>Mod types that multiply each other on one slot. Each part is satisfied by any of its types at
    /// T3 or better; two parts earn <see cref="Two"/>, all of them <see cref="All"/> (× average tier factor).</summary>
    private sealed record Combo(string Slot, HashSet<string>[] Parts, double Two, double All);

    private static readonly Dictionary<string, string> Labels = BuildLabels();
    private static readonly Lazy<Task<List<Build>>> ProfilesTask = new(() => Task.Run(() =>
    {
        _ = ItemTierTable.Shared;
        return LoadEmbedded();
    }));

    public static Task PrepareAsync() => ProfilesTask.Value;
    public static bool Ready => ProfilesTask.Value.IsCompletedSuccessfully;

    private static Dictionary<string, string> BuildLabels()
    {
        var r = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MovementVelocity"] = "{0}% Move Speed",
            ["MovementVelocitySlowPotencyHybrid"] = "{0}% Move Speed",
            ["BaseSpirit"] = "+{0} Spirit",
            ["LocalIncreasedSpiritPercent"] = "{0}% Spirit",
            ["MaximumElementalResistance"] = "+{0}% Max Ele Res",
            ["MaximumFireResist"] = "+{0}% Max Fire Res",
            ["MaximumColdResist"] = "+{0}% Max Cold Res",
            ["MaximumLightningResistance"] = "+{0}% Max Lightning Res",
            ["MaximumChaosResistance"] = "+{0}% Max Chaos Res",
            ["LocalPhysicalDamagePercent"] = "{0}% Phys",
            ["DamageGainedAsFire"] = "{0}% as Fire",
            ["DamageGainedAsCold"] = "{0}% as Cold",
            ["DamageGainedAsLightning"] = "{0}% as Lightning",
            ["StaffMoreSpellDamage"] = "{0}% more Spell Dmg",
            ["StaffMoreSpellDamageManaHybrid"] = "{0}% more Spell Dmg",
            ["WandMoreSpellDamage"] = "{0}% more Spell Dmg",
            ["WandMoreSpellDamageManaHybrid"] = "{0}% more Spell Dmg",
            ["FocusMoreSpellDamage"] = "{0}% more Spell Dmg",
            ["MaximumLifeIncreasePercent"] = "{0}% Life",
            ["AdditionalArrowChanceCanExceed100%"] = "+{0}% extra Arrow",
            ["AdditionalAmmo"] = "+{0} Bolts",
            ["IncreasedLife"] = "+{0} Life",
            ["EnergyShield"] = "+{0} ES",
            ["LocalEnergyShield"] = "+{0} ES",
            ["LocalEnergyShieldPercent"] = "{0}% ES",
            ["GlobalEnergyShieldPercent"] = "{0}% ES",
            ["LocalEvasionRating"] = "+{0} Evasion",
            ["LocalPhysicalDamageReductionRating"] = "+{0} Armour",
            ["LocalEvasionRatingIncreasePercent"] = "{0}% Defence",
            ["LocalPhysicalDamageReductionRatingPercent"] = "{0}% Defence",
            ["LocalArmourAndEnergyShield"] = "{0}% Defence",
            ["LocalArmourAndEvasion"] = "{0}% Defence",
            ["LocalEvasionAndEnergyShield"] = "{0}% Defence",
            ["LocalArmourAndEvasionAndEnergyShield"] = "{0}% Defence",
            ["FireResistance"] = "+{0}% Fire Res",
            ["ColdResistance"] = "+{0}% Cold Res",
            ["LightningResistance"] = "+{0}% Lightning Res",
            ["ChaosResistance"] = "+{0}% Chaos Res",
            ["AllResistances"] = "+{0}% All Res",
            ["AllAttributes"] = "+{0} All Attributes",
            ["Strength"] = "+{0} Str",
            ["Dexterity"] = "+{0} Dex",
            ["Intelligence"] = "+{0} Int",
            ["CriticalStrikeChance"] = "{0}% Crit",
            ["CriticalStrikeMultiplier"] = "{0}% Crit Dmg",
            ["LocalCriticalStrikeChance"] = "{0}% Crit",
            ["LocalCriticalStrikeMultiplier"] = "+{0}% Crit Dmg",
            ["AttackCriticalStrikeChance"] = "{0}% Crit",
            ["AttackCriticalStrikeMultiplier"] = "{0}% Crit Dmg",
            ["SpellCriticalStrikeChance"] = "{0}% Spell Crit",
            ["SpellCriticalStrikeMultiplier"] = "{0}% Spell Crit Dmg",
            ["IncreasedAttackSpeed"] = "{0}% Attack Speed",
            ["LocalIncreasedAttackSpeed"] = "{0}% Attack Speed",
            ["IncreasedCastSpeed"] = "{0}% Cast Speed",
            ["SpellDamage"] = "{0}% Spell Dmg",
            ["FireDamagePercentage"] = "{0}% Fire Dmg",
            ["LightningDamagePercentage"] = "{0}% Lightning Dmg",
            ["IncreasedChaosDamage"] = "{0}% Chaos Dmg",
            ["IncreasedWeaponElementalDamagePercent"] = "{0}% Ele Dmg",
            ["LocalPhysicalDamage"] = "+{0}-{1} Phys",
            ["LocalFireDamage"] = "+{0}-{1} Fire",
            ["LocalColdDamage"] = "+{0}-{1} Cold",
            ["LocalLightningDamage"] = "+{0}-{1} Lightning",
            ["PhysicalDamage"] = "+{0}-{1} Phys",
            ["FireDamage"] = "+{0}-{1} Fire",
            ["ColdDamage"] = "+{0}-{1} Cold",
            ["LightningDamage"] = "+{0}-{1} Lightning",
            ["ItemFoundRarityIncrease"] = "{0}% Rarity",
            ["ItemFoundRarityIncreasePrefix"] = "{0}% Rarity",
            ["MinionLife"] = "{0}% Minion Life",
            ["LocalBaseArmourAndEnergyShield"] = "Flat Defence",
            ["LocalBaseArmourAndEvasionRating"] = "Flat Defence",
            ["LocalBaseEvasionRatingAndEnergyShield"] = "Flat Defence",
            ["LocalIncreasedPhysicalDamagePercentAndAccuracyRating"] = "Phys + Accuracy",
            ["LocalIncreasedSpiritAndMana"] = "Spirit + Mana",
            ["EvasionRating"] = "+{0} Evasion",
            ["GlobalEvasionRatingPercent"] = "{0}% Evasion",
            ["PhysicalDamageReductionRating"] = "+{0} Armour",
            ["GlobalPhysicalDamageReductionRatingPercent"] = "{0}% Armour",
            ["EvasionAppliesToDeflection"] = "Deflection",
            ["ArmourAppliesToElementalDamage"] = "Armour vs Ele",
            ["LocalIncreasedBlockPercentage"] = "{0}% Block",
            ["LifeLeechPermyriad"] = "Life Leech",
            ["LifeLeechLocalPermyriad"] = "Life Leech",
            ["DamageWithBowSkills"] = "{0}% Bow Dmg",
            ["ChanceToPierce"] = "{0}% Pierce",
            ["DamagingAilmentEffect"] = "Ailment Magnitude",
            ["IncreasedMana"] = "+{0} Mana",
            ["MaximumManaIncreasePercent"] = "{0}% Mana",
            ["ManaRegeneration"] = "{0}% Mana Regen",
            ["TrapCooldownRecoveryWeapon"] = "Trap Cooldown",
            ["TrapGlobalLimit"] = "Trap Limit",
            ["AlliesInPresenceAllDamage"] = "{0}% Ally Dmg",
            ["AlliesInPresenceIncreasedAttackSpeed"] = "{0}% Ally Attack Speed",
            ["AlliesInPresenceIncreasedCastSpeed"] = "{0}% Ally Cast Speed",
            ["AlliesInPresenceCriticalStrikeChance"] = "{0}% Ally Crit",
            ["AlliesInPresenceCriticalStrikeMultiplier"] = "{0}% Ally Crit Dmg",
        };
        // Single-base and hybrid armour mods: the roll order varies, so no number.
        foreach (var d in new[] { "Armour", "Evasion", "EnergyShield", "ArmourAndEvasion", "ArmourAndEnergyShield", "EvasionAndEnergyShield" })
        {
            r[$"LocalIncreased{d}AndLife"] = "Defence + Life";
            r[$"LocalIncreased{d}AndBase"] = "Defence";
        }
        // +skill level mods: "Global Increase <Kind> SkillGemLevel" (+ weapon variants).
        foreach (var (kind, label) in new[]
        {
            ("Spell", "Spell"), ("MinionSpell", "Minion"), ("Melee", "Melee"), ("Projectile", "Projectile"),
            ("Trap", "Trap"), ("FireSpell", "Fire Spell"), ("ColdSpell", "Cold Spell"),
            ("LightningSpell", "Lightning Spell"), ("ChaosSpell", "Chaos Spell"), ("PhysicalSpell", "Physical Spell"),
        })
        {
            r[$"GlobalIncrease{kind}SkillGemLevel"] = $"+{{0}} {label} Skills";
            r[$"GlobalIncrease{kind}SkillGemLevelWeapon"] = $"+{{0}} {label} Skills";
        }
        return r;
    }

    private static List<Build> LoadEmbedded()
    {
        var builds = new List<Build>();
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().First(n => n.EndsWith("build_profiles.json", StringComparison.Ordinal));
            using var s = asm.GetManifestResourceStream(name)!;
            using var doc = JsonDocument.Parse(s);
            static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            foreach (var b in doc.RootElement.GetProperty("builds").EnumerateArray())
            {
                builds.Add(new Build(
                    b.GetProperty("name").GetString() ?? "", b.GetProperty("share").GetDouble(),
                    Strings(b.GetProperty("defence")),
                    Strings(b.GetProperty("weapons")).Select(w => w.Split('+')).ToArray(),
                    Strings(b.GetProperty("core")).ToHashSet(StringComparer.Ordinal),
                    b.GetProperty("slots").EnumerateObject().ToDictionary(p => p.Name,
                        p => p.Value.EnumerateObject().ToDictionary(m => m.Name, m => m.Value.GetDouble(), StringComparer.Ordinal),
                        StringComparer.Ordinal),
                    b.GetProperty("combos").EnumerateArray().Select(c => new Combo(c.GetProperty("slot").GetString() ?? "",
                        c.GetProperty("parts").EnumerateArray().Select(p => Strings(p).ToHashSet(StringComparer.Ordinal)).ToArray(),
                        c.GetProperty("two").GetDouble(), c.GetProperty("all").GetDouble())).ToArray()));
            }
        }
        catch { builds.Clear(); }
        return builds;
    }

    /// <summary>Best fit across the embedded community profiles.</summary>
    public readonly record struct Verdict(bool Worth, double Score, IReadOnlyList<string> Builds, IReadOnlyList<string> Hits);

    private readonly record struct Fit(Build Build, double Score, double Bar, List<(double Points, int Tier, ItemModRoll Mod, string Type)> Hits);

    /// <summary>Score one identified magic/rare item. Null when the base isn't known equipment.</summary>
    public static Verdict? Score(string baseMeta, IReadOnlyList<ItemModRoll> mods, RareScoringSettings cfg)
    {
        if (!Ready) return null;
        var profiles = ProfilesTask.Value.Result;
        var table = ItemTierTable.Shared;
        if (!table.IsLoaded || profiles.Count == 0 || table.TagsOf(baseMeta) is not { } tags) return null;

        var rolls = TieredMods(baseMeta, mods);
        var fits = new List<Fit>();
        foreach (var b in profiles)
            if (FitFor(b, tags, rolls, cfg) is { } f) fits.Add(f);
        if (fits.Count == 0) return new Verdict(false, 0, [], []);

        // Demand: builds that at least nearly want it. Wide appeal lowers the bar by up to 1 point.
        var demand = Math.Min(1.0, fits.Where(f => f.Score >= f.Bar * 0.75).Sum(f => f.Build.Share) / 50.0);
        var good = fits.Where(f => f.Score + demand >= f.Bar).ToList();
        var best = (good.Count > 0 ? good : fits).MaxBy(f => f.Score - f.Bar);
        return new Verdict(good.Count > 0, best.Score + demand,
            good.Where(f => f.Build.Name.Length > 0).OrderByDescending(f => f.Build.Share).Select(f => f.Build.Name).ToList(),
            best.Hits.OrderByDescending(h => h.Points).Select(h => $"T{h.Tier} {Format(h.Type, h.Mod.Values)}").ToList());
    }

    private static Fit? FitFor(Build b, IReadOnlySet<string> tags, List<(ItemModRoll Mod, string Type, int Tier)> rolls, RareScoringSettings cfg)
    {
        var isWeapon = IsWeapon(tags);
        if (WantsFor(b, tags) is not { } wants) return null;
        var hits = new List<(double, int, ItemModRoll, string)>();
        double score = 0; bool core = false, move = false;
        foreach (var (mod, type, tier) in rolls)
        {
            if (!wants.TryGetValue(type, out var weight)) continue;
            var points = weight * TierFactor(tier);
            if (points <= 0) continue;
            score += points;
            hits.Add((points, tier, mod, type));
            core |= b.Core.Contains(type);
            move |= type.StartsWith("MovementVelocity", StringComparison.Ordinal);
        }
        score += ComboBonus(b, tags, rolls);
        // Nobody wears boots without movement speed, or swings a weapon without a damage mod: never worth it.
        var bar = cfg.MinScore + (b.Name.Length == 0 ? 1 : 0);
        if ((isWeapon && !core) || (tags.Contains("boots") && !move)) bar = 1000;
        return new Fit(b, score, bar, hits);
    }

    private static bool IsWeapon(IReadOnlySet<string> tags)
        => tags.Contains("weapon") || tags.Contains("wand") || tags.Contains("staff") || tags.Contains("sceptre");

    private static bool DefenceFits(Build b, IReadOnlySet<string> tags)
    {
        // "str_dex_armour" / "dex_shield" … → every defence on the base must be one the build uses.
        var kind = tags.FirstOrDefault(t => (t.EndsWith("_armour", StringComparison.Ordinal) && t != "body_armour")
                                            || t.EndsWith("_shield", StringComparison.Ordinal));
        return kind == null || kind.Split('_')[..^1].All(d => b.Defence.Contains(d));
    }

    private static double ComboBonus(Build b, IReadOnlySet<string> tags, List<(ItemModRoll Mod, string Type, int Tier)> rolls)
    {
        var slots = SlotsOf(tags);
        double best = 0;                                            // combos overlap: only the best one pays
        foreach (var c in b.Combos)
        {
            if (!slots.Contains(c.Slot)) continue;
            var factors = new List<double>();
            foreach (var part in c.Parts)
            {
                var top = rolls.Where(r => r.Tier <= 3 && part.Contains(r.Type)).Select(r => r.Tier).DefaultIfEmpty(0).Min();
                if (top > 0) factors.Add(TierFactor(top));
            }
            var bonus = factors.Count == c.Parts.Length ? c.All : factors.Count == 2 ? c.Two : 0;
            if (bonus > 0) best = Math.Max(best, bonus * factors.Average());
        }
        return best;
    }

    private static List<string> SlotsOf(IReadOnlySet<string> tags)
    {
        var slots = new List<string>();
        if (IsWeapon(tags)) slots.Add("weapon");
        else if (tags.Contains("shield")) { slots.Add("shield"); if (tags.Contains("targe")) slots.Add("targe"); }
        else if (tags.Contains("focus")) slots.Add("focus");
        else if (tags.Contains("quiver")) slots.Add("quiver");
        else
        {
            foreach (var s in new[] { "body_armour", "helmet", "gloves", "boots" })
                if (tags.Contains(s)) { slots.Add("armour"); slots.Add(s); }
            foreach (var s in new[] { "ring", "amulet", "belt" })
                if (tags.Contains(s)) { slots.Add("jewel"); slots.Add(s); }
        }
        return slots;
    }

    /// <summary>Mod type → weight for this build on this base; null when the build wouldn't use the base
    /// (other weapon class, or a defence type it doesn't use: an ES build doesn't wear evasion boots).</summary>
    private static Dictionary<string, double>? WantsFor(Build b, IReadOnlySet<string> tags)
    {
        if (IsWeapon(tags) && !b.Weapons.Any(w => w.All(tags.Contains))) return null;
        if (!DefenceFits(b, tags)) return null;
        var wants = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var s in SlotsOf(tags))
            if (b.Slots.TryGetValue(s, out var m))
                foreach (var (t, w) in m) wants[t] = Math.Max(w, wants.GetValueOrDefault(t));
        return wants.Count > 0 ? wants : null;
    }

    private static double TierFactor(int tier) => tier switch { 1 => 1.0, 2 => 0.85, 3 => 0.65, 4 => 0.4, 5 => 0.2, _ => 0 };

    private static List<(ItemModRoll Mod, string Type, int Tier)> TieredMods(string baseMeta, IReadOnlyList<ItemModRoll> mods)
    {
        var table = ItemTierTable.Shared;
        var r = new List<(ItemModRoll, string, int)>();
        foreach (var m in mods)
            if (table.TypeOf(m.Id) is { } type && table.Tier(baseMeta, m.Id) is { } t) r.Add((m, type, t.Tier));
        return r;
    }

    private static string Format(string type, int[] values)
    {
        var t = Labels.TryGetValue(type, out var l) ? l : type;
        var v0 = values.Length > 0 ? values[0] : 0;
        var v1 = values.Length > 1 ? values[1] : v0;
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, t, v0, v1);
    }
}
