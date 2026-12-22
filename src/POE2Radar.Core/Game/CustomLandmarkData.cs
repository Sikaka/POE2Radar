using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Curated landmark labels keyed by area code -> terrain tile path -> human-friendly label
/// (boss arena + reward, waypoint, area transition destination, etc.). Loaded once from the
/// embedded <c>CustomLandmarks.json</c>. Lookup is area-specific first, then the global "*" bucket.
/// </summary>
public static class CustomLandmarkData
{
    public readonly record struct AnchorRule(TileAnchor Anchor, string Label);
    private sealed record Catalog(Dictionary<string, Dictionary<string, string>> Labels,
        Dictionary<string, Dictionary<string, List<AnchorRule>>> Anchors);
    private static readonly Lazy<Catalog> Data = new(LoadEmbedded);

    public static IReadOnlyDictionary<string, Dictionary<string, string>> Load() => Data.Value.Labels;

    private static Catalog LoadEmbedded()
    {
        var data = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var anchors = new Dictionary<string, Dictionary<string, List<AnchorRule>>>(StringComparer.OrdinalIgnoreCase);
        var catalog = new Catalog(data, anchors);
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("CustomLandmarks"));
            if (resName == null) return catalog;

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null) return catalog;

            using var doc = JsonDocument.Parse(stream);
            foreach (var areaProp in doc.RootElement.EnumerateObject())
            {
                var areaCode = areaProp.Name;
                var tiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var tileAnchors = new Dictionary<string, List<AnchorRule>>(StringComparer.OrdinalIgnoreCase);
                foreach (var tileProp in areaProp.Value.EnumerateObject())
                {
                    var cleanPath = WildcardMatcher.NormalizeTilePath(tileProp.Name);
                    var label = tileProp.Value.GetString() ?? tileProp.Name;
                    tiles[cleanPath] = label;
                    if (TileAnchor.Parse(tileProp.Name) is { } anchor)
                    {
                        if (!tileAnchors.TryGetValue(cleanPath, out var rules)) tileAnchors[cleanPath] = rules = new();
                        rules.Add(new AnchorRule(anchor, label));
                    }
                }
                data[areaCode] = tiles;
                anchors[areaCode] = tileAnchors;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load custom landmarks: {ex.Message}");
        }
        return catalog;
    }

    /// <summary>Original coordinate-qualified rules using the same precedence as the legacy labels.</summary>
    public static IReadOnlyList<AnchorRule> AnchorsFor(string areaCode, string tilePath)
    {
        var normalized = WildcardMatcher.NormalizeTilePath(tilePath);
        foreach (var (area, map) in MatchingAreas(areaCode))
            foreach (var pattern in map.Keys)
                if (Matches(normalized, pattern))
                    return Data.Value.Anchors[area].TryGetValue(pattern, out var rules) ? rules : [];
        return [];
    }

    public static string? TryMatch(string areaCode, string tilePath)
    {
        var normalized = WildcardMatcher.NormalizeTilePath(tilePath);
        foreach (var (_, map) in MatchingAreas(areaCode))
            foreach (var (pattern, label) in map)
                if (Matches(normalized, pattern)) return label;
        return null;
    }

    private static IEnumerable<(string Area, Dictionary<string, string> Map)> MatchingAreas(string areaCode)
    {
        var data = Load();
        if (data.TryGetValue(areaCode, out var areaMap)) yield return (areaCode, areaMap);
        foreach (var (area, map) in data)
            if (area != "*" && WildcardMatcher.HasWildcard(area) && WildcardMatcher.MatchesArea(areaCode, area))
                yield return (area, map);
        if (data.TryGetValue("*", out var globalMap)) yield return ("*", globalMap);
    }

    private static bool Matches(string path, string pattern) => pattern.Length > 0 &&
        (WildcardMatcher.HasWildcard(pattern) ? WildcardMatcher.IsLikeMatch(path, pattern) : path.Contains(pattern, StringComparison.OrdinalIgnoreCase));
}
