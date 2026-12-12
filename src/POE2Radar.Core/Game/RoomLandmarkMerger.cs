namespace POE2Radar.Core.Game;

/// <summary>
/// Merges room-graph landmarks (from <c>AreaInstance.AreaGraphs</c>) into the tile landmark list so
/// entrances, exits, boss rooms, and special rooms appear immediately across the full map without
/// duplicating already-curated <c>.tdt</c> landmarks inside the same room.
/// </summary>
public static class RoomLandmarkMerger
{
    public static void AppendRoomLandmarks(
        List<Poe2Live.Landmark> landmarks,
        string areaCode,
        IReadOnlyList<Poe2Live.AreaRoom> rooms,
        int tileGridCells,
        Poe2Live.TerrainData? terrain,
        RadarTargetCatalog? catalog = null,
        Func<string, string, string?>? roomLabelLookup = null)
    {
        if (rooms.Count == 0 || tileGridCells <= 0) return;
        var matcher = catalog ?? RadarTargetCatalog.Shared;

        foreach (var room in rooms)
        {
            if (string.IsNullOrWhiteSpace(room.Name)) continue;
            if (room.MinTileX < 0 || room.MinTileY < 0 ||
                room.MinTileX > room.MaxTileX || room.MinTileY > room.MaxTileY)
                continue;

            var label = roomLabelLookup is not null
                ? roomLabelLookup(areaCode, room.Name)
                : matcher.TryMatchRoom(areaCode, room.Name);
            if (string.IsNullOrEmpty(label)) continue;

            var minGX = room.MinTileX * tileGridCells;
            var minGY = room.MinTileY * tileGridCells;
            var maxGX = (room.MaxTileX + 1) * tileGridCells;
            var maxGY = (room.MaxTileY + 1) * tileGridCells;

            // Deduplicate: generic room fallbacks ("Entrance", "Exit", "Boss Room", "Checkpoint") yield
            // to any curated landmark already inside the room box; specifically named rooms (e.g. "Rare
            // Jewel Beetle", "Golden Tomb") only skip when a landmark with the same label is already inside.
            var isGenericRoomLabel = label is "Entrance" or "Exit" or "Boss Room" or "Checkpoint";
            var alreadyCovered = false;
            for (var i = 0; i < landmarks.Count; i++)
            {
                var c = landmarks[i].Center;
                if (c.X < minGX || c.X > maxGX || c.Y < minGY || c.Y > maxGY) continue;
                var existingLabel = landmarks[i].CuratedName ?? landmarks[i].Name;
                if (isGenericRoomLabel || string.Equals(existingLabel, label, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyCovered = true;
                    break;
                }
            }
            if (alreadyCovered) continue;

            var centerTx = (room.MinTileX + room.MaxTileX) / 2;
            var centerTy = (room.MinTileY + room.MaxTileY) / 2;
            var sampleTiles = new List<(int tx, int ty)>(3) { (centerTx, centerTy) };
            if (room.MaxTileX > room.MinTileX || room.MaxTileY > room.MinTileY)
            {
                sampleTiles.Add((room.MinTileX, room.MinTileY));
                sampleTiles.Add((room.MaxTileX, room.MaxTileY));
            }

            var center = LandmarkSnapper.ComputeClusterCenter(sampleTiles, tileGridCells, terrain);
            var spanTiles = (room.MaxTileX - room.MinTileX + 1) * (room.MaxTileY - room.MinTileY + 1);
            landmarks.Add(new Poe2Live.Landmark(ShortRoomName(room.Name), room.Name, center, spanTiles, label));
        }
    }

    private static string ShortRoomName(string roomPath)
    {
        var slash = roomPath.LastIndexOf('/');
        var name = slash >= 0 ? roomPath[(slash + 1)..] : roomPath;
        return name.EndsWith(".arm", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}
