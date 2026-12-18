using GridPoint = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>Campaign supply estimates from the static tile layout and collision grid alone.</summary>
public static class SupplyTerrain
{
    // Virtual landmark path. Matching the raw blank tile would highlight unrelated terrain.
    public const string Path = "Estimate/Conquerors/Supplies";
    public const string Label = "Supplies?";
    private const int Tile = Poe2.Terrain.TileGridCells;
    private const int Span = 3 * Tile;

    public static bool IsBlank(string path) =>
        System.IO.Path.GetFileName(path).StartsWith("forced_blank", StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase);

    public static IEnumerable<Poe2Live.Landmark> Estimates(
        Poe2Live.TerrainData grid, HashSet<(int X, int Y)> blankTiles)
    {
        var candidates = new List<(GridPoint Center, int Interior)>();
        foreach (var (tx, ty) in blankTiles)
        {
            var x = tx * Tile;
            var y = ty * Tile;
            if (x < 0 || y < 0 || x + Span > grid.Width || y + Span > grid.Height) continue;
            if (!FullBlock(blankTiles, tx, ty)) continue;

            // Confirmed samples span 66.9–75.8% walkable overall. The central tile is
            // mostly blocked (0–125 of 529 cells), unlike other similarly open clearings.
            var interior = CountOpen(grid, x + Tile, y + Tile, Tile);
            if (interior > Tile * Tile / 4) continue;
            var open = CountOpen(grid, x, y, Span);
            if (open < Span * Span * 0.65 || open > Span * Span * 0.76) continue;
            candidates.Add((new GridPoint(x + Span / 2f, y + Span / 2f), interior));
        }

        // Overlapping 3x3 windows can describe the same encounter. Keep the most obstructed center.
        var kept = new List<GridPoint>();
        foreach (var (center, _) in candidates.OrderBy(c => c.Interior)
                     .ThenBy(c => c.Center.Y).ThenBy(c => c.Center.X))
        {
            if (kept.Any(other => Math.Abs(other.X - center.X) < Span && Math.Abs(other.Y - center.Y) < Span))
                continue;
            kept.Add(center);
            yield return new Poe2Live.Landmark(Label, Path, center, 9);
        }
    }

    private static bool FullBlock(HashSet<(int X, int Y)> tiles, int x, int y)
    {
        for (var dy = 0; dy < 3; dy++)
            for (var dx = 0; dx < 3; dx++)
                if (!tiles.Contains((x + dx, y + dy))) return false;
        return true;
    }

    private static int CountOpen(Poe2Live.TerrainData grid, int x, int y, int size)
    {
        var open = 0;
        for (var row = y; row < y + size; row++)
            foreach (var cell in grid.Walkable.AsSpan(row * grid.Width + x, size))
                open += cell;
        return open;
    }

    public static bool Contains(GridPoint center, GridPoint point) =>
        Math.Abs(point.X - center.X) <= Span / 2f && Math.Abs(point.Y - center.Y) <= Span / 2f;

    // The midpoint often lies inside the obstacle. Route to the closest walkable cell in the block.
    public static GridPoint Approach(Poe2Live.TerrainData grid, GridPoint center)
    {
        var best = center;
        var bestDistance = float.PositiveInfinity;
        var x0 = (int)(center.X - Span / 2f);
        var y0 = (int)(center.Y - Span / 2f);
        for (var y = y0; y < y0 + Span; y++)
        for (var x = x0; x < x0 + Span; x++)
        {
            if (grid.Walkable[y * grid.Width + x] == 0) continue;
            var point = new GridPoint(x + 0.5f, y + 0.5f);
            var distance = GridPoint.DistanceSquared(point, center);
            if (distance >= bestDistance) continue;
            best = point;
            bestDistance = distance;
        }
        return best;
    }
}
