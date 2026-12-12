using POE2Radar.Core.Game;
using POE2Radar.Overlay.Web;
using Xunit;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Tests;

public sealed class MonsterModFilterTests : IDisposable
{
    private readonly string _tempDir;

    public MonsterModFilterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"poe2radar-modtests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private static Poe2Live.EntityDot MakeMonster(params string[] mods) =>
        new(
            Id: 1,
            Address: 0x1000,
            Grid: NumVec2.Zero,
            World: default,
            Category: Poe2Live.EntityCategory.Monster,
            Metadata: "Metadata/Monsters/TestMob",
            HpCur: 100,
            HpMax: 100,
            Poi: false,
            Reaction: 0,
            Rarity: Poe2Live.Rarity.Rare,
            Opened: false,
            IconComplete: false,
            Mods: mods);

    [Fact]
    public void DisplayRules_AndPlusWithinOrClauses_RequiresAllTermsOnSameMonster()
    {
        var rules = new DisplayRules(Path.Combine(_tempDir, "rules.json"));
        rules.Replace([
            new DisplayRule
            {
                Name = "Fire+Proj OR Mana+Haste",
                Categories = ["Monster"],
                Mods =
                [
                    "MonsterDamageGainedAsFire1 + MonsterAdditionalProjectiles1",
                    "MonsterManaSiphonAura1 + MonsterIncreasedSpeedAura1",
                ],
                Color = "#FF0000",
            },
        ]);

        // Only Mod A -> must NOT match A + B
        Assert.Null(rules.Resolve(MakeMonster("MonsterDamageGainedAsFire1")));
        // Only Mod B -> must NOT match A + B
        Assert.Null(rules.Resolve(MakeMonster("MonsterAdditionalProjectiles1")));
        // Mod A from group 1 + Mod C from group 2 -> neither full group holds -> must NOT match
        Assert.Null(rules.Resolve(MakeMonster("MonsterDamageGainedAsFire1", "MonsterManaSiphonAura1")));
        // Mod A + Mod B on same monster -> matches group 1
        Assert.NotNull(rules.Resolve(MakeMonster("MonsterDamageGainedAsFire1", "MonsterAdditionalProjectiles1", "OtherMod")));
        // Mod C + Mod D on same monster -> matches group 2
        Assert.NotNull(rules.Resolve(MakeMonster("MonsterManaSiphonAura1", "MonsterIncreasedSpeedAura1")));
    }

    [Fact]
    public void DisplayRules_ModTerms_BackwardCompatibleOrAndGlobsAndDegeneratePlus()
    {
        var rules = new DisplayRules(Path.Combine(_tempDir, "rules_compat.json"));
        rules.Replace([
            new DisplayRule
            {
                Name = "Compat + Glob + Edge",
                Categories = ["Monster"],
                Mods =
                [
                    " *Fire* + *Proj* ",
                    "MonsterManaSiphonAura1 + ",
                    " + ",
                ],
            },
        ]);

        // Degenerate " + " must NOT match every monster
        Assert.Null(rules.Resolve(MakeMonster("UnrelatedMod")));
        // Glob AND clause works
        Assert.NotNull(rules.Resolve(MakeMonster("MonsterDamageGainedAsFire1", "MonsterAdditionalProjectiles1")));
        // Trailing "+" degrades cleanly to single term "MonsterManaSiphonAura1"
        Assert.NotNull(rules.Resolve(MakeMonster("MonsterManaSiphonAura1")));
        // Empty mod list never matches
        Assert.Null(rules.Resolve(MakeMonster()));
    }

    [Fact]
    public void MonsterModResolver_ResolvesEnglishWikiLabelsForCuratedAndEmbeddedAndFallbackMods()
    {
        // Curated PoE2 wiki English names
        Assert.Equal("Extra Fire Damage", MonsterModResolver.Shared.GetEnglishLabel("MonsterDamageGainedAsFire1"));
        Assert.Equal("Mana Siphoner", MonsterModResolver.Shared.GetEnglishLabel("MonsterManaSiphonAura1"));
        Assert.Equal("Extra Projectiles", MonsterModResolver.Shared.GetEnglishLabel("MonsterAdditionalProjectiles1"));
        Assert.Equal("Haste Aura", MonsterModResolver.Shared.GetEnglishLabel("MonsterIncreasedSpeedAura1"));

        // Humanized fallback for unseen PascalCase monster mod id
        Assert.Equal("Custom Frost Nova", MonsterModResolver.Shared.GetEnglishLabel("MonsterCustomFrostNova2"));

        // BuildCatalog includes both curated/embedded Monster* mods and live-seen mods without duplicates (case-insensitive)
        var entries = MonsterModResolver.Shared.BuildCatalog(["monstermanasiphonaura1", "MonsterCustomFrostNova2"]);
        Assert.Contains(entries, e => e.Id.Equals("MonsterManaSiphonAura1", StringComparison.OrdinalIgnoreCase) && e.Label == "Mana Siphoner" && e.Seen);
        Assert.Contains(entries, e => e.Id == "MonsterCustomFrostNova2" && e.Label == "Custom Frost Nova" && e.Seen);
        Assert.Contains(entries, e => e.Id == "MonsterDamageGainedAsFire1" && e.Label == "Extra Fire Damage" && !e.Seen);
        Assert.Equal(entries.Count, entries.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Sort ordering: Seen entries precede unseen entries
        var firstUnseenIdx = entries.ToList().FindIndex(e => !e.Seen);
        var lastSeenIdx = entries.ToList().FindLastIndex(e => e.Seen);
        Assert.True(lastSeenIdx < firstUnseenIdx);

        // Tier-digit fallback for both numbered and unnumbered curated entries
        Assert.Equal("Extra Fire Damage", MonsterModResolver.Shared.GetEnglishLabel("MonsterDamageGainedAsFire2"));
        Assert.Equal("Bleed on Hit", MonsterModResolver.Shared.GetEnglishLabel("MonsterBleedOnHitChance2"));

        // Humanize edge cases: digit-only after prefix, trailing underscore after tier digit
        Assert.Equal("Monster1", MonsterModResolver.HumanizeModId("Monster1"));
        Assert.Equal("Cold Beam", MonsterModResolver.HumanizeModId("MonsterModColdBeam1_"));
    }

    [Fact]
    public void DisplayRules_PersistsAndReloadsAndOrModClausesAndHandlesNullEntityMods()
    {
        var path = Path.Combine(_tempDir, "roundtrip.json");
        var writer = new DisplayRules(path);
        writer.Replace([
            new DisplayRule
            {
                Name = "Persisted Combo",
                Categories = ["Monster"],
                Mods = ["MonsterDamageGainedAsFire1 + MonsterAdditionalProjectiles1"],
            },
        ]);

        var reloaded = new DisplayRules(path);
        Assert.NotNull(reloaded.Resolve(MakeMonster("MonsterDamageGainedAsFire1", "MonsterAdditionalProjectiles1")));
        Assert.Null(reloaded.Resolve(MakeMonster("MonsterDamageGainedAsFire1")));

        var nullModMob = new Poe2Live.EntityDot(
            1, 0x1000, NumVec2.Zero, default, Poe2Live.EntityCategory.Monster,
            "Metadata/Monsters/NullMob", 100, 100, false, 0, Poe2Live.Rarity.Rare, false, false, Mods: null);
        Assert.Null(reloaded.Resolve(nullModMob));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }
}
