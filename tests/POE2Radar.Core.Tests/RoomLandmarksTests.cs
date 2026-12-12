using NumVec2 = System.Numerics.Vector2;
using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class RoomLandmarksTests
{
    [Fact]
    public void TryMatchRoom_MatchesAreaSpecificAndGlobalRoomRules()
    {
        Assert.Equal(
            "Skill Gem Level 1",
            RadarTargetCatalog.Shared.TryMatchRoom("G1_2", "Metadata/Terrain/Woods/Rooms/Unique/campsite_1.arm"));

        Assert.Equal(
            "Boss Room",
            RadarTargetCatalog.Shared.TryMatchRoom("MapRandom", "Metadata/Terrain/Maps/Rooms/boss_arena_1.arm"));
        Assert.Equal(
            "Rune",
            RadarTargetCatalog.Shared.TryMatchRoom("MapRandom", "Metadata/Terrain/Maps/Rooms/rune_shrine_1.arm"));
    }

    [Fact]
    public void TryMatchRoom_Precedence_ExactBeatsWildcardBeatsGlobalBeatsUniversalFallback()
    {
        var catalog = RadarTargetCatalog.Parse("""
        {
          "MapCustom_Exact": [{ "Name": "*", "Rooms": ["*exit*"], "DisplayName": "Exact Exit" }],
          "MapCustom*": [{ "Name": "*", "Rooms": ["*exit*"], "DisplayName": "Wildcard Exit" }],
          "*": [{ "Name": "*", "Rooms": ["*special_room*"], "DisplayName": "Global Special" }]
        }
        """);

        Assert.Equal("Exact Exit", catalog.TryMatchRoom("MapCustom_Exact", "Metadata/Terrain/Rooms/Unique/exit_1.arm"));
        Assert.Equal("Wildcard Exit", catalog.TryMatchRoom("MapCustom_2", "Metadata/Terrain/Rooms/Unique/exit_1.arm"));
        Assert.Equal("Global Special", catalog.TryMatchRoom("OtherMap", "Metadata/Terrain/Rooms/special_room_1.arm"));
        Assert.Equal("Exit", catalog.TryMatchRoom("OtherMap", "Metadata/Terrain/Rooms/Unique/exit_1.arm"));
    }

    [Fact]
    public void TryMatchRoom_UniversalFallbackDetectsUniqueEntranceAndExitRooms()
    {
        Assert.Equal(
            "Entrance",
            RadarTargetCatalog.Shared.TryMatchRoom("G1_14", "Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/entrance_1.arm"));
        Assert.Equal(
            "Exit",
            RadarTargetCatalog.Shared.TryMatchRoom("G1_14", "Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm"));

        Assert.Null(
            RadarTargetCatalog.Shared.TryMatchRoom("G1_14", "Metadata/Terrain/Gallows/Act1/1_14/Rooms/Alleyways/alleyway_corner_2.arm"));
    }

    [Fact]
    public void RoomLandmarkMerger_AddsUnmatchedRoomAndSnapsToWalkable()
    {
        const int cell = 23;
        const int width = 230;
        const int height = 230;
        var walk = new byte[width * height];
        walk[80 * width + 80] = 1;
        var terrain = new Poe2Live.TerrainData(walk, width, height);

        var landmarks = new List<Poe2Live.Landmark>();
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm", 2, 2, 4, 4),
            new("Metadata/Terrain/Gallows/Act1/1_14/Rooms/Alleyways/alleyway_corner_2.arm", 5, 5, 6, 6),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G1_14", rooms, cell, terrain);

        var added = Assert.Single(landmarks);
        Assert.Equal("Exit", added.CuratedName);
        Assert.Equal(80f, added.Center.X);
        Assert.Equal(80f, added.Center.Y);
    }

    [Fact]
    public void RoomLandmarkMerger_SkipsRoomWhenCuratedOrOverlappingLandmarkAlreadyInsideBounds()
    {
        var landmarks = new List<Poe2Live.Landmark>
        {
            // Sits on the exact min boundary (2 * 23 = 46)
            new("Manor_GrandEntrance_Transition_01", "Metadata/Terrain/Woods/Manor/Manor_GrandEntrance_Transition_01.tdt",
                new NumVec2(46f, 46f), 12, "Oghams Manor"),
        };
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm", 2, 2, 4, 4),
            // Two overlapping boss rooms elsewhere -> only the first should be emitted
            new("Metadata/Terrain/Maps/Rooms/boss_arena_1.arm", 8, 8, 10, 10),
            new("Metadata/Terrain/Maps/Rooms/boss_arena_2.arm", 8, 8, 10, 10),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G1_14", rooms, tileGridCells: 23, terrain: null);

        Assert.Equal(2, landmarks.Count);
        Assert.Equal("Oghams Manor", landmarks[0].CuratedName);
        Assert.Equal("Boss Room", landmarks[1].CuratedName);
    }

    [Fact]
    public void RoomLandmarkMerger_DoesNotSuppressDistinctSpecificRoomBecauseOfUnrelatedLandmarkOnEdge()
    {
        // An unrelated landmark ("Keth") touches the edge of superunique_01.arm ("Rare Jewel Beetle").
        // Because "Rare Jewel Beetle" is a distinct specific label, it must still be emitted.
        var landmarks = new List<Poe2Live.Landmark>
        {
            new("KethEntrance_01", "Metadata/Terrain/Desert/Maraketh/Features/KethEntrance_01.tdt",
                new NumVec2(30 * 23f, 48 * 23f), 9, "Keth"),
        };
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act2/2_4_1/Rooms/Unique/superunique_01.arm", 30, 48, 37, 61),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G2_4_2", rooms, tileGridCells: 23, terrain: null);

        Assert.Equal(2, landmarks.Count);
        Assert.Contains(landmarks, l => l.CuratedName == "Rare Jewel Beetle");
    }

    [Fact]
    public void RoomLandmarkMerger_HonorsUserSuppressionViaRoomLabelLookup()
    {
        var landmarks = new List<Poe2Live.Landmark>();
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm", 2, 2, 4, 4),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(
            landmarks, "G1_14", rooms, tileGridCells: 23, terrain: null,
            roomLabelLookup: (_, _) => null);

        Assert.Empty(landmarks);
    }

    [Fact]
    public void RoomLandmarkMerger_IgnoresInvalidRoomBoundsAndZeroTileSize()
    {
        var landmarks = new List<Poe2Live.Landmark>();
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm", 10, 10, 5, 5),
            new("Metadata/Terrain/Gallows/Act1/1_14/Rooms/Unique/exit_1.arm", -1, 0, 2, 2),
            new("", 1, 1, 2, 2),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G1_14", rooms, tileGridCells: 23, terrain: null);
        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G1_14", [new("Metadata/Terrain/Rooms/Unique/exit_1.arm", 1, 1, 2, 2)], tileGridCells: 0, terrain: null);

        Assert.Empty(landmarks);
    }

    [Fact]
    public void RoomLandmarkMerger_SuppressesAmbiguousRepeatedGenericBossRooms()
    {
        var landmarks = new List<Poe2Live.Landmark>();
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Act2/Rooms/Unique/boss_01.arm", 5, 5, 10, 10),
            new("Metadata/Terrain/Act2/Rooms/Unique/boss_02.arm", 25, 25, 30, 30),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G2_99", rooms, tileGridCells: 23, terrain: null);

        Assert.DoesNotContain(landmarks, l => l.CuratedName == "Boss Room");
    }

    [Fact]
    public void RoomLandmarkMerger_RecordsMatchedEntryIndicesForSpecificAreaRooms()
    {
        var landmarks = new List<Poe2Live.Landmark>();
        var matchedEntries = new HashSet<int>();
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act3/3_3/Rooms/landmark_01.arm", 4, 4, 8, 8),
        };

        RoomLandmarkMerger.AppendRoomLandmarks(landmarks, "G3_3", rooms, tileGridCells: 23, terrain: null, matchedEntryIndices: matchedEntries);

        var lm = Assert.Single(landmarks);
        Assert.Contains("Troubled Camp", lm.CuratedName);
        Assert.NotEmpty(matchedEntries);
    }

    [Fact]
    public void RoomLandmarkMerger_PrimaryRoomNotShadowedByItsOwnAlternativeTileWhenFilteredInTwoPhases()
    {
        var altCampRule = RadarTargetCatalog.Shared.TryMatchTileRule(
            "G3_3",
            "Metadata/Terrain/Jungle/JungleExterior/RuinedThinwall/JungleDepths_Cv_FootwallEnd_01.tdt")!;
        var primaryLm = new Poe2Live.Landmark("The Venom Crypts", "Metadata/Terrain/Jungle/JungleExterior/AreaTransitions/JungleDepths_to_SnakePit.tdt",
            new NumVec2(1326f, 1532f), 36, "The Venom Crypts");
        var altLm = new Poe2Live.Landmark("JungleDepths_Cv_FootwallEnd_01", "Metadata/Terrain/Jungle/JungleExterior/RuinedThinwall/JungleDepths_Cv_FootwallEnd_01.tdt",
            new NumVec2(140f, 140f), 9, "Troubled Camp (Armour Vendor) + Rare Gloves");

        var primary = new List<(Poe2Live.Landmark Item, RadarTargetCatalog.TileRule? Rule)> { (primaryLm, null) };
        var alternatives = new List<(Poe2Live.Landmark Item, RadarTargetCatalog.TileRule? Rule)> { (altLm, altCampRule) };
        var rooms = new List<Poe2Live.AreaRoom>
        {
            new("Metadata/Terrain/Gallows/Act3/3_3/Rooms/landmark_01.arm", 4, 4, 8, 8),
        };

        var matchedRooms = new HashSet<int>();
        var result = new List<Poe2Live.Landmark>();
        result.AddRange(RoomLandmarkMerger.FilterExceededOrShadowedTileRules(primary, matchedRooms));
        RoomLandmarkMerger.AppendRoomLandmarks(result, "G3_3", rooms, tileGridCells: 23, terrain: null, matchedEntryIndices: matchedRooms);
        result.AddRange(RoomLandmarkMerger.FilterExceededOrShadowedTileRules(alternatives, matchedRooms));

        Assert.Equal(2, result.Count);
        Assert.Contains(result, l => l.CuratedName == "The Venom Crypts");
        Assert.Contains(result, l => l.CuratedName != null && l.CuratedName.Contains("Troubled Camp") && l.Path.Contains("landmark_01.arm"));
    }
}
