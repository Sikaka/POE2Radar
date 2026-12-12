using POE2Radar.Core.Game;
using POE2Radar.Core.Pathfinding;
using POE2Radar.Overlay;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Navigation;
using POE2Radar.Overlay.Web;
using Xunit;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Tests;

public sealed class NavigationAndAutoRadarTests
{
    private sealed class GridReader(byte[] walk, int w, int h) : ICellReader
    {
        public int Width => w;
        public int Height => h;
        public int Read(int x, int y) => walk[y * w + x];
    }

    [Fact]
    public void AStar_DisconnectedGoal_ReturnsNoPathByDefaultAndNearestReachableWhenPartialFallbackEnabled()
    {
        const int w = 20, h = 10;
        var walk = new byte[w * h];
        Array.Fill(walk, (byte)1);
        // Solid vertical wall at x = 10 separating left (0..9) from right (11..19)
        for (var y = 0; y < h; y++) walk[y * w + 10] = 0;

        var astar = new AStar(w, h);
        var reader = new GridReader(walk, w, h);

        var strict = astar.FindPath(reader, new PathCell(2, 5), new PathCell(18, 5), flatCost: true, allowPartialFallback: false);
        Assert.False(strict.Found);

        var partial = astar.FindPath(reader, new PathCell(2, 5), new PathCell(18, 5), flatCost: true, allowPartialFallback: true);
        Assert.True(partial.Found);
        Assert.Equal(new PathCell(2, 5), partial.Cells[0]);
        Assert.Equal(new PathCell(9, 5), partial.Cells[^1]);
    }

    [Fact]
    public void PathPlanner_ExhaustedNodeBudget_ReturnsPartialProgressRouteInsteadOfEmpty()
    {
        const int w = 80, h = 10;
        var walk = new byte[w * h];
        Array.Fill(walk, (byte)1);
        var terrain = new Poe2Live.TerrainData(walk, w, h);
        var planner = new PathPlanner();

        var waypoints = planner.Plan(terrain, (2, 5), (75, 5), maxNodes: 20);
        Assert.True(waypoints.Count >= 2);
        Assert.True(waypoints[^1].x > 10);
    }

    [Fact]
    public void AStar_BoxedInStartWithNoProgress_ReturnsNoPathEvenWithPartialFallback()
    {
        const int w = 10, h = 10;
        var walk = new byte[w * h];
        walk[2 * w + 2] = 1; // single isolated walkable cell at start
        walk[8 * w + 8] = 1; // isolated goal

        var astar = new AStar(w, h);
        var result = astar.FindPath(new GridReader(walk, w, h), new PathCell(2, 2), new PathCell(8, 8), flatCost: true, allowPartialFallback: true);
        Assert.False(result.Found);
    }

    [Fact]
    public void RadarTargetCatalog_TryMatchRoom_RecognizesCheckpointRoomsAcrossWholeMap()
    {
        Assert.Equal(
            "Checkpoint",
            RadarTargetCatalog.Shared.TryMatchRoom("G2_10_1", "Metadata/Terrain/Gallows/Act2/2_10_1/Rooms/Cavern/checkpoint_cc_02.arm"));
        Assert.Equal(
            "Checkpoint",
            RadarTargetCatalog.Shared.TryMatchRoom("MapRandom", "Metadata/Terrain/Maps/Rooms/checkpoint_01.arm"));
    }

    [Fact]
    public void DisplayRules_BuildDefault_IncludesToggleableMagicAndNormalChestsDisabledByDefault()
    {
        var rules = DisplayRules.BuildDefault(new RadarStyles(), showMonsters: true, watched: []);
        var magic = Assert.Single(rules, r => r.Name == "Chest · Magic");
        var normal = Assert.Single(rules, r => r.Name == "Chest · Normal");

        Assert.False(magic.Enabled);
        Assert.Equal("Magic", magic.Rarity);
        Assert.Contains("Chest", magic.Categories);

        Assert.False(normal.Enabled);
        Assert.Equal("Normal", normal.Rarity);
        Assert.Contains("Chest", normal.Categories);
    }

