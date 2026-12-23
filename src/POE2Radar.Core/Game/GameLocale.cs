using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace POE2Radar.Core.Game;

/// <summary>
/// Display-language selector and localized game-data tables for English (<c>"en"</c>, default),
/// Simplified Chinese (<c>"zh-CN"</c>), and Traditional Chinese (<c>"zh-TW"</c>).
///
/// <para>Display translation is decoupled from the game client's language: reverse item-name
/// lookups (<see cref="ItemNameToEnglish"/>) and game-UI signatures (<see cref="MatchesUiText"/>)
/// accept English, Traditional Chinese, and Simplified Chinese client strings regardless of
/// <see cref="Language"/>.</para>
/// </summary>
public static class GameLocale
{
    public const string English = "en";
    public const string SimplifiedChinese = "zh-CN";
    public const string TraditionalChinese = "zh-TW";

    private static volatile string _language = English;

    /// <summary>Active display language (<c>"en"</c>, <c>"zh-CN"</c>, or <c>"zh-TW"</c>).</summary>
    public static string Language
    {
        get => _language;
        set => _language = Normalize(value);
    }

    public static bool IsEnglish => ReferenceEquals(_language, English);
    public static bool IsZhCn => ReferenceEquals(_language, SimplifiedChinese);
    public static bool IsZhTw => ReferenceEquals(_language, TraditionalChinese);
    public static bool IsChinese => !IsEnglish;

    /// <summary>DirectWrite locale tag for CJK glyph shaping (<c>"zh-cn"</c>, <c>"zh-tw"</c>, or <c>"en-us"</c>).</summary>
    public static string DWriteLocale => IsZhCn ? "zh-cn" : IsZhTw ? "zh-tw" : "en-us";

