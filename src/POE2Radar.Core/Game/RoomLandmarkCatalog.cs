using System.IO.Enumeration;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>Area-scoped room target data extracted from PR #15. Existing tile rules remain independent.</summary>
public static class RoomLandmarkCatalog
{
    public sealed record Rule(string Label, string[] Patterns, int ExpectedCount);

    private static readonly Lazy<Dictionary<string, Rule[]>> Catalog = new(() =>
    {
        try
        {
            using var stream = typeof(RoomLandmarkCatalog).Assembly.GetManifestResourceStream("POE2Radar.Core.Game.RoomLandmarks.json");
            return stream is null ? new() : JsonSerializer.Deserialize<Dictionary<string, Rule[]>>(stream) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Console.Error.WriteLine($"Room landmark catalog unavailable: {ex.Message}");
            return new();
        }
    });

    public static IReadOnlyList<Rule> ForArea(string area)
    {
        if (Catalog.Value.TryGetValue(area, out var exact)) return exact;
        return Catalog.Value.Where(pair => FileSystemName.MatchesSimpleExpression(pair.Key, area, ignoreCase: true))
            .SelectMany(pair => pair.Value).ToArray();
    }

    public static bool Matches(Rule rule, string roomPath)
    {
        // Decorative overlay and boss transition pieces can share the same substring as the room itself.
        if (roomPath.Contains("/Overlays/", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("bossentrance", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("bosstransition", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("boss_transition", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("boss_side", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("boss_door", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("boss_exit", StringComparison.OrdinalIgnoreCase) ||
            roomPath.Contains("bossman_exit", StringComparison.OrdinalIgnoreCase)) return false;
        return rule.Patterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, roomPath, ignoreCase: true));
    }
}
