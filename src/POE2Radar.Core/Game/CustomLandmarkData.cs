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
    private static Dictionary<string, Dictionary<string, string>>? _data;

    public static IReadOnlyDictionary<string, Dictionary<string, string>> Load()
    {
        if (_data != null) return _data;

        _data = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("CustomLandmarks"));
            if (resName == null) return _data;

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null) return _data;

            var doc = JsonDocument.Parse(stream);
            foreach (var areaProp in doc.RootElement.EnumerateObject())
            {
                var areaCode = areaProp.Name;
                var tiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tileProp in areaProp.Value.EnumerateObject())
                {
                    var tgtPath = tileProp.Name;
                    var colonIdx = tgtPath.IndexOf(':');
                    var cleanPath = colonIdx >= 0 ? tgtPath[..colonIdx] : tgtPath;
                    cleanPath = cleanPath.Replace(".tdtx", ".tdt");
                    tiles[cleanPath] = tileProp.Value.GetString() ?? tileProp.Name;
                }
                _data[areaCode] = tiles;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load custom landmarks: {ex.Message}");
        }
        return _data;
    }

    public static string? TryMatch(string areaCode, string tilePath) =>
        TryMatch(areaCode, tilePath, tileName: null);

    /// <summary>
    /// Resolve a terrain tile's curated label: checks <c>CustomLandmarks.json</c> first (exact
    /// area, wildcard area patterns, then global <c>*</c>), falling back to
    /// <see cref="RadarTargetCatalog.Shared"/> so additional zones and alternative tile paths
    /// resolve immediately without overriding existing curated entries.
    /// </summary>
    public static string? TryMatch(string areaCode, string tilePath, string? tileName)
    {
        var normalizedPath = WildcardMatcher.NormalizeTilePath(tilePath);
        if (string.IsNullOrEmpty(normalizedPath) && string.IsNullOrWhiteSpace(tileName))
            return null;

        var data = Load();

        if (!string.IsNullOrEmpty(areaCode))
        {
            if (data.TryGetValue(areaCode, out var areaMap) &&
                TryMatchAreaMap(areaMap, normalizedPath, out var exactLabel))
                return exactLabel;

            foreach (var (areaKey, wcMap) in data)
            {
                if (areaKey == "*" || !WildcardMatcher.HasWildcard(areaKey)) continue;
                if (WildcardMatcher.MatchesArea(areaCode, areaKey) &&
                    TryMatchAreaMap(wcMap, normalizedPath, out var wcLabel))
                    return wcLabel;
            }
        }

        if (data.TryGetValue("*", out var globalMap) &&
            TryMatchAreaMap(globalMap, normalizedPath, out var globalLabel))
            return globalLabel;

        return RadarTargetCatalog.Shared.TryMatchTile(areaCode, normalizedPath, tileName);
    }

    private static bool TryMatchAreaMap(
        Dictionary<string, string> areaMap, string normalizedPath, out string? label)
    {
        if (!string.IsNullOrEmpty(normalizedPath))
        {
            foreach (var (pattern, value) in areaMap)
            {
                if (string.IsNullOrEmpty(pattern)) continue;
                var matched = WildcardMatcher.HasWildcard(pattern)
                    ? WildcardMatcher.IsLikeMatch(normalizedPath, pattern)
                    : normalizedPath.Contains(pattern, StringComparison.OrdinalIgnoreCase);
                if (matched)
                {
                    label = value;
                    return true;
                }
            }
        }
        label = null;
        return false;
    }
}
