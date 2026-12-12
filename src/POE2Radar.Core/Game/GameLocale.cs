using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Display language for game names (entities, areas, atlas maps/content, curated landmarks) plus the
/// language-independent canonicalisation the reader needs when the CLIENT itself runs in Traditional
/// Chinese. Two separate concerns, deliberately decoupled:
///
/// <list type="bullet">
///   <item><b>Display</b> (<see cref="Language"/>): what the overlay/dashboard SHOWS. Set by the overlay
///   from its persisted settings; <c>"en"</c> (default) or <c>"zh-TW"</c>. Lookups return null when there
///   is no translation, so callers fall back to the English name.</item>
///   <item><b>Matching</b> (<see cref="ItemNameToEnglish"/>, <see cref="UiTextVariants"/>): always on,
///   whatever <see cref="Language"/> is. A zh-TW client puts localized strings into memory (item names,
///   atlas map/content names, UI text), while poe.ninja prices, settings filters and the curated tables
///   are keyed in English — so read strings are mapped back to English before they are matched.</item>
/// </list>
///
/// <para>Tables are embedded resources under <c>Game/i18n/zh-TW/</c>, generated from the official client
/// data by <c>tools/i18n/regenerate_zh_tw.py</c>; loaded lazily, once. Read-only; touches no memory.</para>
/// </summary>
public static class GameLocale
{
    public const string English = "en";
    public const string TraditionalChinese = "zh-TW";

    private static volatile string _language = English;

    /// <summary>Current display language (<c>"en"</c> or <c>"zh-TW"</c>). Unknown values fall back to English.</summary>
    public static string Language
    {
        get => _language;
        set => _language = Normalize(value);
    }

    /// <summary>True when game names should be displayed in Traditional Chinese.</summary>
    public static bool IsZhTw => ReferenceEquals(_language, TraditionalChinese);

    /// <summary>Map a user/config language tag to a supported one ("zh-tw", "zh_TW", "zh-Hant" → zh-TW).</summary>
    public static string Normalize(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return English;
        var l = lang.Trim().Replace('_', '-');
        return l.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
               || l.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)
               || l.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
            ? TraditionalChinese : English;
    }

    // ── embedded zh-TW tables (lazy) ───────────────────────────────────────────────────────────────
    private static readonly Lazy<Dictionary<string, string>> _entities = new(() => LoadMap("entities"));
    private static readonly Lazy<Dictionary<string, string>> _areas = new(() => LoadMap("areas"));
    private static readonly Lazy<Dictionary<string, string>> _landmarks = new(() => LoadMap("landmark_labels"));
    private static readonly Lazy<Dictionary<string, string>> _itemsToEn = new(() => LoadMap("items_to_en"));
    private static readonly Lazy<Dictionary<string, string>> _uiText = new(() => LoadMap("client_strings"));

    /// <summary>Entry counts per table (diagnostics; 0 ⇒ that table failed to load).</summary>
    public static (int Entities, int Areas, int Landmarks, int Items) Counts =>
        (_entities.Value.Count, _areas.Value.Count, _landmarks.Value.Count, _itemsToEn.Value.Count);

    private static Dictionary<string, string> LoadMap(string name)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            // Resource names are "<root>.Game.i18n.zh_TW.<name>.json" (MSBuild mangles the '-'). The file
            // names deliberately avoid the substrings the English loaders search for ("entity_names", …).
            var res = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.Contains(".i18n.", StringComparison.Ordinal) && n.EndsWith("." + name + ".json", StringComparison.Ordinal));
            if (res == null) return map;
            using var s = asm.GetManifestResourceStream(res)!;
            using var doc = JsonDocument.Parse(s);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v)
                    map[p.Name] = v;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GameLocale: loading {name} failed: {ex.Message}");
        }
        return map;
    }

    // ── display lookups (null = no translation / English display) ──────────────────────────────────

    /// <summary>zh-TW name for an entity-name table KEY (lower-case metadata path), when displaying zh-TW.</summary>
    public static string? EntityName(string tableKey)
        => IsZhTw && _entities.Value.TryGetValue(tableKey, out var v) ? v : null;

    /// <summary>zh-TW name for a WorldAreas code (acts, hideouts and atlas maps), when displaying zh-TW.</summary>
    public static string? AreaName(string? areaCode)
        => IsZhTw && !string.IsNullOrEmpty(areaCode) && _areas.Value.TryGetValue(areaCode, out var v) ? v : null;

    /// <summary>A curated landmark label in the display language. Labels without a translation (incl.
    /// user-edited ones) are returned unchanged.</summary>
    public static string Landmark(string label)
    {
        if (!IsZhTw || string.IsNullOrEmpty(label)) return label;
        return _landmarks.Value.TryGetValue(label.Trim(), out var v) ? v : label;
    }

    // English → zh-TW item names: the inverse of items_to_en (official client names). When several zh-TW
    // names map to one English name, the first in the table wins.
    private static readonly Lazy<Dictionary<string, string>> _itemsToZh = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (zh, en) in _itemsToEn.Value) map.TryAdd(en, zh);
        return map;
    });

    /// <summary>An English item / unique / rune name (as used by poe.ninja and the curated recipe tables)
    /// in the display language. Names without a translation are returned unchanged.</summary>
    public static string ItemName(string name)
    {
        if (!IsZhTw || string.IsNullOrWhiteSpace(name)) return name;
        return _itemsToZh.Value.TryGetValue(name.Trim(), out var v) ? v : name;
    }

    /// <summary>"Act N" in the display language.</summary>
    public static string ActLabel(int act) => act <= 0 ? "" : IsZhTw ? $"第 {act} 章" : $"Act {act}";

    // ── matching (language-independent) ────────────────────────────────────────────────────────────

    /// <summary>English name of an item / unique read from a zh-TW client (for poe.ninja price lookup),
    /// or null when the name is not a known zh-TW item name (e.g. it is already English).</summary>
    public static string? ItemNameToEnglish(string? name)
        => !string.IsNullOrWhiteSpace(name) && _itemsToEn.Value.TryGetValue(name.Trim(), out var v) ? v : null;

    /// <summary>Case-insensitive "contains" patterns for an English game UI string AND its official zh-TW
    /// client text (when known), for matching UI text read from memory regardless of the client language.
    /// <c>{0}</c>-style placeholders match any run of characters ("剩餘 {0} 祭祀" matches "剩餘 3 祭祀").</summary>
    public static System.Text.RegularExpressions.Regex[] UiTextPatterns(string english)
    {
        static System.Text.RegularExpressions.Regex Rx(string template)
        {
            var parts = System.Text.RegularExpressions.Regex.Split(template.Trim(), @"\{\d+\}")
                .Select(p => System.Text.RegularExpressions.Regex.Escape(p.Trim())).Where(p => p.Length > 0);
            return new(string.Join(".*?", parts),
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }
        return _uiText.Value.TryGetValue(english, out var zh) ? [Rx(english), Rx(zh)] : [Rx(english)];
    }
}
