using System.Buffers.Binary;

namespace POE2Radar.Core.Game;

/// <summary>Local cell coordinates in a terrain feature, in the catalog's rotation-adjusted order.</summary>
public readonly record struct TileAnchor(byte X, byte Y)
{
    public static TileAnchor? Parse(string path)
    {
        var colon = path.LastIndexOf("x:", StringComparison.OrdinalIgnoreCase);
        if (colon < 0) return null;
        var coordinates = path.AsSpan(colon + 2);
        var separator = coordinates.IndexOf("-y:", StringComparison.OrdinalIgnoreCase);
        if (separator < 0 || !byte.TryParse(coordinates[..separator], out var x) ||
            !byte.TryParse(coordinates[(separator + 3)..], out var y)) return null;
        return new TileAnchor(x, y);
    }

    public static TileAnchor FromTile(byte x, byte y, byte rotation) =>
        (rotation & 1) == 0 ? new(x, y) : new(y, x);
}

/// <summary>Validated dimensions and packed vector of the area's fixed-width terrain cells.</summary>
public readonly record struct TerrainTileTable(int Width, int Height, nint First, nint Last, nint End)
{
    public const int HeaderSize = 40;
    private const int MaxTiles = 1_000_000;
    private const int TilesPerRead = 65_536 / Poe2.TileStructureSize;

    public int Count => Width * Height;
    public readonly record struct Cell(nint TgtFile, TileAnchor Anchor);
    public delegate int ReadMemory(nint address, Span<byte> destination);

    public static bool TryParse(ReadOnlySpan<byte> header, out TerrainTileTable table)
    {
        table = default;
        if (header.Length != HeaderSize) return false;
        var width = BinaryPrimitives.ReadInt64LittleEndian(header);
        var height = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        var first = BinaryPrimitives.ReadInt64LittleEndian(header[16..]);
        var last = BinaryPrimitives.ReadInt64LittleEndian(header[24..]);
        var end = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height > MaxTiles ||
            first < 0x10000 || last <= first || end < last || end > 0x7FFFFFFFFFFF ||
            last - first != width * height * Poe2.TileStructureSize) return false;
        table = new((int)width, (int)height, (nint)first, (nint)last, (nint)end);
        return true;
    }

    /// <summary>Read each contiguous chunk once. A partial read discards the snapshot completely.</summary>
    public bool TryReadCells(ReadMemory read, out Cell[] cells)
    {
        cells = [];
        if (Count is < 1 or > MaxTiles) return false;
        var result = new Cell[Count];
        var buffer = new byte[Math.Min(Count, TilesPerRead) * Poe2.TileStructureSize];
        for (int firstCell = 0; firstCell < Count; firstCell += TilesPerRead)
        {
            var count = Math.Min(TilesPerRead, Count - firstCell);
            var bytes = buffer.AsSpan(0, count * Poe2.TileStructureSize);
            if (read(First + (nint)firstCell * Poe2.TileStructureSize, bytes) != bytes.Length) return false;
            for (var i = 0; i < count; i++)
            {
                var tile = bytes.Slice(i * Poe2.TileStructureSize, Poe2.TileStructureSize);
                var pointer = BinaryPrimitives.ReadInt64LittleEndian(tile[Poe2.TileStructure.TgtFilePtr..]);
                var anchor = TileAnchor.FromTile(tile[Poe2.TileStructure.LocalTileX],
                    tile[Poe2.TileStructure.LocalTileY], tile[Poe2.TileStructure.RotationSelector]);
                result[firstCell + i] = new(pointer is >= 0x10000 and <= 0x7FFFFFFFFFFF ? (nint)pointer : 0, anchor);
            }
        }
        cells = result;
        return true;
    }
}
