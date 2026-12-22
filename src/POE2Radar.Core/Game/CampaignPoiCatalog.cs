using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Radar.Core.Game;

/// <summary>Area and POI evidence extracted directly from the installed game's DAT, OT, ARM and TMD assets.</summary>
public static class CampaignPoiCatalog
{
    [JsonConverter(typeof(JsonStringEnumConverter<TargetKind>))]
    public enum TargetKind { None, Transition, Boss, Reward, Mechanic }

    public sealed record Definition(string Label, TargetKind Kind, string? InactiveId, string[]? Aliases = null);
    public sealed record Objective(string Id, string Label, TargetKind Kind, string[]? Aliases = null);
    public sealed record TileTarget(TileAnchor Anchor, Objective Objective);
    public sealed record Area(string Name, int Act, int Level, bool Waypoint, bool Town,
        Dictionary<string, Definition> Icons, Dictionary<string, string> Entities,
        Dictionary<string, string> Rooms, Dictionary<string, string> Tiles, string[] Topologies);
    private sealed record Data(string SteamBuild, string[] MinimapIconIds, Dictionary<string, Area> Areas);
    private static readonly Lazy<Data> Catalog = new(Load);
    private static readonly Lazy<HashSet<string>> KnownIcons = new(() =>
        Catalog.Value.MinimapIconIds.ToHashSet(StringComparer.OrdinalIgnoreCase));

    public static IReadOnlyDictionary<string, Area> Areas => Catalog.Value.Areas;
    public static string SteamBuild => Catalog.Value.SteamBuild;
    public static bool IsKnownIcon(string id) => KnownIcons.Value.Contains(id);

    private static Data Load()
    {
        try
        {
            using var stream = typeof(CampaignPoiCatalog).Assembly.GetManifestResourceStream("POE2Radar.Core.Game.CampaignPoiData.json");
            if (stream != null && JsonSerializer.Deserialize<Data>(stream) is { } data)
            {
                var areas = new Dictionary<string, Area>(StringComparer.OrdinalIgnoreCase);
                foreach (var (code, area) in data.Areas)
                    areas[code] = area with
                    {
                        Icons = new(area.Icons, StringComparer.OrdinalIgnoreCase),
                        Entities = new(area.Entities, StringComparer.OrdinalIgnoreCase),
                        Rooms = new(area.Rooms, StringComparer.OrdinalIgnoreCase),
                        Tiles = new(area.Tiles, StringComparer.OrdinalIgnoreCase)
                    };
                return data with { Areas = areas };
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Console.Error.WriteLine($"Campaign POI data could not be loaded: {ex.Message}");
        }
        return new("", [], new(StringComparer.OrdinalIgnoreCase));
    }

    private static Objective? Resolve(Area area, string id) => area.Icons.TryGetValue(id, out var definition)
        ? new Objective(id, definition.Label, definition.Kind, definition.Aliases) : null;

    public static Objective? MatchEntity(string areaCode, string metadata, string? iconId = null, bool completed = false)
    {
        if (!Areas.TryGetValue(areaCode, out var area)) return null;
        if (iconId != null)
        {
            if (Resolve(area, iconId) is { } active) return active;
            foreach (var (id, info) in area.Icons)
                if (string.Equals(info.InactiveId, iconId, StringComparison.OrdinalIgnoreCase))
                    return completed ? Resolve(area, id) : null;
        }
        return area.Entities.TryGetValue(metadata, out var objective) ? Resolve(area, objective) : null;
    }

    public static bool HasRooms(string areaCode) => Areas.TryGetValue(areaCode, out var area) && area.Rooms.Count > 0;

    public static Objective? MatchRoom(string areaCode, string roomPath) =>
        Areas.TryGetValue(areaCode, out var area) && area.Rooms.TryGetValue(roomPath, out var id) ? Resolve(area, id) : null;

    public static IReadOnlyList<TileTarget> TileTargets(string areaCode, string tilePath)
    {
        if (!Areas.TryGetValue(areaCode, out var area) || area.Tiles.Count == 0) return [];
        var path = WildcardMatcher.NormalizeTilePath(tilePath);
        var matches = new List<TileTarget>();
        foreach (var (pattern, id) in area.Tiles)
            if (string.Equals(path, WildcardMatcher.NormalizeTilePath(pattern), StringComparison.OrdinalIgnoreCase) &&
                TileAnchor.Parse(pattern) is { } anchor && Resolve(area, id) is { } objective)
                matches.Add(new(anchor, objective));
        return matches;
    }

    /// <summary>Relate legacy named targets to a unique in-game objective without guessing generic labels.</summary>
    public static Objective? MatchLabel(string areaCode, string? label)
    {
        if (label == null || !Areas.TryGetValue(areaCode, out var area)) return null;
        Objective? found = null;
        foreach (var (id, definition) in area.Icons)
        {
            if (!MatchesLabel(definition.Label, definition.Aliases, label)) continue;
            if (found != null) return null;
            found = new(id, definition.Label, definition.Kind, definition.Aliases);
        }
        return found;
    }

    public static bool MatchesLabel(Objective objective, string? label) => MatchesLabel(objective.Label, objective.Aliases, label);

    private static bool MatchesLabel(string objectiveLabel, string[]? aliases, string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var name = BaseLabel(label);
        return string.Equals(name, BaseLabel(objectiveLabel), StringComparison.OrdinalIgnoreCase) ||
            (aliases?.Any(alias => string.Equals(name, BaseLabel(alias), StringComparison.OrdinalIgnoreCase)) ?? false);
    }

    /// <summary>Link a curated tile to the same local asset's icon, even when its display labels differ.</summary>
    public static Objective? MatchTileObjective(string areaCode, string tilePath, string? label)
    {
        if (MatchLabel(areaCode, label) is { } named) return named;
        if (!Areas.TryGetValue(areaCode, out var area)) return null;
        var stem = Path.GetFileNameWithoutExtension(WildcardMatcher.NormalizeTilePath(tilePath));
        // Only an exact area-qualified asset stem is accepted. For example MapDevice.tdt
        // and G5_11_MapDeviceActive identify the same device in the Estate.
        return Resolve(area, $"{areaCode}_{stem}Active");
    }

    private static string BaseLabel(string name)
    {
        if (name.StartsWith("Boss - ", StringComparison.OrdinalIgnoreCase)) name = name[7..];
        var annotation = name.IndexOf(" (", StringComparison.Ordinal);
        return (annotation >= 0 ? name[..annotation] : name).Trim();
    }
}
