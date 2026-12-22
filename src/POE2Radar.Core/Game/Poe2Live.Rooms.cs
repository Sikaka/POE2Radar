using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    private IReadOnlyList<Landmark>? _roomBase;
    private IReadOnlyList<Landmark>? _roomMerged;
    private nint _roomArea;
    private long _roomRetryAt;
    private bool _roomIncludeCommunity;
    public Func<string, string, string?, (bool Found, string? Label)>? LandmarkOverrideLookup { get; set; }

    private IReadOnlyList<Landmark> WithRoomLandmarks(nint area, TerrainData terrain, IReadOnlyList<Landmark> tiles, bool includeCommunity)
    {
        if (area != _roomArea || !ReferenceEquals(tiles, _roomBase) || _roomIncludeCommunity != includeCommunity)
        {
            _roomArea = area;
            _roomBase = tiles;
            _roomIncludeCommunity = includeCommunity;
            _roomMerged = null;
            _roomRetryAt = 0;
        }
        if (_roomMerged != null) return _roomMerged;
        var now = Environment.TickCount64;
        if (now < _roomRetryAt) return tiles;
        _roomRetryAt = now + 2000;
        var areaCode = AreaCode(area);
        var rules = includeCommunity ? RoomLandmarkCatalog.ForArea(areaCode) : [];
        if (!RoomVector(area + Poe2.AreaInstance.AreaGraphs, Poe2.AreaGraph.Stride, 64, out var graphFirst, out var graphCount))
            return tiles;
        var candidates = new List<RoomLandmarkMerger.Candidate>();
        var seen = new HashSet<(string Path, int MinX, int MinY, int MaxX, int MaxY)>();
        var cell = Poe2.Terrain.TileGridCells;
        var totalRooms = 0;
        for (var g = 0; g < graphCount; g++)
        {
            if (!RoomVector(graphFirst + g * Poe2.AreaGraph.Stride + Poe2.AreaGraph.Rooms,
                Poe2.AreaGraphRoom.Stride, 4096, out var roomFirst, out var roomCount)) continue;
            totalRooms += roomCount;
            if (totalRooms > 4096) return tiles;
            for (var r = 0; r < roomCount; r++)
            {
                var room = roomFirst + r * Poe2.AreaGraphRoom.Stride;
                var descriptor = Ptr(room + Poe2.AreaGraphRoom.Descriptor);
                if (descriptor == 0) continue;
                var path = ReadStdWString(descriptor + Poe2.AreaGraphRoom.DescriptorName);
                if (!path.EndsWith(".arm", StringComparison.OrdinalIgnoreCase) ||
                    !_reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MinTile, out var x0) ||
                    !_reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MinTile + 4, out var y0) ||
                    !_reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MaxTile, out var x1) ||
                    !_reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MaxTile + 4, out var y1) ||
                    x0 < 0 || y0 < 0 || x1 < x0 || y1 < y0 || x1 >= terrain.Width / cell || y1 >= terrain.Height / cell ||
                    !seen.Add((path, x0, y0, x1, y1))) continue;

                var user = LandmarkOverrideLookup?.Invoke(areaCode, path, null) ?? default;
                if (user.Found && user.Label is null) continue;
                var objective = CampaignPoiCatalog.MatchRoom(areaCode, path);
                var catalogRule = includeCommunity && objective == null ? RadarTargetCatalog.Shared.TryMatchRoomDetails(areaCode, path) : null;
                var legacyRule = objective == null && catalogRule == null ? rules.FirstOrDefault(rule => RoomLandmarkCatalog.Matches(rule, path)) : null;
                if (!includeCommunity && objective == null) continue;
                var label = user.Found ? user.Label : objective?.Label ?? catalogRule?.Label ?? legacyRule?.Label;
                if (string.IsNullOrWhiteSpace(label)) continue;
                var minX = x0 * cell;
                var minY = y0 * cell;
                var maxX = (x1 + 1) * cell - 1;
                var maxY = (y1 + 1) * cell - 1;
                var center = RoomCenter(terrain, minX, minY, maxX, maxY);
                if (center is null) continue;
                var landmark = new Landmark(Path.GetFileNameWithoutExtension(path), path, center.Value,
                    (x1 - x0 + 1) * (y1 - y0 + 1), label, Community: !user.Found,
                    CatalogEntryIndex: catalogRule?.EntryIndex ?? -1, CatalogAlternative: catalogRule?.IsAlternative ?? false,
                    UserDefined: user.Found, Objective: user.Found ? null : objective);
                var group = objective?.Id ?? (catalogRule is { EntryIndex: >= 0 } ? $"catalog:{catalogRule.EntryIndex}" : label);
                var expected = objective != null ? 1 : catalogRule?.ExpectedCount ?? legacyRule?.ExpectedCount ?? 0;
                candidates.Add(new RoomLandmarkMerger.Candidate(landmark, minX, minY, maxX, maxY, group, expected));
            }
        }
        if (totalRooms == 0) return tiles;
        return _roomMerged = RoomLandmarkMerger.Merge(tiles, candidates);
    }

    private bool RoomVector(nint address, int stride, int limit, out nint first, out int count)
    {
        first = 0; count = 0;
        if (!_reader.TryReadStruct<StdVector>(address, out var vector) || vector.First < 0x10000 ||
            vector.End >= 0x7FFFFFFFFFFF || vector.Last <= vector.First || vector.Last > vector.End) return false;
        var bytes = (long)vector.Last - vector.First;
        if (bytes % stride != 0 || bytes / stride > limit) return false;
        first = vector.First;
        count = (int)(bytes / stride);
        return true;
    }

    private static NumVec2? RoomCenter(TerrainData terrain, int left, int top, int right, int bottom)
    {
        var cx = (left + right) / 2;
        var cy = (top + bottom) / 2;
        // Search a bounded radius around the room center so a wall prop doesn't become a route target.
        for (var radius = 0; radius <= 64; radius++)
        {
            for (var x = Math.Max(left, cx - radius); x <= Math.Min(right, cx + radius); x++)
            {
                var y0 = cy - radius;
                var y1 = cy + radius;
                if (y0 >= top && terrain.Walkable[y0 * terrain.Width + x] != 0) return new(x, y0);
                if (y1 <= bottom && terrain.Walkable[y1 * terrain.Width + x] != 0) return new(x, y1);
            }
            for (var y = Math.Max(top, cy - radius + 1); y <= Math.Min(bottom, cy + radius - 1); y++)
            {
                var x0 = cx - radius;
                var x1 = cx + radius;
                if (x0 >= left && terrain.Walkable[y * terrain.Width + x0] != 0) return new(x0, y);
                if (x1 <= right && terrain.Walkable[y * terrain.Width + x1] != 0) return new(x1, y);
            }
        }
        return null;
    }
}
