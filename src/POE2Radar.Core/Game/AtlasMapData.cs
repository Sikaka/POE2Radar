using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Static Atlas reference data — the offline classification + content layer that pairs with the live
/// node read in <see cref="Poe2Atlas"/>. Two embedded tables (both adopted from the GameHelper2 Atlas
/// plugin, generated from GGG .dat dumps for PoE2 0.5.x):
///
/// <para><b>atlas_maps.json</b> — keyed by the internal WorldArea MapId (e.g. <c>MapBurialBog</c>,
/// exactly the code <see cref="Poe2Atlas.ResolveTags"/> reads): display name + <c>type</c>
/// (normal/unique) + <c>group</c> + cross-cutting <c>tags</c> (<c>lineage</c>, <c>arbiter</c>, …). This
/// gives us classification the code-prefix <see cref="Poe2Atlas.Classify"/> can't derive.</para>
///
/// <para><b>atlas_content.json</b> — keyed by content id, but consumed here as a content <b>display
/// name → {icon basename, effect description}</b> map (our rolled-content tags arrive as names, not
/// ids, so the id key is only used during load).</para>
///
/// <para>Loaded once; read-only. Unmapped ids degrade gracefully (the live name still shows). Mirrors
/// <see cref="ZoneGuide"/> / <see cref="EntityNameResolver"/>.</para>
///
/// <para><b>Localization.</b> Internally every map/content name is CANONICAL ENGLISH — that is what the
/// settings (highlight rules, colour groups) and the icon/description lookups key on. A Traditional-Chinese
/// client hands us zh-TW names from memory, so <see cref="CanonicalContent"/> maps any known translated
/// content name (the <c>translates</c> blocks, every language) back to English; display goes through
/// <see cref="DisplayContent"/> / <see cref="DisplayMap"/>, which honour <see cref="GameLocale.Language"/>.</para>
/// </summary>
public sealed class AtlasMapData
{
    /// <summary>One map archetype's offline metadata. <see cref="Tags"/> is never null.</summary>
    public readonly record struct MapMeta(string Name, string Type, string Group, IReadOnlyList<string> Tags)
    {
        public bool HasTag(string tag) =>
            Tags != null && Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
    }

    private readonly Dictionary<string, MapMeta> _maps = new(StringComparer.OrdinalIgnoreCase);    // MapId → meta
    private readonly Dictionary<string, string> _contentDesc = new(StringComparer.OrdinalIgnoreCase); // content name → effect text
    private readonly Dictionary<string, string> _contentIcon = new(StringComparer.OrdinalIgnoreCase); // content name → icon basename
    private readonly Dictionary<string, string> _contentToEn = new(StringComparer.OrdinalIgnoreCase); // translated content name → English
    private readonly Dictionary<string, string> _contentZh = new(StringComparer.OrdinalIgnoreCase);   // English content name → zh-TW
    private readonly Dictionary<string, string> _contentDescZh = new(StringComparer.OrdinalIgnoreCase); // English content name → zh-TW effect text
    private readonly Dictionary<string, string> _mapZh = new(StringComparer.OrdinalIgnoreCase);       // MapId → zh-TW name (atlas_maps)
    private readonly Dictionary<string, string> _mapEnToZh = new(StringComparer.OrdinalIgnoreCase);   // English map name → zh-TW

    private static readonly string[] NoTags = Array.Empty<string>();

    /// <summary>The shared data, loaded once from the embedded tables.</summary>
    public static AtlasMapData Shared { get; } = LoadEmbedded();

    /// <summary>Number of mapped archetypes (0 ⇒ the table failed to load).</summary>
    public int MapCount => _maps.Count;
    /// <summary>Number of content types with a description/icon.</summary>
    public int ContentCount => _contentDesc.Count + _contentIcon.Count;

    /// <summary>Offline metadata for an internal MapId, or null when unmapped.</summary>
    public MapMeta? Get(string? mapId)
        => !string.IsNullOrEmpty(mapId) && _maps.TryGetValue(mapId, out var m) ? m : null;

    public bool TryGet(string? mapId, out MapMeta meta)
    {
        if (!string.IsNullOrEmpty(mapId)) return _maps.TryGetValue(mapId, out meta);
        meta = default; return false;
    }

    /// <summary>Effect description for a content name (e.g. "Breach"), in the display language, or null.</summary>
    public string? ContentDesc(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var en = CanonicalContent(name);
        if (GameLocale.IsZhTw && _contentDescZh.TryGetValue(en, out var z)) return z;
        return _contentDesc.TryGetValue(en, out var d) ? d : null;
    }

    /// <summary>Icon asset basename (e.g. "AtlasIconContentBreach") for a content name (any language), or null.</summary>
    public string? ContentIcon(string? name)
        => !string.IsNullOrEmpty(name) && _contentIcon.TryGetValue(CanonicalContent(name), out var i) ? i : null;

    /// <summary>The canonical English name for a content name read from memory in ANY client language
    /// (zh-TW, …); unknown names are returned unchanged. Language-independent.</summary>
    public string CanonicalContent(string name)
        => !string.IsNullOrEmpty(name) && _contentToEn.TryGetValue(name.Trim(), out var en) ? en : name;

    /// <summary>A canonical-English content / mechanic tag in the display language (unchanged when English
    /// or untranslated).</summary>
    public string DisplayContent(string englishName)
        => GameLocale.IsZhTw && !string.IsNullOrEmpty(englishName) && _contentZh.TryGetValue(englishName, out var z) ? z : englishName;

