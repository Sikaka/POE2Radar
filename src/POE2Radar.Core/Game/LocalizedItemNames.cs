using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>Bundled Traditional Chinese item-name aliases from PR #25 for market lookup.</summary>
public static class LocalizedItemNames
{
    private static readonly Lazy<Dictionary<string, string>> Names = new(() =>
    {
        try
        {
            using var stream = typeof(LocalizedItemNames).Assembly.GetManifestResourceStream("POE2Radar.Core.Game.i18n.zh-TW.items_to_en.json");
            return stream == null ? new() : JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return new(); }
    });

    public static string ToEnglish(string name)
    {
        var trimmed = name.Trim();
        // Typical English-client lookups need no translation table initialization.
        if (!trimmed.Any(c => c is >= '\u3400' and <= '\u9fff')) return trimmed;
        return Names.Value.TryGetValue(trimmed, out var english) ? english : trimmed;
    }
}
