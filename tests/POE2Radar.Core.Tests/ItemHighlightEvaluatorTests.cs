using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Items;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class ItemHighlightEvaluatorTests
{
    private static Poe2Live.ItemDetails MakeItem(
        string metadata = "Metadata/Items/Armours/Boots/FourBootsInt1",
        string? baseName = "Velvet Slippers",
        Poe2Live.Rarity rarity = Poe2Live.Rarity.Magic,
        int quality = 0,
        int sockets = 0,
        params (string id, int[] vals, string[] lines)[] mods)
    {
        var modList = mods
            .Select(m => new Poe2Live.ItemModInfo(m.id, m.vals, m.lines))
            .ToArray();
        return new Poe2Live.ItemDetails(0x1000, rarity, true, metadata, baseName, quality, sockets, modList);
    }

    [Fact]
    public void BuildDefaultCampaignPresets_SeedsExpectedFiveRules()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        Assert.True(settings.Enabled);
        Assert.True(settings.HighlightNpc);
        Assert.True(settings.HighlightStash);
        Assert.Equal(5, settings.Rules.Count);
        Assert.Contains(settings.Rules, r => r.Id == "ms-boots" && r.Badge == "MS");
        Assert.Contains(settings.Rules, r => r.Id == "skill-level" && r.Badge == "+Skill");
        Assert.Contains(settings.Rules, r => r.Id == "spirit-gear" && r.Badge == "Spirit");
        Assert.Contains(settings.Rules, r => r.Id == "life-res" && r.Badge == "Life+Res");
        Assert.Contains(settings.Rules, r => r.Id == "salvage" && r.Badge == "Salvage"
            && r.MinQuality == 0 && r.MinSockets == 1);
    }

    [Fact]
    public void Evaluate_MatchesMovementSpeedBootsPreset_WithNumericThreshold()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var goodBoots = MakeItem(
            mods: ("MovementVelocity2", [15], ["15% increased Movement Speed"]));
        var slowBoots = MakeItem(
            mods: ("MovementVelocity0", [5], ["5% increased Movement Speed"]));

        var hit = ItemHighlightEvaluator.Evaluate(goodBoots, UiItemPanelKind.Npc, settings);
        Assert.NotNull(hit);
        Assert.Equal("MS", hit.Value.Badge);

        Assert.Null(ItemHighlightEvaluator.Evaluate(slowBoots, UiItemPanelKind.Npc, settings));
    }

    [Fact]
    public void Evaluate_MatchesRawModIdFallback_WhenRePoELacksTranslation()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var wand = MakeItem(
            metadata: "Metadata/Items/Weapons/OneHandWeapons/Wands/FourWand1",
            baseName: "Withered Wand",
            mods: ("GlobalChaosSpellGemsLevelWeaponPrefix1", [1], ["GlobalChaosSpellGemsLevelWeaponPrefix1 (1)"]));

        var hit = ItemHighlightEvaluator.Evaluate(wand, UiItemPanelKind.Npc, settings);
        Assert.NotNull(hit);
        Assert.Equal("+Skill", hit.Value.Badge);
    }

    [Fact]
    public void Evaluate_AndPlusRequiresBothTermsOnSameItem_OrAllowsAlternatives()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var lifeOnly = MakeItem(
            metadata: "Metadata/Items/Rings/FourRing1",
            baseName: "Iron Ring",
            mods: ("IncreasedLife2", [28], ["+28 to maximum Life"]));
        var lifeAndRes = MakeItem(
            metadata: "Metadata/Items/Rings/FourRing1",
            baseName: "Iron Ring",
            mods:
            [
                ("IncreasedLife2", [28], ["+28 to maximum Life"]),
                ("FireResist1", [14], ["+14% to Fire Resistance"])
            ]);
        var highLifeOnly = MakeItem(
            metadata: "Metadata/Items/Rings/FourRing1",
            baseName: "Iron Ring",
            mods: ("IncreasedLife4", [45], ["+45 to maximum Life"]));

        // Life+Res rule has OR clauses: "maximum Life>=25+Resistance>=10" OR "maximum Life>=40".
        Assert.Null(ItemHighlightEvaluator.Evaluate(lifeOnly, UiItemPanelKind.Stash, settings));

        var hitCombo = ItemHighlightEvaluator.Evaluate(lifeAndRes, UiItemPanelKind.Stash, settings);
        Assert.NotNull(hitCombo);
        Assert.Equal("Life+Res", hitCombo.Value.Badge);

        var hitHighLife = ItemHighlightEvaluator.Evaluate(highLifeOnly, UiItemPanelKind.Stash, settings);
        Assert.NotNull(hitHighLife);
        Assert.Equal("Life+Res", hitHighLife.Value.Badge);
    }

    [Fact]
    public void Evaluate_RespectsScopeAndMasterToggles()
    {
        var settings = new ItemHighlightSettings
        {
            Enabled = true,
            HighlightNpc = true,
            HighlightStash = false,
            Rules =
            [
                new ItemHighlightRule
                {
                    Id = "npc-only",
                    Name = "NPC Only",
                    Badge = "NPC",
                    Enabled = true,
                    Scope = "Npc",
                    ItemTypes = ["Boots"],
                },
                new ItemHighlightRule
                {
                    Id = "both-rule",
                    Name = "Both",
                    Badge = "BOTH",
                    Enabled = true,
                    Scope = "Both",
                    ItemTypes = ["Boots"],
                },
            ]
        };

        var boots = MakeItem();

        var npcHit = ItemHighlightEvaluator.Evaluate(boots, UiItemPanelKind.Npc, settings);
        Assert.NotNull(npcHit);
        Assert.Equal("NPC", npcHit.Value.Badge);

        // Stash panel toggle is off -> nothing matches even for Scope="Both".
        Assert.Null(ItemHighlightEvaluator.Evaluate(boots, UiItemPanelKind.Stash, settings));

        settings.HighlightStash = true;
        var stashHit = ItemHighlightEvaluator.Evaluate(boots, UiItemPanelKind.Stash, settings);
        Assert.NotNull(stashHit);
        Assert.Equal("BOTH", stashHit.Value.Badge);

        settings.Enabled = false;
        Assert.Null(ItemHighlightEvaluator.Evaluate(boots, UiItemPanelKind.Npc, settings));
    }

    [Fact]
    public void Evaluate_SalvageDefaultMatchesSocketsButNotUnvalidatedQuality()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var qualityOnly = MakeItem(metadata: "Metadata/Items/Armours/Helmets/FourHelm1", baseName: "Twig Circlet", rarity: Poe2Live.Rarity.Normal, quality: 7, sockets: 0);
        var socketOnly = MakeItem(metadata: "Metadata/Items/Armours/Helmets/FourHelm1", baseName: "Twig Circlet", rarity: Poe2Live.Rarity.Normal, quality: 0, sockets: 1);
        var plainNormal = MakeItem(metadata: "Metadata/Items/Armours/Helmets/FourHelm1", baseName: "Twig Circlet", rarity: Poe2Live.Rarity.Normal, quality: 2, sockets: 0);

        Assert.Null(ItemHighlightEvaluator.Evaluate(qualityOnly, UiItemPanelKind.Npc, settings));
        Assert.Equal("Salvage", ItemHighlightEvaluator.Evaluate(socketOnly, UiItemPanelKind.Npc, settings)?.Badge);
        Assert.Null(ItemHighlightEvaluator.Evaluate(plainNormal, UiItemPanelKind.Npc, settings));
    }

    [Fact]
    public void Evaluate_HandlesRaritiesPriorityOrderAndMalformedClauses()
    {
        var settings = new ItemHighlightSettings
        {
            Rules =
            [
                new ItemHighlightRule
                {
                    Id = "malformed",
                    Name = "Broken",
                    Badge = "BAD",
                    Enabled = true,
                    ModClauses = ["", "   ", "Life>=notanumber", "++"],
                    Rarities = ["Rare"],
                },
                new ItemHighlightRule
                {
                    Id = "rare-boots",
                    Name = "Rare Boots",
                    Badge = "RARE",
                    Enabled = true,
                    ItemTypes = ["Boots"],
                    Rarities = ["Rare"],
                    Color = "#FF0000"
                }
            ]
        };

        var rareBoots = MakeItem(rarity: Poe2Live.Rarity.Rare);
        var hit = ItemHighlightEvaluator.Evaluate(rareBoots, UiItemPanelKind.Npc, settings);
        Assert.NotNull(hit);
        Assert.Equal("RARE", hit.Value.Badge);
    }

    [Fact]
    public void ThresholdHelpers_ReadAndAdjustNumericThresholdCleanly()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var msRule = settings.Rules.First(r => r.Id == "ms-boots");

        Assert.True(ItemHighlightEvaluator.TryGetPrimaryThreshold(msRule, out var current));
        Assert.Equal(10, current);

        Assert.True(ItemHighlightEvaluator.TryAdjustPrimaryThreshold(msRule, 5));
        Assert.True(ItemHighlightEvaluator.TryGetPrimaryThreshold(msRule, out var raised));
        Assert.Equal(15, raised);

        // Adjusting down clamps safely to 0.
        Assert.True(ItemHighlightEvaluator.TryAdjustPrimaryThreshold(msRule, -50));
        Assert.True(ItemHighlightEvaluator.TryGetPrimaryThreshold(msRule, out var clamped));
        Assert.Equal(0, clamped);
    }

    [Fact]
    public void Evaluate_DoesNotMatchNegativeResistanceRollAsPositive()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var penalizedRing = MakeItem(
            metadata: "Metadata/Items/Rings/FourRing1",
            baseName: "Ventor Ring",
            mods:
            [
                ("IncreasedLife2", [30], ["+30 to maximum Life"]),
                ("FireResistPenalty", [-15], ["-15% to Fire Resistance"])
            ]);

        Assert.Null(ItemHighlightEvaluator.Evaluate(penalizedRing, UiItemPanelKind.Npc, settings));
    }

    [Fact]
    public void SalvageRule_UsesMinSocketsAsPrimaryThreshold()
    {
        var settings = ItemHighlightSettings.CreateDefault();
        var salvage = settings.Rules.First(r => r.Id == "salvage");

        Assert.True(ItemHighlightEvaluator.TryAdjustPrimaryThreshold(salvage, -10));
        Assert.Equal(0, salvage.MinQuality);
        Assert.Equal(0, salvage.MinSockets);
        Assert.True(ItemHighlightEvaluator.TryGetPrimaryThreshold(salvage, out var zeroThreshold));
        Assert.Equal(0, zeroThreshold);

        Assert.True(ItemHighlightEvaluator.TryAdjustPrimaryThreshold(salvage, 3));
        Assert.Equal(0, salvage.MinQuality);
        Assert.Equal(3, salvage.MinSockets);
        Assert.True(ItemHighlightEvaluator.TryGetPrimaryThreshold(salvage, out var thr));
        Assert.Equal(3, thr);
    }
}
