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
    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> Data = new(LoadEmbedded);

    public static IReadOnlyDictionary<string, Dictionary<string, string>> Load() => Data.Value;

    private static Dictionary<string, Dictionary<string, string>> LoadEmbedded()
    {
        var data = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("CustomLandmarks"));
            if (resName == null) return data;

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null) return data;

            using var doc = JsonDocument.Parse(stream);
            foreach (var areaProp in doc.RootElement.EnumerateObject())
            {
                var areaCode = areaProp.Name;
                var tiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tileProp in areaProp.Value.EnumerateObject())
                {
                    var cleanPath = WildcardMatcher.NormalizeTilePath(tileProp.Name);
                    tiles[cleanPath] = tileProp.Value.GetString() ?? tileProp.Name;
                }
                data[areaCode] = tiles;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load custom landmarks: {ex.Message}");
        }
        return data;
    }

    public static string? TryMatch(string areaCode, string tilePath)
    {
        var data = Load();
        var normalized = WildcardMatcher.NormalizeTilePath(tilePath);

        if (data.TryGetValue(areaCode, out var areaMap))
        {
            foreach (var (pattern, label) in areaMap)
                if (Matches(normalized, pattern))
                    return label;
        }

        foreach (var (area, map) in data)
            if (area != "*" && WildcardMatcher.HasWildcard(area) && WildcardMatcher.MatchesArea(areaCode, area))
                foreach (var (pattern, label) in map)
                    if (Matches(normalized, pattern)) return label;

        if (data.TryGetValue("*", out var globalMap))
        {
            foreach (var (pattern, label) in globalMap)
                if (Matches(normalized, pattern))
                    return label;
        }

        return null;
    }

    private static bool Matches(string path, string pattern) => pattern.Length > 0 &&
        (WildcardMatcher.HasWildcard(pattern) ? WildcardMatcher.IsLikeMatch(path, pattern) : path.Contains(pattern, StringComparison.OrdinalIgnoreCase));
}
