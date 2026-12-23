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
/// <see cref="ZoneGuide"/> / <see cref="EntityNameResolver"/>. The <c>translates</c> blocks are imported
/// but unused for now (English-only) so localization stays a future drop-in.</para>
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
    private readonly Dictionary<string, string> _contentToEn = new(StringComparer.OrdinalIgnoreCase); // any localized content name → canonical English
    private readonly Dictionary<string, string> _contentTw = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _contentDescTw = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _mapTw = new(StringComparer.OrdinalIgnoreCase);       // MapId → zh-TW
    private readonly Dictionary<string, string> _mapEnToTw = new(StringComparer.OrdinalIgnoreCase);   // English map name → zh-TW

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

    /// <summary>Effect description for a content display name (e.g. "Breach") in the active display language, or null when unknown.</summary>
    public string? ContentDesc(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var en = CanonicalContent(name);
        if (GameLocale.IsZhTw && _contentDescTw.TryGetValue(en, out var tw) && tw.Length > 0) return tw;
        if (GameLocale.IsZhCn && GameLocale.ZhCnEndgameTags.TryGetValue(en, out var cn) && cn.Desc.Length > 0) return cn.Desc;
        return _contentDesc.TryGetValue(en, out var d) ? d : null;
    }

    /// <summary>Icon asset basename (e.g. "AtlasIconContentBreach") for a content display name (any language), or null.</summary>
    public string? ContentIcon(string? name)
        => !string.IsNullOrEmpty(name) && _contentIcon.TryGetValue(CanonicalContent(name), out var i) ? i : null;

    /// <summary>Canonical English content name for a content string read from memory in any supported language.</summary>
    public string CanonicalContent(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var trimmed = name.Trim();
        if (_contentToEn.TryGetValue(trimmed, out var en)) return en;
        foreach (var (enKey, cn) in GameLocale.ZhCnEndgameTags)
            if (string.Equals(cn.Name, trimmed, StringComparison.OrdinalIgnoreCase)) return enKey;
        return trimmed;
    }

    /// <summary>Localized display label for a canonical-English Atlas content tag.</summary>
    public string DisplayContent(string englishName)
    {
        if (string.IsNullOrEmpty(englishName) || GameLocale.IsEnglish) return englishName;
        if (GameLocale.IsZhTw && _contentTw.TryGetValue(englishName, out var tw)) return tw;
        if (GameLocale.IsZhCn && GameLocale.ZhCnEndgameTags.TryGetValue(englishName, out var cn)) return cn.Name;
        return englishName;
    }

    /// <summary>Localized display name for an Atlas map (prefers <see cref="GameLocale.AreaName"/>).</summary>
    public string DisplayMap(string? mapId, string englishName)
    {
        if (GameLocale.IsEnglish) return englishName;
        if (GameLocale.AreaName(mapId) is { } area) return area;
        if (GameLocale.IsZhTw)
        {
            if (!string.IsNullOrEmpty(mapId) && _mapTw.TryGetValue(mapId, out var tw)) return tw;
            if (!string.IsNullOrEmpty(englishName) && _mapEnToTw.TryGetValue(englishName, out tw)) return tw;
        }
        if (GameLocale.IsZhCn && !string.IsNullOrEmpty(englishName))
        {
            foreach (var (code, meta) in _maps)
                if (string.Equals(meta.Name, englishName, StringComparison.OrdinalIgnoreCase) && GameLocale.AreaName(code) is { } cnArea)
                    return cnArea;
        }
        return englishName;
    }

    /// <summary>English → active display language map for all known Atlas maps and content tags (used by <c>/api/i18n</c>).</summary>
    public IReadOnlyDictionary<string, string> LocalizedNames()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (GameLocale.IsEnglish) return d;
        if (GameLocale.IsZhTw)
            foreach (var (en, tw) in _mapEnToTw) d[en] = tw;
        foreach (var (code, meta) in _maps)
            if (meta.Name.Length > 0 && GameLocale.AreaName(code) is { } a) d[meta.Name] = a;
        if (GameLocale.IsZhTw)
            foreach (var (en, tw) in _contentTw) d[en] = tw;
        else if (GameLocale.IsZhCn)
            foreach (var (en, cn) in GameLocale.ZhCnEndgameTags) d[en] = cn.Name;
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
                        var enName = Str(v, "name");
                        data._maps[prop.Name] = new MapMeta(
                            Name: enName,
                            Type: Str(v, "type"),
                            Group: Str(v, "group"),
                            Tags: tags);
                        if (v.TryGetProperty("translates", out var tr) && Str(tr, "traditional chinese") is { Length: > 0 } twMap
                            && enName.Length > 0 && twMap != enName)
                        {
                            data._mapTw[prop.Name] = twMap;
                            data._mapEnToTw.TryAdd(enName, twMap);
                        }
                    }
                }

            // ── atlas_content.json: id → { name, icon, desc, translates } → keyed here by display NAME ─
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
                        if (v.TryGetProperty("translates", out var tr) && tr.ValueKind == JsonValueKind.Object)
                            foreach (var lang in tr.EnumerateObject())
                            {
                                if (lang.Value.ValueKind != JsonValueKind.Object) continue;
                                var trName = Str(lang.Value, "name");
                                var trDesc = Str(lang.Value, "desc");
                                if (trName.Length > 0 && !trName.StartsWith("[DNT]", StringComparison.Ordinal))
                                {
                                    data._contentToEn.TryAdd(trName, name);
                                    if (string.Equals(lang.Name, "traditional chinese", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (trName != name) data._contentTw[name] = trName;
                                        if (trDesc.Length > 0) data._contentDescTw[name] = trDesc;
                                    }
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
    }

    private static Stream? OpenResource(Assembly asm, string contains)
    {
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains(contains));
        return name == null ? null : asm.GetManifestResourceStream(name);
    }

    private static string Str(JsonElement e, string prop)
        => e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
