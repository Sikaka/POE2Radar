using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Structured radar target catalog loaded from the embedded <c>RadarTargets.json</c>.
/// Resolves terrain tile landmarks per area (exact area code, wildcard area pattern such as
/// <c>MapSunTemple*</c> / <c>Sanctum*</c>, then global <c>*</c>), evaluating primary patterns
/// and ordered <c>Alternatives</c>.
///
/// <para>Entity-typed entries (<c>TargetType == "Entity"</c>) and room-gated entries
/// (<c>Rooms</c> non-empty when no room graph is available) are excluded from tile matching so
/// wildcard <c>"*"</c> room rules never label arbitrary terrain tiles.</para>
/// </summary>
public sealed class RadarTargetCatalog
{
    public sealed record TileRule(
        string Pattern,
        bool IsPathPattern,
        string Label,
        string[]? Rooms,
        int ExpectedCount = 0,
        int EntryIndex = -1,
        bool IsAlternative = false,
        bool IsGlobal = false,
        TileAnchor? Anchor = null)
    {
        public bool HasRooms => Rooms is { Length: > 0 };
    }

    public sealed record EntityRule(string Pattern, string Label);

    private readonly Dictionary<string, List<TileRule>> _exactAreas;
    private readonly List<(string AreaPattern, List<TileRule> Rules)> _wildcardAreas;
    private readonly List<TileRule> _globalRules;
    private readonly Dictionary<string, List<EntityRule>> _exactEntityAreas;
    private readonly List<(string AreaPattern, List<EntityRule> Rules)> _wildcardEntityAreas;
    private readonly List<EntityRule> _globalEntityRules;

    private static readonly Lazy<RadarTargetCatalog> LazyShared = new(LoadEmbedded);

    public static RadarTargetCatalog Shared => LazyShared.Value;

    private RadarTargetCatalog(
        Dictionary<string, List<TileRule>> exactAreas,
        List<(string AreaPattern, List<TileRule> Rules)> wildcardAreas,
        List<TileRule> globalRules,
        Dictionary<string, List<EntityRule>>? exactEntityAreas = null,
        List<(string AreaPattern, List<EntityRule> Rules)>? wildcardEntityAreas = null,
        List<EntityRule>? globalEntityRules = null)
    {
        _exactAreas = exactAreas;
        _wildcardAreas = wildcardAreas;
        _globalRules = globalRules;
        _exactEntityAreas = exactEntityAreas ?? new(StringComparer.OrdinalIgnoreCase);
        _wildcardEntityAreas = wildcardEntityAreas ?? new();
        _globalEntityRules = globalEntityRules ?? new();
    }

