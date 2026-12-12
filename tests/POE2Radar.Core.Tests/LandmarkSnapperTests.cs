using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class LandmarkSnapperTests
{
    [Fact]
    public void ComputeClusterCenter_WithoutTerrain_ReturnsTileCenterNotCorner()
    {
        var cluster = new List<(int tx, int ty)> { (2, 3) };
        var center = LandmarkSnapper.ComputeClusterCenter(cluster, tileGridCells: 23, terrain: null);

        Assert.Equal(2.5f * 23f, center.X, precision: 3);
        Assert.Equal(3.5f * 23f, center.Y, precision: 3);
    }

    [Fact]
    public void ComputeClusterCenter_SnapsToWalkableCellInsideTileWhenTileCenterIsBlocked()
    {
        const int size = 23;
        const int width = 69;
        const int height = 69;
        var walk = new byte[width * height];

        // Tile (1, 1) covers x in [23..45], y in [23..45]. Its center is (34, 34) which is blocked.
        // Place a walkable doorway inside the same tile at (26, 40).
        walk[40 * width + 26] = 1;
        var terrain = new Poe2Live.TerrainData(walk, width, height);

        var center = LandmarkSnapper.ComputeClusterCenter([(1, 1)], size, terrain);

        Assert.Equal(26f, center.X);
        Assert.Equal(40f, center.Y);
    }

    [Fact]
    public void ComputeClusterCenter_ExpandsBeyondAStarSnapRadiusWhenEntireTileIsBlocked()
    {
        const int size = 23;
        const int width = 100;
        const int height = 100;
        var walk = new byte[width * height];

        // Tile (1, 1) center is (34.5, 34.5), completely blocked.
        // Place nearest walkable cell 12 cells away at (47, 34) — outside A*'s 8-cell snap radius.
        walk[34 * width + 47] = 1;
        var terrain = new Poe2Live.TerrainData(walk, width, height);

        var center = LandmarkSnapper.ComputeClusterCenter([(1, 1)], size, terrain);

        Assert.Equal(47f, center.X);
        Assert.Equal(34f, center.Y);
    }

    [Fact]
    public void ComputeClusterCenter_WeightsWalkableTilesOverBlockedTilesInMultiTileCluster()
    {
        const int size = 23;
        const int width = 120;
        const int height = 120;
        var walk = new byte[width * height];

        // Tile (1, 1) center (34, 34) is walkable; tiles (2, 1) and (3, 1) are completely blocked.
        walk[34 * width + 34] = 1;
        var terrain = new Poe2Live.TerrainData(walk, width, height);

        var center = LandmarkSnapper.ComputeClusterCenter([(1, 1), (2, 1), (3, 1)], size, terrain);

        Assert.Equal(34f, center.X);
        Assert.Equal(34f, center.Y);
    }

    [Fact]
    public void ComputeClusterCenter_AllUnwalkableTerrainOrOutOfBounds_FallsBackCleanly()
    {
        const int width = 46;
        const int height = 46;
        var terrain = new Poe2Live.TerrainData(new byte[width * height], width, height);

        var center = LandmarkSnapper.ComputeClusterCenter([(5, 5)], tileGridCells: 23, terrain);

        Assert.InRange(center.X, 0f, width - 1f);
        Assert.InRange(center.Y, 0f, height - 1f);
    }

    [Fact]
    public void ComputeClusterCenter_BorderClippedRingSearch_FindsWalkableCellOnTopAndBottomEdge()
    {
        const int width = 30;
        const int height = 30;
        var walk = new byte[width * height];

        // Tile (0, 0) with tileGridCells=10 has center (5, 5). Put the ONLY walkable cell on top edge y=0 at x=12
        // (radius r=7 clips snappedY - r = -2 < 0, so the top horizontal edge is skipped and y=0 must be visited by vertical pass).
        walk[0 * width + 12] = 1;
        var terrain = new Poe2Live.TerrainData(walk, width, height);

        var topSnap = LandmarkSnapper.ComputeClusterCenter([(0, 0)], tileGridCells: 10, terrain);
        Assert.Equal(12f, topSnap.X);
        Assert.Equal(0f, topSnap.Y);

        // Same check on bottom border y = height - 1 with tile center clamped near bottom edge.
        var walkBottom = new byte[width * height];
        walkBottom[(height - 1) * width + 18] = 1;
        var terrainBottom = new Poe2Live.TerrainData(walkBottom, width, height);

        var bottomSnap = LandmarkSnapper.ComputeClusterCenter([(2, 2)], tileGridCells: 10, terrainBottom);
        Assert.Equal(18f, bottomSnap.X);
        Assert.Equal(height - 1f, bottomSnap.Y);
    }

    [Fact]
    public void ComputeClusterCenter_EmptyClusterOrMalformedTerrain_ReturnsFallbackWithoutThrowing()
    {
        var empty = LandmarkSnapper.ComputeClusterCenter([], tileGridCells: 23, terrain: null);
        Assert.Equal(System.Numerics.Vector2.Zero, empty);

        var invalidCell = LandmarkSnapper.ComputeClusterCenter([(1, 1)], tileGridCells: 0, terrain: null);
        Assert.Equal(System.Numerics.Vector2.Zero, invalidCell);

        // Truncated walkable buffer must fall back to geometric tile center instead of throwing IndexOutOfRangeException.
        var truncated = new Poe2Live.TerrainData(new byte[10], Width: 50, Height: 50);
        var center = LandmarkSnapper.ComputeClusterCenter([(1, 1)], tileGridCells: 23, truncated);
        Assert.Equal(1.5f * 23f, center.X, precision: 3);
        Assert.Equal(1.5f * 23f, center.Y, precision: 3);
    }
}
