using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>
/// Computes a landmark cluster's grid anchor at a walkable cell rather than a raw tile corner,
/// so markers sit on accessible ground and A* pathfinding does not fail when a transition tile's
/// geometric center falls inside a wall.
/// </summary>
public static class LandmarkSnapper
{
    private const int WalkableWeight = 100;
    private const int BlockedWeight = 1;

    /// <summary>
    /// Compute the grid coordinate for a spatial cluster of tile indices.
    /// When <paramref name="terrain"/> is unavailable, returns the geometric tile-center average.
    /// When walkable terrain is present, weights walkable tiles strongly and snaps to the nearest
    /// walkable cell inside the cluster or via expanding Chebyshev rings outward.
    /// </summary>
    public static NumVec2 ComputeClusterCenter(
        IReadOnlyList<(int tx, int ty)> cluster,
        int tileGridCells,
        Poe2Live.TerrainData? terrain)
    {
        if (cluster.Count == 0 || tileGridCells <= 0) return NumVec2.Zero;

        double rawSx = 0, rawSy = 0;
        for (var i = 0; i < cluster.Count; i++)
        {
            rawSx += (cluster[i].tx + 0.5) * tileGridCells;
            rawSy += (cluster[i].ty + 0.5) * tileGridCells;
        }
        var geoCenter = new NumVec2((float)(rawSx / cluster.Count), (float)(rawSy / cluster.Count));

        if (terrain is null || terrain.Width <= 0 || terrain.Height <= 0 ||
            terrain.Walkable.Length < (long)terrain.Width * terrain.Height)
            return geoCenter;

        var width = terrain.Width;
        var height = terrain.Height;
        var walk = terrain.Walkable;

        bool IsWalkable(int x, int y) =>
            (uint)x < (uint)width && (uint)y < (uint)height && walk[y * width + x] != 0;

        // First pass: check each tile in the cluster for walkable cells and build a walkable-weighted centroid.
        double weightedSx = 0, weightedSy = 0;
        long totalWeight = 0;
        var tileWalkableSamples = new List<(int x, int y)>();

        var sampleStep = Math.Max(1, (cluster.Count + 1023) / 1024);
        for (var i = 0; i < cluster.Count; i += sampleStep)
        {
            var (tx, ty) = cluster[i];
            var cx = (tx + 0.5) * tileGridCells;
            var cy = (ty + 0.5) * tileGridCells;

            var tileHasWalkable = false;
            var xMin = Math.Max(0, tx * tileGridCells);
            var yMin = Math.Max(0, ty * tileGridCells);
            var xMax = Math.Min(width - 1, (tx + 1) * tileGridCells - 1);
            var yMax = Math.Min(height - 1, (ty + 1) * tileGridCells - 1);

            if (xMin <= xMax && yMin <= yMax)
            {
                var midX = Math.Clamp((int)cx, xMin, xMax);
                var midY = Math.Clamp((int)cy, yMin, yMax);
                if (IsWalkable(midX, midY))
                {
                    tileHasWalkable = true;
                    tileWalkableSamples.Add((midX, midY));
                }
                else
                {
                    // Search inside the tile for its walkable cell closest to the tile center.
                    var bestDistSq = double.MaxValue;
                    var bestX = -1;
                    var bestY = -1;
                    for (var y = yMin; y <= yMax; y++)
                    {
                        var rowBase = y * width;
                        var dy = y - cy;
                        for (var x = xMin; x <= xMax; x++)
                        {
                            if (walk[rowBase + x] == 0) continue;
                            var dx = x - cx;
                            var d2 = dx * dx + dy * dy;
                            if (d2 < bestDistSq)
                            {
                                bestDistSq = d2;
                                bestX = x;
                                bestY = y;
                            }
                        }
                    }
                    if (bestX >= 0)
                    {
                        tileHasWalkable = true;
                        tileWalkableSamples.Add((bestX, bestY));
                    }
                }
            }

            var w = tileHasWalkable ? WalkableWeight : BlockedWeight;
            weightedSx += cx * w;
            weightedSy += cy * w;
            totalWeight += w;
        }

        var targetX = (float)(weightedSx / totalWeight);
        var targetY = (float)(weightedSy / totalWeight);

        var snappedX = Math.Clamp((int)MathF.Floor(targetX), 0, width - 1);
        var snappedY = Math.Clamp((int)MathF.Floor(targetY), 0, height - 1);
        if (IsWalkable(snappedX, snappedY))
            return new NumVec2(snappedX, snappedY);

        // Prefer the nearest walkable cell discovered inside the cluster's own tiles.
        if (tileWalkableSamples.Count > 0)
        {
            var bestX = tileWalkableSamples[0].x;
            var bestY = tileWalkableSamples[0].y;
            var bestDistSq = float.MaxValue;
            foreach (var (sx, sy) in tileWalkableSamples)
            {
                var dx = sx - targetX;
                var dy = sy - targetY;
                var d2 = dx * dx + dy * dy;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestX = sx;
                    bestY = sy;
                }
            }
            return new NumVec2(bestX, bestY);
        }

        // Entire cluster is blocked: expand in Chebyshev rings until hitting walkable terrain.
        var maxRadius = Math.Min(64, Math.Max(
            Math.Max(snappedX, width - 1 - snappedX),
            Math.Max(snappedY, height - 1 - snappedY)));

        for (var r = 1; r <= maxRadius; r++)
        {
            var xStart = Math.Max(0, snappedX - r);
            var xEnd = Math.Min(width - 1, snappedX + r);
            var yStart = Math.Max(0, snappedY - r);
            var yEnd = Math.Min(height - 1, snappedY + r);

            var found = false;
            var bestX = snappedX;
            var bestY = snappedY;
            var bestDistSq = float.MaxValue;

            void Consider(int x, int y)
            {
                if (!IsWalkable(x, y)) return;
                var dx = x - targetX;
                var dy = y - targetY;
                var d2 = dx * dx + dy * dy;
                if (!found || d2 < bestDistSq)
                {
                    found = true;
                    bestDistSq = d2;
                    bestX = x;
                    bestY = y;
                }
            }

            if (snappedY - r >= 0)
                for (var x = xStart; x <= xEnd; x++) Consider(x, snappedY - r);
            if (snappedY + r < height)
                for (var x = xStart; x <= xEnd; x++) Consider(x, snappedY + r);
            var vyStart = snappedY - r >= 0 ? yStart + 1 : yStart;
            var vyEnd = snappedY + r < height ? yEnd - 1 : yEnd;
            if (snappedX - r >= 0)
                for (var y = vyStart; y <= vyEnd; y++) Consider(snappedX - r, y);
            if (snappedX + r < width)
                for (var y = vyStart; y <= vyEnd; y++) Consider(snappedX + r, y);

            if (found) return new NumVec2(bestX, bestY);
        }

        // Retain the local position when no nearby walkable cell exists. The draw-only path
        // planner can still try its own nearest-reachable fallback without relocating the icon.
        return new NumVec2(snappedX, snappedY);
    }
}
