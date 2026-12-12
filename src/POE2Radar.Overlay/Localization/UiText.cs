using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Localization;

/// <summary>
/// The overlay's UI language table: English source strings → Traditional Chinese, loaded once from the
/// embedded <c>Localization/zh-TW.json</c>. One table feeds everything that shows UI text — the web
/// dashboard (served whole at <c>/api/i18n</c> and applied client-side), the Direct2D HUD and the tray
/// menu (via <see cref="T"/>). The active language is <see cref="GameLocale.Language"/>, set from
/// <c>RadarSettings.Language</c>; English is the source language, so <see cref="T"/> is the identity
/// there and for any string without a translation.
///
/// <para>Game names (entities, areas, atlas, landmarks) are NOT here — they come from the official client
/// data via <see cref="GameLocale"/> / <see cref="AtlasMapData"/>.</para>
/// </summary>
public static class UiText
{
    private sealed record Table(
        Dictionary<string, string> Text,
        Dictionary<string, string> Html,
        (Regex Rx, string Replacement)[] Patterns,
        string RawJson);

    private static readonly Lazy<Table> _zh = new(LoadZhTw);

    /// <summary>Translate an English UI string into the active language (identity when English / unknown).
    /// Whitespace is normalized for the lookup; patterns cover strings with embedded numbers.</summary>
    public static string T(string english)
    {
        if (!GameLocale.IsZhTw || string.IsNullOrEmpty(english)) return english;
        var t = _zh.Value;
        var key = Normalize(english);
        if (t.Text.TryGetValue(key, out var v)) return v;
        foreach (var (rx, rep) in t.Patterns)
            if (rx.IsMatch(key)) return rx.Replace(key, rep);
        return english;
    }

    /// <summary>The raw zh-TW table JSON (text / html / patterns), for the dashboard's client-side pass.</summary>
    public static string ZhTwJson => _zh.Value.RawJson;

    private static string Normalize(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static Table LoadZhTw()
    {
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        var html = new Dictionary<string, string>(StringComparer.Ordinal);
        var patterns = new List<(Regex, string)>();
        var raw = "{}";
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var res = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("Localization.zh-TW.json", StringComparison.Ordinal));
            if (res == null) return new Table(text, html, [], raw);
            using (var s = asm.GetManifestResourceStream(res)!)
            using (var r = new StreamReader(s))
                raw = r.ReadToEnd();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("text", out var te))
                foreach (var p in te.EnumerateObject())
                    if (p.Value.GetString() is { } v) text[Normalize(p.Name)] = v;
            if (root.TryGetProperty("html", out var he))
                foreach (var p in he.EnumerateObject())
                    if (p.Value.GetString() is { } v) html[p.Name] = v;
            if (root.TryGetProperty("patterns", out var pe))
                foreach (var p in pe.EnumerateArray())
                    if (p.GetArrayLength() == 2 && p[0].GetString() is { } rx && p[1].GetString() is { } rep)
                        patterns.Add((new Regex(rx, RegexOptions.CultureInvariant), rep));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UiText: loading zh-TW table failed: {ex.Message}");
        }
        return new Table(text, html, patterns.ToArray(), raw);
    }
}
