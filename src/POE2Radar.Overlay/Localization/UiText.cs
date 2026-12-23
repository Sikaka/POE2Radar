using System.Text.Json;
using System.Text.RegularExpressions;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Localization;

/// <summary>
/// UI string localization table for the Direct2D overlay HUD, system tray menu, and web dashboard
/// (<c>/api/i18n</c>). Supports English (<c>"en"</c>, default identity), Simplified Chinese
/// (<c>"zh-CN"</c>), and Traditional Chinese (<c>"zh-TW"</c>).
/// </summary>
public static class UiText
{
    private sealed record Table(
        Dictionary<string, string> Text,
        Dictionary<string, string> Html,
        (Regex Rx, string Replacement)[] Patterns,
        string RawJson);

    private static readonly Lazy<Table> ZhTw = new(() => Load("zh-TW"));
    private static readonly Lazy<Table> ZhCn = new(() => Load("zh-CN"));

    private static Table? Active => GameLocale.IsZhCn ? ZhCn.Value : GameLocale.IsZhTw ? ZhTw.Value : null;

    /// <summary>Translate an English UI string into the active language (identity when English or unmapped).</summary>
    public static string T(string english)
    {
        if (string.IsNullOrEmpty(english) || Active is not { } t) return english;
        var key = Normalize(english);
        if (t.Text.TryGetValue(key, out var exact)) return exact;
        foreach (var (rx, rep) in t.Patterns)
            if (rx.IsMatch(key)) return rx.Replace(key, rep);
        return english;
    }

    /// <summary>Raw JSON object (<c>text</c> / <c>html</c> / <c>patterns</c>) for the active locale, or <c>"{}"</c> for English.</summary>
    public static string CurrentJson => Active?.RawJson ?? "{}";

    private static string Normalize(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static Table Load(string locale)
    {
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        var html = new Dictionary<string, string>(StringComparer.Ordinal);
        var patterns = new List<(Regex, string)>();
        var raw = "{}";
        try
        {
            var asm = typeof(UiText).Assembly;
            using var stream = asm.GetManifestResourceStream($"POE2Radar.Overlay.Localization.{locale}.json");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                raw = reader.ReadToEnd();
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("text", out var te) && te.ValueKind == JsonValueKind.Object)
                    foreach (var p in te.EnumerateObject())
                        if (p.Value.GetString() is { } v) text[Normalize(p.Name)] = v;
                if (doc.RootElement.TryGetProperty("html", out var he) && he.ValueKind == JsonValueKind.Object)
                    foreach (var p in he.EnumerateObject())
                        if (p.Value.GetString() is { } v) html[p.Name] = v;
                if (doc.RootElement.TryGetProperty("patterns", out var pe) && pe.ValueKind == JsonValueKind.Array)
                    foreach (var item in pe.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2
                            && item[0].GetString() is { } pat && item[1].GetString() is { } rep)
                            patterns.Add((new Regex(pat, RegexOptions.CultureInvariant), rep));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UiText ({locale}) load failed: {ex.Message}");
        }
        return new Table(text, html, patterns.ToArray(), raw);
    }
}