    [Fact]
    public void AutoRadarMatcher_HonorsMasterToggleAndPerCategorySelections()
    {
        var exitTarget = new NavTarget("t:exit", "Mawdun Mine", NumVec2.Zero, "Metadata/Terrain/Desert/Quarry/Features/MiningShaftCrane.tdt", IsEntity: false, AutoPath: false);
        var bossTarget = new NavTarget("t:boss", "Boss Room", NumVec2.Zero, "Metadata/Terrain/Maps/Rooms/boss_arena_1.arm", IsEntity: false, AutoPath: false);
        var wpTarget   = new NavTarget("e:1", "Waypoint", NumVec2.Zero, "Metadata/MiscellaneousObjects/Waypoint", IsEntity: true, AutoPath: false);
        var cpTarget   = new NavTarget("t:cp", "Checkpoint", NumVec2.Zero, "Metadata/Terrain/Gallows/Act2/2_10_1/Rooms/Cavern/checkpoint_cc_02.arm", IsEntity: false, AutoPath: false);
        var mechTarget = new NavTarget("e:2", "Ritual", NumVec2.Zero, "Metadata/Terrain/Leagues/Ritual/RitualAltar", IsEntity: true, AutoPath: false);

        // Master OFF selects nothing
        var off = new AutoRadarSettings { Enabled = false, Transitions = true, Bosses = true, Waypoints = true, Checkpoints = true, Mechanics = true };
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(exitTarget, off));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(bossTarget, off));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(wpTarget, off));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(cpTarget, off));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(mechTarget, off));

        // Only Transitions ON -> selects only exit/entrance, NOT boss/wp/cp/mechanics
        var onlyExits = new AutoRadarSettings { Enabled = true, Transitions = true, Bosses = false, Waypoints = false, Checkpoints = false, Mechanics = false };
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(exitTarget, onlyExits));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(bossTarget, onlyExits));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(wpTarget, onlyExits));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(cpTarget, onlyExits));
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(mechTarget, onlyExits));

        // Each category independently toggles its targets
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(bossTarget, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = true, Waypoints = false, Checkpoints = false, Mechanics = false }));
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(wpTarget, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = false, Waypoints = true, Checkpoints = false, Mechanics = false }));
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(cpTarget, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = false, Waypoints = false, Checkpoints = true, Mechanics = false }));
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(mechTarget, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = false, Waypoints = false, Checkpoints = false, Mechanics = true }));

        // Unique monster entity without "boss" in its name still classifies as Boss via IsUniqueBoss
        var uniqueMob = new NavTarget("e:99", "Rathbreaker", NumVec2.Zero, "Metadata/Monsters/Hyena/Rathbreaker", IsEntity: true, IsUniqueBoss: true);
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(uniqueMob, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = true, Waypoints = false, Checkpoints = false, Mechanics = false }));

        // Unique Strongbox must classify as Mechanic, NOT Boss
        var uniqueStrongbox = new NavTarget("e:100", "Unique Strongbox", NumVec2.Zero, "Metadata/Chests/StrongBoxes/UniqueStrongbox", IsEntity: true);
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(uniqueStrongbox, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = true, Waypoints = false, Checkpoints = false, Mechanics = false }));
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(uniqueStrongbox, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = false, Waypoints = false, Checkpoints = false, Mechanics = true }));

        // Non-exit quest/reward landmark classifies as Mechanic, NOT Transition
        var rewardLandmark = new NavTarget("t:renly", "Renly's Tools (Salvaging Bench)", NumVec2.Zero, "Metadata/Terrain/Woods/Village/Blacksmith_Large.tdt", IsEntity: false);
        Assert.False(AutoRadarMatcher.ShouldAutoSelect(rewardLandmark, onlyExits));
        Assert.True(AutoRadarMatcher.ShouldAutoSelect(rewardLandmark, new AutoRadarSettings { Enabled = true, Transitions = false, Bosses = false, Waypoints = false, Checkpoints = false, Mechanics = true }));
    }

    [Fact]
    public void RouteTracker_EmptyResultDoesNotThrashImmediateReplanUntilPlayerOrGoalMoves()
    {
        var tracker = new RouteTracker();
        var player = new NumVec2(100, 100);
        var goal = new NumVec2(500, 500);

        // First call before any plan → must request replan immediately
        Assert.True(tracker.ShouldReplan(player, goal));
        tracker.MarkReplanRequested(player);

        // Apply empty result (unreachable / already at closest frontier)
        tracker.ApplyResult(Array.Empty<(int, int)>(), goal);

        // Standing still right after empty result → must NOT thrash immediately
        Assert.False(tracker.ShouldReplan(player, goal));
    }
}
