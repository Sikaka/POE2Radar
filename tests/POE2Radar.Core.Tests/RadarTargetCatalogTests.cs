using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class RadarTargetCatalogTests
{
    [Fact]
    public void NormalizeTilePath_StripsColonSuffixAndReplacesTdtx()
    {
        var normalized = WildcardMatcher.NormalizeTilePath(
            "Metadata/Terrain/Woods/AreaTransitions/FallenTreeSlash_in.tdtx:2-y:1");
        Assert.Equal("Metadata/Terrain/Woods/AreaTransitions/FallenTreeSlash_in.tdt", normalized);
    }

    [Fact]
    public void MatchesArea_SupportsWildcardsCaseInsensitively()
    {
        Assert.True(WildcardMatcher.MatchesArea("MapSunTemple_NoBoss", "MapSunTemple*"));
        Assert.True(WildcardMatcher.MatchesArea("sanctum_floor2", "Sanctum*"));
        Assert.False(WildcardMatcher.MatchesArea("MapBluff", "MapSunTemple*"));
    }

    [Fact]
    public void SharedCatalog_MatchesNewZoneAndTdtFromExCore2Targets()
    {
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "G1_1",
            "Metadata/Terrain/Woods/Lumbermill/EncampmentFront_01.tdt");
        Assert.Equal("Clearfell Encampment", label);
    }

    [Fact]
    public void SharedCatalog_MatchesAlternativesAndNormalizesTdtxSuffix()
    {
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "G1_2",
            "Metadata/Terrain/Woods/AreaTransitions/FallenTreeWoods_out.tdtx:4-y:1");
        Assert.Equal("Mud Burrow", label);
    }

    [Fact]
    public void SharedCatalog_MatchesWildcardAreaUsingShortTileName()
    {
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "MapSunTemple_1",
            "Metadata/Terrain/Maps/SunTemple/SomeTile.tdt",
            tileName: "stairsup");
        Assert.Equal("Stairs Up", label);
    }

    [Fact]
    public void SharedCatalog_MatchesGlobalEntranceShortName()
    {
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "MapRandomEndgame",
            "Metadata/Terrain/Maps/Random/SomeTile.tdt",
            tileName: "entrancedown");
        Assert.Equal("Entrance Down", label);
    }

    [Fact]
    public void SharedCatalog_DoesNotMatchRoomGatedWildcardWithoutRooms()
    {
        // "*" area has Name="*" with Rooms=["*boss*"] and Rooms=["*rune*"].
        // Without room graph data, these must never match arbitrary terrain tiles.
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "G1_2",
            "Metadata/Terrain/Woods/PlainGround_01.tdt");
        Assert.Null(label);
    }

    [Fact]
    public void SharedCatalog_DoesNotMatchEntityTargetsOnTerrainTiles()
    {
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "Sanctum_1",
            "Metadata/Terrain/Gallows/Leagues/Sanctum/Objects/SanctumGenericLever");
        Assert.Null(label);
    }

    [Fact]
    public void CustomLandmarkData_PreservesExistingCuratedAndFallsBackToRadarTargets()
    {
        // Existing POE2Radar curated entry still takes priority
        Assert.Equal(
            "Beira of the Rotten (10% Cold Res)",
            CustomLandmarkData.TryMatch("G1_2", "Metadata/Terrain/Woods/Slash/HagWitchArena_01.tdt"));

        // New zone & transition from exCore2/Radar targets.json now resolves via fallback
        Assert.Equal(
            "Clearfell Encampment",
            CustomLandmarkData.TryMatch("G1_1", "Metadata/Terrain/Woods/Lumbermill/EncampmentFront_01.tdt"));
        Assert.Equal(
            "Hunting Grounds",
            CustomLandmarkData.TryMatch("G1_13_1", "Metadata/Terrain/Woods/AreaTransitions/cliff_gate_transition_01.tdt"));
        Assert.Equal(
            "5% Maximum Life",
            CustomLandmarkData.TryMatch("P2_1", "Metadata/Terrain/Interlude/Part2/P2_1/Forge_Transition.tdt"));
    }

    [Fact]
    public void CustomLandmarkData_HandlesEmptyInputsSafely()
    {
        Assert.Null(CustomLandmarkData.TryMatch("", ""));
        Assert.Null(CustomLandmarkData.TryMatch("G1_2", ""));
    }

    [Fact]
    public void SharedCatalog_ShortNamePatternsDoNotSubstringMatchFullTdtPathsWhenTileNameIsNull()
    {
        // Global "*" has short-name rules like "boss", "entrance", "waypoint", "stairsup" and G3_2_2 has "door".
        // They must NOT falsely trigger on decorative .tdt paths when tileName is null.
        Assert.Null(RadarTargetCatalog.Shared.TryMatchTile(
            "G3_2_2",
            "Metadata/Terrain/Props/Decorative_Vault_Door_01.tdt",
            tileName: null));
        Assert.Null(RadarTargetCatalog.Shared.TryMatchTile(
            "MapRandom",
            "Metadata/Terrain/Props/Random_Waypoint_Debris.tdt",
            tileName: null));
    }

    [Fact]
    public void SharedCatalog_AreaPrecedence_ExactBeatsWildcardBeatsGlobal()
    {
        // MapSwampTower defines exact stairsup => "Stairs", overriding global "*" stairsup => "Stairs Up".
        Assert.Equal(
            "Stairs",
            RadarTargetCatalog.Shared.TryMatchTile("MapSwampTower", "Metadata/Terrain/Dummy.tdt", tileName: "stairsup"));

        // Wildcard MapSunTemple* overrides global "*" on a synthetic catalog with differing labels.
        var catalog = RadarTargetCatalog.Parse("""
        {
          "MapSunTemple_Exact": [{ "Name": "stairsup", "DisplayName": "Exact Stairs" }],
          "MapSunTemple*": [{ "Name": "stairsup", "DisplayName": "Wildcard Stairs" }],
          "*": [{ "Name": "stairsup", "DisplayName": "Global Stairs" }]
        }
        """);
        Assert.Equal("Exact Stairs", catalog.TryMatchTile("MapSunTemple_Exact", "", "stairsup"));
        Assert.Equal("Wildcard Stairs", catalog.TryMatchTile("MapSunTemple_2", "", "stairsup"));
        Assert.Equal("Global Stairs", catalog.TryMatchTile("OtherMap", "", "stairsup"));
    }

    [Fact]
    public void SharedCatalog_RoomGatedParentStillResolvesUngatedAlternatives()
    {
        // G1_2 Beira entry has parent Name="*" with Rooms=["*boss_hagwitch*"] plus ungated .tdt Alternatives.
        var label = RadarTargetCatalog.Shared.TryMatchTile(
            "G1_2",
            "Metadata/Terrain/Woods/Slash/HagWitchArena_01.tdt");
        Assert.Equal("Beira of the Rotten (10% Cold Resistance)", label);
    }

    [Fact]
    public void WildcardMatcher_SupportsQuestionMarkMidWildcardAndBacktracking()
    {
        Assert.True(WildcardMatcher.IsLikeMatch("Map_A1_End", "map_?1_*"));
        Assert.True(WildcardMatcher.IsLikeMatch("aaabbbccc", "*bbb*"));
        Assert.True(WildcardMatcher.IsLikeMatch("ababc", "*abc"));
        Assert.False(WildcardMatcher.IsLikeMatch("Map_AB1_End", "map_?1_*"));
    }

    [Fact]
    public void SharedCatalog_SkipsShortNameRuleWhenAreaAlreadyHasRoomRuleForSameLabel()
    {
        // G2_4_2 has a Rooms:["*landmark*"] rule for "Golden Tomb (Spirit Gem Level 7)" plus a noisy
        // decorative short-name rule "diagonal_trim" for the same label. Only the room rule should fire.
        Assert.Null(RadarTargetCatalog.Shared.TryMatchTile(
            "G2_4_2",
            "Metadata/Terrain/Desert/Maraketh/Floor/Thickwall_Floortrim_CvDiag_01.tdt",
            tileName: "diagonal_trim"));
        Assert.Equal(
            "Golden Tomb (Spirit Gem Level 7)",
            RadarTargetCatalog.Shared.TryMatchRoom("G2_4_2", "Metadata/Terrain/Gallows/Act2/2_4_1/Rooms/Unique/landmark.arm"));
    }

    [Fact]
    public void SharedCatalog_DropsOverlayRoomRuleShadowedByEntityTargetForSameLabel()
    {
        // G2_8 has an overlay room rule (*overlay_superman*) and an active Entity rule (SpireCorpseChest)
        // both labeled "Fallen Dekhara (+2 Passive Skill Points)". Overlay candidates must be skipped so
        // only the active in-world entity marks the real location.
        Assert.Null(RadarTargetCatalog.Shared.TryMatchRoom(
            "G2_8",
            "Metadata/Terrain/Gallows/Act2/2_8/Rooms/Overlays/overlay_superman.arm"));
    }

    [Fact]
    public void SharedCatalog_MatchesEntityTargetForAreaAndWildcardArea()
    {
        Assert.Equal(
            "Fallen Dekhara (+2 Passive Skill Points)",
            RadarTargetCatalog.Shared.TryMatchEntity("G2_8", "Metadata/Chests/SpireCorpseChest"));
        Assert.Equal(
            "Venom Vial (Bonus Choice)",
            RadarTargetCatalog.Shared.TryMatchEntity("G3_4", "Metadata/Chests/QuestChests/SnakePit/SnakeLadyPotionChest"));
        Assert.Equal(
            "Lever",
            RadarTargetCatalog.Shared.TryMatchEntity("Sanctum_Floor1", "Metadata/Terrain/Gallows/Leagues/Sanctum/Objects/SanctumGenericLever"));
        Assert.Null(RadarTargetCatalog.Shared.TryMatchEntity("G1_1", "Metadata/Chests/SpireCorpseChest"));
    }

    [Fact]
    public void SharedCatalog_GenericBossRoomSkipsEntranceTransitionAndOverlayRooms()
    {
        Assert.Null(RadarTargetCatalog.Shared.TryMatchRoom(
            "G2_4_2",
            "Metadata/Terrain/Gallows/Act2/2_4_2/Rooms/Unique/bossentrance_side_01.arm"));
        Assert.Null(RadarTargetCatalog.Shared.TryMatchRoom(
            "G2_4_2",
            "Metadata/Terrain/Act2/Rooms/Unique/bosstransition_01.arm"));
        Assert.Null(RadarTargetCatalog.Shared.TryMatchRoom(
            "G2_4_2",
            "Metadata/Terrain/Act2/Rooms/Overlays/overlay_boss_01.arm"));

        Assert.Equal(
            "Boss Room",
            RadarTargetCatalog.Shared.TryMatchRoom("G2_4_2", "Metadata/Terrain/Act2/Rooms/Unique/boss_01.arm"));
        Assert.Equal(
            "Boss Room",
            RadarTargetCatalog.Shared.TryMatchRoom("G2_4_2", "Metadata/Terrain/Act2/Rooms/Unique/bossroom_01.arm"));
    }
}