    public static RadarTargetCatalog Parse(string json)
    {
        var exact = new Dictionary<string, List<TileRule>>(StringComparer.OrdinalIgnoreCase);
        var wildcards = new List<(string AreaPattern, List<TileRule> Rules)>();
        var global = new List<TileRule>();
        var exactEntities = new Dictionary<string, List<EntityRule>>(StringComparer.OrdinalIgnoreCase);
        var wildcardEntities = new List<(string AreaPattern, List<EntityRule> Rules)>();
        var globalEntities = new List<EntityRule>();

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new RadarTargetCatalog(exact, wildcards, global, exactEntities, wildcardEntities, globalEntities);

        var nextEntryIndex = 0;
        foreach (var areaProp in doc.RootElement.EnumerateObject())
        {
            if (areaProp.Value.ValueKind != JsonValueKind.Array) continue;
            var rules = new List<TileRule>();
            var entityRules = new List<EntityRule>();

            foreach (var item in areaProp.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var entryIndex = nextEntryIndex++;

                var displayName = item.TryGetProperty("DisplayName", out var dnProp) ? dnProp.GetString() : null;
                var primaryName = item.TryGetProperty("Name", out var nProp) ? nProp.GetString() : null;
                var label = !string.IsNullOrWhiteSpace(displayName) ? displayName : primaryName;
                if (string.IsNullOrWhiteSpace(label)) continue;

                // Entity targets match live entities by metadata path, not terrain tiles.
                if (item.TryGetProperty("TargetType", out var ttProp) &&
                    string.Equals(ttProp.GetString(), "Entity", StringComparison.OrdinalIgnoreCase))
                {
                    AddEntityCandidate(entityRules, item, label);
                    continue;
                }

                var isGlobalArea = string.Equals(areaProp.Name, "*", StringComparison.Ordinal);
                var parentExpected = ReadExpectedCount(item, 0);
                AddCandidate(rules, item, label, entryIndex, isAlternative: false, fallbackExpected: parentExpected, isGlobal: isGlobalArea);

                if (item.TryGetProperty("Alternatives", out var altsProp) && altsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var alt in altsProp.EnumerateArray())
                    {
                        if (alt.ValueKind != JsonValueKind.Object) continue;
                        AddCandidate(rules, alt, label, entryIndex, isAlternative: true, fallbackExpected: parentExpected, isGlobal: isGlobalArea);
                    }
                }
            }

            if (entityRules.Count > 0)
            {
                if (string.Equals(areaProp.Name, "*", StringComparison.Ordinal))
                    globalEntities.AddRange(entityRules);
                else if (WildcardMatcher.HasWildcard(areaProp.Name))
                    wildcardEntities.Add((areaProp.Name, entityRules));
                else if (exactEntities.TryGetValue(areaProp.Name, out var existingEnt))
                    existingEnt.AddRange(entityRules);
                else
                    exactEntities[areaProp.Name] = entityRules;

                // When an area already defines an active in-world Entity rule for an objective (e.g.
                // SpireCorpseChest -> "Fallen Dekhara"), drop speculative decorative overlay room rules
                // (e.g. *overlay_superman*) so possible spawn alcoves are not shown as confirmed targets.
                var entityLabels = new HashSet<string>(entityRules.Select(e => e.Label), StringComparer.OrdinalIgnoreCase);
                rules.RemoveAll(r => entityLabels.Contains(r.Label) && IsOverlayRoomRule(r));
            }

            if (rules.Count == 0) continue;

            // Drop redundant non-path short-name rules when the same area already has a room-graph rule
            // for the exact same label (e.g. decorative "diagonal_trim" duplicating "*landmark*" in G2_4_2).
            var roomLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rules)
                if (r.HasRooms) roomLabels.Add(r.Label);
            if (roomLabels.Count > 0)
                rules.RemoveAll(r => !r.HasRooms && !r.IsPathPattern && roomLabels.Contains(r.Label));