    /// <summary>Normalize a user/config language tag to one of the supported canonical tags.</summary>
    public static string Normalize(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return English;
        var l = lang.Trim().Replace('_', '-');
        if (l.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
            || l.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)
            || l.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
            || l.Equals("zh-MO", StringComparison.OrdinalIgnoreCase))
            return TraditionalChinese;
        if (l.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || l.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || l.Equals("zh-SG", StringComparison.OrdinalIgnoreCase)
            || l.Equals("zh", StringComparison.OrdinalIgnoreCase))
            return SimplifiedChinese;
        return English;
    }

    private sealed class LocaleTables
    {
        public readonly Lazy<Dictionary<string, string>> Entities;
        public readonly Lazy<Dictionary<string, string>> Areas;
        public readonly Lazy<Dictionary<string, string>> Landmarks;
        public readonly Lazy<Dictionary<string, string>> ItemsToEn;
        public readonly Lazy<Dictionary<string, string>> ClientStrings;
        public readonly Lazy<Dictionary<string, string>> ItemsToZh;

        public LocaleTables(string locale)
        {
            Entities = new(() => LoadMap(locale, "entities"));
            Areas = new(() => LoadMap(locale, "areas"));
            Landmarks = new(() => LoadMap(locale, "landmark_labels"));
            ItemsToEn = new(() => LoadMap(locale, "items_to_en"));
            ClientStrings = new(() => LoadMap(locale, "client_strings"));
            ItemsToZh = new(() =>
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (zh, en) in ItemsToEn.Value) map.TryAdd(en, zh);
                return map;
            });
        }
    }

    private static readonly LocaleTables ZhTw = new(TraditionalChinese);
    private static readonly LocaleTables ZhCn = new(SimplifiedChinese);

    private static LocaleTables? ActiveTables => IsZhCn ? ZhCn : IsZhTw ? ZhTw : null;

    // Combined zh-TW + zh-CN -> English item lookup so pricing works on any Chinese client regardless of display language.
    private static readonly Lazy<Dictionary<string, string>> AllItemsToEn = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (zh, en) in ZhTw.ItemsToEn.Value) map[zh] = en;
        foreach (var (zh, en) in ZhCn.ItemsToEn.Value) map.TryAdd(zh, en);
        return map;
    });

    private static readonly Lazy<Dictionary<string, (string Name, string Desc)>> EndgameTagsCn = new(LoadEndgameTagsCn);

    internal static IReadOnlyDictionary<string, (string Name, string Desc)> ZhCnEndgameTags => EndgameTagsCn.Value;

    private static Dictionary<string, string> LoadMap(string locale, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var asm = typeof(GameLocale).Assembly;
            var logical = $"POE2Radar.Core.Game.i18n.{locale}.{name}.json";
            using var s = asm.GetManifestResourceStream(logical);
            if (s == null) return map;
            using var doc = JsonDocument.Parse(s);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v)
                    map[p.Name] = v;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GameLocale ({locale}/{name}) load failed: {ex.Message}");
        }
        return map;
    }

    private static Dictionary<string, (string Name, string Desc)> LoadEndgameTagsCn()
    {
        var map = new Dictionary<string, (string Name, string Desc)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var asm = typeof(GameLocale).Assembly;
            using var s = asm.GetManifestResourceStream("POE2Radar.Core.Game.i18n.zh-CN.endgame_tags.json");
            if (s == null) return map;
            using var doc = JsonDocument.Parse(s);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                var n = p.Value.TryGetProperty("name", out var nv) ? nv.GetString() ?? "" : "";
                var d = p.Value.TryGetProperty("desc", out var dv) ? dv.GetString() ?? "" : "";
                if (n.Length > 0) map[p.Name] = (n, d);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GameLocale (zh-CN/endgame_tags) load failed: {ex.Message}");
        }
        return map;
    }

    // ── Display lookups (identity / null when displaying English) ─────────────────────────────────

    /// <summary>Localized entity name for an <c>entity_names.json</c> key, or null when English/untranslated.</summary>
    public static string? EntityName(string tableKey)
        => ActiveTables is { } t && t.Entities.Value.TryGetValue(tableKey, out var v) ? v : null;

    /// <summary>Localized area / map name for a WorldAreas code, or null when English/untranslated.</summary>
    public static string? AreaName(string? areaCode)
        => ActiveTables is { } t && !string.IsNullOrEmpty(areaCode) && t.Areas.Value.TryGetValue(areaCode, out var v) ? v : null;

    /// <summary>Localized "Act N" label ("第 N 章" in Chinese, "Act N" in English).</summary>
    public static string ActLabel(int act)
        => act <= 0 ? "" : IsChinese ? $"第 {act} 章" : $"Act {act}";

    /// <summary>Localized curated landmark, campaign objective, or Sekhemas trial label.</summary>
    public static string Landmark(string? label)
    {
        if (string.IsNullOrEmpty(label) || ActiveTables is not { } t) return label ?? "";
        var trimmed = label.Trim();
        if (t.Landmarks.Value.TryGetValue(trimmed, out var exact)) return exact;

        if (trimmed.StartsWith("Boss - ", StringComparison.OrdinalIgnoreCase))
            return (IsZhCn ? "首领 - " : "頭目 - ") + Landmark(trimmed[7..].Trim());

        var paren = trimmed.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0 && trimmed.EndsWith(')'))
        {
            var head = trimmed[..paren].Trim();
            var note = trimmed[(paren + 2)..^1].Trim();
            return $"{Landmark(head)}（{TranslateAnnotation(note)}）";
        }
        return label;
    }

    private static string TranslateAnnotation(string note)
    {
        if (ActiveTables is { } t && t.Landmarks.Value.TryGetValue(note, out var known)) return known;
        if (Regex.Match(note, @"^\+?(\d+)\s+Weapon Set Passive Skill Points?$", RegexOptions.IgnoreCase) is { Success: true } ws)
            return IsZhCn ? $"+{ws.Groups[1].Value} 武器套装天赋点" : $"+{ws.Groups[1].Value} 武器組天賦點";
        if (Regex.Match(note, @"^\+?(\d+)\s+Passive(?: Skill)?(?: Points?)?$", RegexOptions.IgnoreCase) is { Success: true } ps)
            return IsZhCn ? $"+{ps.Groups[1].Value} 天赋点" : $"+{ps.Groups[1].Value} 天賦點";
        if (Regex.Match(note, @"^\+?(\d+)\s+Spirit$", RegexOptions.IgnoreCase) is { Success: true } sp)
            return $"+{sp.Groups[1].Value} 精魂";
        if (Regex.Match(note, @"^Phase\s+(\d+)$", RegexOptions.IgnoreCase) is { Success: true } ph)
            return IsZhCn ? $"第 {ph.Groups[1].Value} 阶段" : $"第 {ph.Groups[1].Value} 階段";
        return note switch
        {
            "Arena" => IsZhCn ? "竞技场" : "競技場",
            "Quest" => IsZhCn ? "任务" : "任務",
            "Optional" => IsZhCn ? "支线" : "支線",
            _ => note,
        };
    }

    /// <summary>Localized display name for a canonical-English item/unique/rune name.</summary>
    public static string ItemName(string? englishName)
    {
        if (string.IsNullOrWhiteSpace(englishName) || ActiveTables is not { } t) return englishName ?? "";
        return t.ItemsToZh.Value.TryGetValue(englishName.Trim(), out var v) ? v : englishName;
    }

    // ── Client-language-independent matching (always active regardless of display Language) ───────

    /// <summary>Canonical English item/unique name for a zh-TW or zh-CN client item name, or null if not mapped.</summary>
    public static string? ItemNameToEnglish(string? name)
        => !string.IsNullOrWhiteSpace(name) && AllItemsToEn.Value.TryGetValue(name.Trim(), out var en) ? en : null;

    private static readonly Lazy<Regex[]> RitualPatterns = new(() =>
        BuildUiPatterns("{0} Rituals Remaining").Concat(BuildUiPatterns("Offer Tribute to the King")).ToArray());

    /// <summary>True when a UI string read from memory matches the Ritual reward window in English, zh-TW, or zh-CN.</summary>
    public static bool MatchesRitualWindow(string text)
        => RitualPatterns.Value.Any(rx => rx.IsMatch(text));

    private static IEnumerable<Regex> BuildUiPatterns(string english)
    {
        static Regex Rx(string template)
        {
            var parts = Regex.Split(template.Trim(), @"\{\d+\}")
                .Select(p => Regex.Escape(p.Trim())).Where(p => p.Length > 0);
            return new Regex(string.Join(".*?", parts), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        yield return Rx(english);
        if (ZhTw.ClientStrings.Value.TryGetValue(english, out var tw)) yield return Rx(tw);
        if (ZhCn.ClientStrings.Value.TryGetValue(english, out var cn) && cn != tw) yield return Rx(cn);
    }
}