    /// <summary>A canonical-English map name in the display language: the official WorldAreas name for the
    /// MapId when known, else the atlas_maps translation (by MapId or by English name).</summary>
    public string DisplayMap(string? mapId, string englishName)
    {
        if (!GameLocale.IsZhTw) return englishName;
        if (GameLocale.AreaName(mapId) is { } a) return a;
        if (!string.IsNullOrEmpty(mapId) && _mapZh.TryGetValue(mapId, out var z)) return z;
        return !string.IsNullOrEmpty(englishName) && _mapEnToZh.TryGetValue(englishName, out z) ? z : englishName;
    }

    /// <summary>English → zh-TW for every known atlas map and content name (for the dashboard's tag labels).</summary>
    public IReadOnlyDictionary<string, string> ZhTwNames()
    {
        var d = new Dictionary<string, string>(_mapEnToZh, StringComparer.OrdinalIgnoreCase);
        // Prefer the current official WorldAreas name (regenerated per patch) over the older atlas_maps text.
        foreach (var (code, meta) in _maps)
            if (meta.Name.Length > 0 && GameLocale.AreaName(code) is { } a) d[meta.Name] = a;
        foreach (var (en, zh) in _contentZh) d[en] = zh;
        return d;
    }

    private static AtlasMapData LoadEmbedded()
    {
        var data = new AtlasMapData();
        try
        {
            var asm = Assembly.GetExecutingAssembly();

            // ── atlas_maps.json: MapId → { name, type, group, tags[] } ──────────────────────────────
            using (var s = OpenResource(asm, "atlas_maps"))
                if (s != null)
                {
                    var doc = JsonDocument.Parse(s);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var v = prop.Value;
                        IReadOnlyList<string> tags = NoTags;
                        if (v.TryGetProperty("tags", out var ta) && ta.ValueKind == JsonValueKind.Array)
                        {
                            var list = new List<string>();
                            foreach (var t in ta.EnumerateArray())
                                if (t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } ts) list.Add(ts);
                            if (list.Count > 0) tags = list;
                        }
                        data._maps[prop.Name] = new MapMeta(
                            Name: Str(v, "name"),
                            Type: Str(v, "type"),
                            Group: Str(v, "group"),
                            Tags: tags);
                        if (v.TryGetProperty("translates", out var tr) && Str(tr, ZhKey) is { Length: > 0 } zh
                            && Str(v, "name") is { Length: > 0 } en && zh != en)
                        {
                            data._mapZh[prop.Name] = zh;
                            data._mapEnToZh.TryAdd(en, zh);
                        }
                    }
                }

            // ── atlas_content.json: id → { name, icon, desc } → keyed here by display NAME ───────────
            using (var s = OpenResource(asm, "atlas_content"))
                if (s != null)
                {
                    var doc = JsonDocument.Parse(s);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var v = prop.Value;
                        var name = Str(v, "name");
                        if (name.Length == 0) continue;
                        var icon = Str(v, "icon");
                        var desc = Str(v, "desc");
                        if (icon.Length > 0) data._contentIcon[name] = icon;
                        if (desc.Length > 0) data._contentDesc[name] = desc;
                        // translates: { "<language>": { name, desc } } — every language maps back to English
                        // (the client language is independent of our display language).
                        if (v.TryGetProperty("translates", out var tr) && tr.ValueKind == JsonValueKind.Object)
                            foreach (var lang in tr.EnumerateObject())
                            {
                                if (lang.Value.ValueKind != JsonValueKind.Object) continue;
                                var ln = Str(lang.Value, "name");
                                if (ln.Length > 0 && ln != name) data._contentToEn.TryAdd(ln, name);
                                if (lang.Name == ZhKey)
                                {
                                    if (ln.Length > 0 && ln != name) data._contentZh.TryAdd(name, ln);
                                    var ld = Str(lang.Value, "desc");
                                    if (ld.Length > 0) data._contentDescZh.TryAdd(name, ld);
                                }
                            }
                    }
                }

            data.SeedSpecialBadges();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"AtlasMapData load failed: {ex.Message}");
        }
        return data;
    }

    // Special map-state content with a VisualIdentity icon but no EndgameMapContent row, so it's absent
    // from atlas_content.json. Ported from the GameHelper2 Atlas plugin (SeedSpecialBadges). The id drifts
    // ±1 per patch but the NAME is stable, so seeding the name→icon/desc here is patch-durable.
    private void SeedSpecialBadges()
    {
        const string grandMirror = "Grand Mirror";
        _contentIcon[grandMirror] = "AtlasIconContentGigaMirror";
        _contentDesc[grandMirror] = "Contains a reflection of the Map Boss. When the bosses are " +
            "defeated Delirium fog spreads to nearby Maps.";

        // Official zh-TW client text (ClientStrings) for badge / mechanic names absent from atlas_content.json:
        // MapDeliriumGigaMirrorName, TutorialPanelCorruption, TutorialPanelStrongboxes, ObjectDisplayTextShrine.
        foreach (var (en, zh) in new[] { (grandMirror, "宏偉之鏡"), ("Corruption", "腐化"), ("Strongboxes", "保險箱"), ("Shrine", "神殿") })
        {
            _contentZh.TryAdd(en, zh);
            _contentToEn.TryAdd(zh, en);
        }
    }

    private const string ZhKey = "traditional chinese";

    private static Stream? OpenResource(Assembly asm, string contains)
    {
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains(contains));
        return name == null ? null : asm.GetManifestResourceStream(name);
    }

    private static string Str(JsonElement e, string prop)
        => e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