            if (string.Equals(areaProp.Name, "*", StringComparison.Ordinal))
                global.AddRange(rules);
            else if (WildcardMatcher.HasWildcard(areaProp.Name))
                wildcards.Add((areaProp.Name, rules));
            else if (exact.TryGetValue(areaProp.Name, out var existing))
                existing.AddRange(rules);
            else
                exact[areaProp.Name] = rules;
        }

        return new RadarTargetCatalog(exact, wildcards, global, exactEntities, wildcardEntities, globalEntities);
    }

    private static bool IsOverlayRoomRule(TileRule rule) =>
        rule.Rooms is { Length: > 0 } &&
        rule.Rooms.All(p => p.Contains("overlay", StringComparison.OrdinalIgnoreCase));

    private static void AddEntityCandidate(List<EntityRule> rules, JsonElement elem, string label)
    {
        var rawName = elem.TryGetProperty("Name", out var nProp) ? nProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(rawName) || rawName.Trim() == "*") return;
        rules.Add(new EntityRule(rawName.Trim(), label));
    }

    private static int ReadExpectedCount(JsonElement elem, int fallback) =>
        elem.TryGetProperty("ExpectedCount", out var ecProp)
        && ecProp.ValueKind == JsonValueKind.Number
        && ecProp.TryGetInt32(out var ec)
            ? ec
            : fallback;

    private static void AddCandidate(
        List<TileRule> rules,
        JsonElement elem,
        string label,
        int entryIndex,
        bool isAlternative,
        int fallbackExpected,
        bool isGlobal)
    {
        if (elem.TryGetProperty("TargetType", out var ttProp) &&
            string.Equals(ttProp.GetString(), "Entity", StringComparison.OrdinalIgnoreCase))
            return;

        var rawName = elem.TryGetProperty("Name", out var nProp) ? nProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(rawName)) return;

        string[]? rooms = null;
        if (elem.TryGetProperty("Rooms", out var roomsProp) && roomsProp.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var r in roomsProp.EnumerateArray())
            {
                var rs = r.GetString();
                if (!string.IsNullOrWhiteSpace(rs)) list.Add(rs.Trim());
            }
            if (list.Count > 0) rooms = list.ToArray();
        }
        var hasRooms = rooms is { Length: > 0 };

        var normalized = WildcardMatcher.NormalizeTilePath(rawName.Trim());
        if (string.IsNullOrEmpty(normalized)) return;

        // A bare "*" pattern is only valid when scoped by room names; skip unguarded wildcards.
        if (normalized == "*" && !hasRooms) return;

        var isPathPattern = normalized.IndexOf('/') >= 0
                            || normalized.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase);

        var expectedCount = ReadExpectedCount(elem, fallbackExpected);
        rules.Add(new TileRule(normalized, isPathPattern, label, rooms, expectedCount, entryIndex, isAlternative, isGlobal,
            TileAnchor.Parse(rawName)));
    }

    /// <summary>
    /// Resolve a terrain tile's friendly label for <paramref name="areaCode"/>.
    /// Checks exact area rules, then wildcard area rules, then global <c>*</c> rules.
    /// </summary>
    public string? TryMatchTile(string areaCode, string tilePath, string? tileName = null) =>
        TryMatchTileRule(areaCode, tilePath, tileName)?.Label;

    /// <summary>Resolve a terrain tile to its matching <see cref="TileRule"/> metadata.</summary>
    public TileRule? TryMatchTileRule(string areaCode, string tilePath, string? tileName = null)
    {
        var normalizedPath = WildcardMatcher.NormalizeTilePath(tilePath);
        if (string.IsNullOrEmpty(normalizedPath) && string.IsNullOrWhiteSpace(tileName))
            return null;

        if (!string.IsNullOrEmpty(areaCode))
        {
            if (_exactAreas.TryGetValue(areaCode, out var exactRules) &&
                TryMatchRules(exactRules, normalizedPath, tileName, out var exactRule))
                return exactRule;

            foreach (var (areaPattern, wcRules) in _wildcardAreas)
            {
                if (WildcardMatcher.MatchesArea(areaCode, areaPattern) &&
                    TryMatchRules(wcRules, normalizedPath, tileName, out var wcRule))
                    return wcRule;
            }
        }

        if (TryMatchRules(_globalRules, normalizedPath, tileName, out var globalRule))
            return globalRule;

        return null;
    }

    /// <summary>
    /// Resolve a room's friendly label from <c>AreaGraphs</c> room names (e.g.
    /// <c>Metadata/Terrain/.../Rooms/Unique/exit_1.arm</c>). Checks room-gated rules in exact area,
    /// wildcard areas, and global <c>*</c>, then falls back to universal unique entrance/exit rooms.
    /// </summary>
    public string? TryMatchRoom(string areaCode, string roomName) =>
        TryMatchRoomRule(areaCode, roomName)?.Label;

    /// <summary>Resolve a room path to its friendly label and owning catalog <c>EntryIndex</c> (<c>-1</c> for universal fallback).</summary>
    public (string Label, int EntryIndex)? TryMatchRoomRule(string areaCode, string roomName)
        => TryMatchRoomDetails(areaCode, roomName) is { } rule ? (rule.Label, rule.EntryIndex) : null;

    /// <summary>The matching room rule, including its count and alternative-entry metadata.</summary>
    public TileRule? TryMatchRoomDetails(string areaCode, string roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName) || roomName.Contains("/Rooms/Overlays/", StringComparison.OrdinalIgnoreCase)) return null;

        if (!string.IsNullOrEmpty(areaCode))
        {
            if (_exactAreas.TryGetValue(areaCode, out var exactRules) &&
                TryMatchRoomRules(exactRules, roomName, out var exactRule))
                return exactRule;

            foreach (var (areaPattern, wcRules) in _wildcardAreas)
            {
                if (WildcardMatcher.MatchesArea(areaCode, areaPattern) &&
                    TryMatchRoomRules(wcRules, roomName, out var wcRule))
                    return wcRule;
            }
        }

        if (TryMatchRoomRules(_globalRules, roomName, out var globalRule))
            return globalRule;

        // Universal fallback for PoE2's standard unique entrance/exit and checkpoint rooms across any zone.
        if (WildcardMatcher.IsLikeMatch(roomName, "*/Rooms/Unique/entrance*.arm"))
            return new TileRule(roomName, true, "Entrance", null, IsGlobal: true);
        if (WildcardMatcher.IsLikeMatch(roomName, "*/Rooms/Unique/exit*.arm"))
            return new TileRule(roomName, true, "Exit", null, IsGlobal: true);
        if (WildcardMatcher.IsLikeMatch(roomName, "*checkpoint*.arm"))
            return new TileRule(roomName, true, "Checkpoint", null, IsGlobal: true);

        return null;
    }

    /// <summary>
    /// Resolve a live in-world entity metadata path against <c>TargetType: "Entity"</c> rules for
    /// <paramref name="areaCode"/> (exact area, wildcard area, then global <c>*</c>).
    /// </summary>
    public string? TryMatchEntity(string areaCode, string entityMetadata)
    {
        if (string.IsNullOrWhiteSpace(entityMetadata)) return null;

        if (!string.IsNullOrEmpty(areaCode))
        {
            if (_exactEntityAreas.TryGetValue(areaCode, out var exactRules) &&
                TryMatchEntityRules(exactRules, entityMetadata, out var exactLabel))
                return exactLabel;

            foreach (var (areaPattern, wcRules) in _wildcardEntityAreas)
            {
                if (WildcardMatcher.MatchesArea(areaCode, areaPattern) &&
                    TryMatchEntityRules(wcRules, entityMetadata, out var wcLabel))
                    return wcLabel;
            }
        }

        if (TryMatchEntityRules(_globalEntityRules, entityMetadata, out var globalLabel))
            return globalLabel;

        return null;
    }

    private static bool TryMatchEntityRules(List<EntityRule> rules, string entityMetadata, out string? label)
    {
        foreach (var rule in rules)
        {
            var matched = WildcardMatcher.HasWildcard(rule.Pattern)
                ? WildcardMatcher.IsLikeMatch(entityMetadata, rule.Pattern)
                : entityMetadata.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase);
            if (matched)
            {
                label = rule.Label;
                return true;
            }
        }
        label = null;
        return false;
    }

    private static bool TryMatchRoomRules(List<TileRule> rules, string roomName, out TileRule? matchedRule)
    {
        foreach (var rule in rules)
        {
            if (rule.Rooms is not { Length: > 0 }) continue;
            if (string.Equals(rule.Label, "Boss Room", StringComparison.OrdinalIgnoreCase) &&
                IsNonArenaBossRoom(roomName))
                continue;
            foreach (var roomPattern in rule.Rooms)
            {
                if (WildcardMatcher.IsLikeMatch(roomName, roomPattern))
                {
                    matchedRule = rule;
                    return true;
                }
            }
        }
        matchedRule = null;
        return false;
    }

    private static bool IsNonArenaBossRoom(string roomName)
    {
        if (roomName.Contains("/Rooms/Overlays/", StringComparison.OrdinalIgnoreCase))
            return true;
        var slash = roomName.LastIndexOf('/');
        var file = slash >= 0 ? roomName[(slash + 1)..] : roomName;
        return file.Contains("bossentrance", StringComparison.OrdinalIgnoreCase)
               || file.Contains("bosstransition", StringComparison.OrdinalIgnoreCase)
               || file.Contains("boss_transition", StringComparison.OrdinalIgnoreCase)
               || file.Contains("boss_side", StringComparison.OrdinalIgnoreCase)
               || file.Contains("boss_door", StringComparison.OrdinalIgnoreCase)
               || file.Contains("boss_exit", StringComparison.OrdinalIgnoreCase)
               || file.Contains("bossman_exit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryMatchRules(
        List<TileRule> rules, string normalizedPath, string? tileName, out TileRule? matchedRule)
    {
        foreach (var rule in rules)
        {
            // Room-gated rules cannot be evaluated without room bounds; never match arbitrary tiles.
            if (rule.HasRooms) continue;

            if (rule.IsPathPattern)
            {
                if (string.IsNullOrEmpty(normalizedPath)) continue;
                var matched = WildcardMatcher.HasWildcard(rule.Pattern)
                    ? WildcardMatcher.IsLikeMatch(normalizedPath, rule.Pattern)
                    : normalizedPath.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase);
                if (matched) { matchedRule = rule; return true; }
            }
            else if (!string.IsNullOrWhiteSpace(tileName))
            {
                // Short tile names (e.g. "stairsup", "entrancedown", "door") only match the tile's
                // detail name, never substrings of full .tdt paths, to avoid false positives on props.
                var matched = WildcardMatcher.HasWildcard(rule.Pattern)
                    ? WildcardMatcher.IsLikeMatch(tileName, rule.Pattern)
                    : string.Equals(tileName, rule.Pattern, StringComparison.OrdinalIgnoreCase);
                if (matched) { matchedRule = rule; return true; }
            }
        }

        matchedRule = null;
        return false;
    }

    private static RadarTargetCatalog LoadEmbedded()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("RadarTargets"));
            if (resName == null)
                return new RadarTargetCatalog(new(StringComparer.OrdinalIgnoreCase), new(), new());

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null)
                return new RadarTargetCatalog(new(StringComparer.OrdinalIgnoreCase), new(), new());

            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load radar targets catalog: {ex.Message}");
            return new RadarTargetCatalog(new(StringComparer.OrdinalIgnoreCase), new(), new());
        }
    }
}
