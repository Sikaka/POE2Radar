using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>Trial room IDs and affliction descriptions extracted from the installed 1.0 game tables.</summary>
internal static class SekhemasCatalog
{
    private sealed record Affliction(string Id, string Name, string Description);
    private sealed record Catalog(string Build, string[] Rooms, Affliction[] Afflictions, Dictionary<string, string> RewardChests);
    private static readonly Catalog Data = Load();
    private static readonly HashSet<string> RoomIds = new(Data.Rooms, StringComparer.Ordinal);
    private static readonly Dictionary<string, Affliction> Effects = Data.Afflictions.ToDictionary(a => a.Id, StringComparer.Ordinal);

    public static bool KnownRoom(string id) => RoomIds.Contains(id);
    public static string? AfflictionName(string id) => Effects.GetValueOrDefault(id)?.Name;
    public static string? RewardChestName(string metadata) => Data.RewardChests.GetValueOrDefault(metadata);
    public static string Description(string name) => string.Join(" ", Data.Afflictions.Where(a => a.Name == name)
        .Select(a => a.Description).Distinct());

    private static Catalog Load()
    {
        using var stream = typeof(SekhemasCatalog).Assembly.GetManifestResourceStream("POE2Radar.Core.Game.SekhemasData.json");
        return stream == null ? new("", [], [], new()) : JsonSerializer.Deserialize<Catalog>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new("", [], [], new());
    }
}
