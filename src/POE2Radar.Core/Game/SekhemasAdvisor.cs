using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>Read-only advice for the Trial of the Sekhemas. Room indices are local to each floor layer.</summary>
public static class SekhemasAdvisor
{
    public enum Profile { Balanced, PreserveHonour, Rewards, NoHit }
    public enum MarkerKind { Crystal, Lever, Exit, Portal, Chest, Hourglass, Chalice }
    public readonly record struct RoomId(int Layer, int Index);
    public readonly record struct ScreenRect(float X, float Y, float W, float H);
    public sealed record Room(RoomId Id, string Type, string Reward, string Affliction, NumVec2 Center, ScreenRect? Rect);
    public readonly record struct Link(RoomId From, RoomId To, int State);
    public sealed record Resources(int Water, int Bronze, int Silver, int Gold, float? HonourPercent);
    public sealed record Floor(IReadOnlyList<Room> Rooms, IReadOnlyList<Link> Links, RoomId Current, Resources? Resources);
    public sealed record Choice(Room Room, float Score, bool Recommended, bool Selectable);
    public sealed record Plan(IReadOnlyList<Choice> Choices, IReadOnlyList<RoomId> Route, Resources? Resources, Profile Profile,
        Room CurrentRoom, ScreenRect? GraphBounds);
    public readonly record struct Marker(uint Id, NumVec2 Grid, MarkerKind Kind, string Label);

    public static bool IsTrial(string area) => area.StartsWith("Sanctum", StringComparison.Ordinal);

    public static Profile ParseProfile(string? value) => Enum.TryParse<Profile>(value, true, out var profile) &&
        Enum.IsDefined(profile) ? profile : Profile.Balanced;

    /// <summary>Use the best complete path to the last room; a dead end can never win on score.</summary>
    public static Plan? Solve(Floor floor, Profile profile)
    {
        if (floor.Rooms.Count < 2 || floor.Rooms.Select(r => r.Id).Distinct().Count() != floor.Rooms.Count) return null;
        var rooms = floor.Rooms.ToDictionary(r => r.Id);
        if (!rooms.ContainsKey(floor.Current)) return null;
        var lastLayer = rooms.Keys.Max(r => r.Layer);
        if (rooms.Keys.Count(r => r.Layer == lastLayer) != 1 || floor.Current.Layer >= lastLayer) return null;
        var options = floor.Links.Where(l => l.From.Layer + 1 == l.To.Layer && rooms.ContainsKey(l.From) &&
            rooms.ContainsKey(l.To) && l.State > 0).ToLookup(l => l.From);
        var selectable = options[floor.Current].Where(l => l.State == 1).Select(l => l.To).ToHashSet();
        if (selectable.Count == 0) return null;

        var scores = new Dictionary<RoomId, float>();
        var next = new Dictionary<RoomId, RoomId>();
        foreach (var room in floor.Rooms.OrderByDescending(r => r.Id.Layer).ThenBy(r => r.Id.Index))
        {
            var score = Score(room, profile, floor.Resources);
            if (room.Id.Layer == lastLayer) { scores[room.Id] = score; continue; }
            var best = options[room.Id].Where(l => room.Id != floor.Current || selectable.Contains(l.To))
                .Select(l => l.To).Distinct().Where(scores.ContainsKey)
                .OrderByDescending(id => scores[id]).ThenBy(id => id.Index).ToArray();
            if (best.Length == 0) continue;
            next[room.Id] = best[0];
            scores[room.Id] = score + scores[best[0]];
        }
        if (!next.ContainsKey(floor.Current)) return null;
        var route = new List<RoomId>();
        for (var id = floor.Current; next.TryGetValue(id, out var target); id = target) route.Add(target);
        var choices = floor.Rooms.Where(r => r.Id.Layer > floor.Current.Layer && scores.ContainsKey(r.Id))
            .Select(r => new Choice(r, Score(r, profile, floor.Resources), route.Contains(r.Id), selectable.Contains(r.Id))).ToArray();
        var rects = floor.Rooms.Where(r => r.Rect.HasValue).Select(r => r.Rect!.Value).ToArray();
        ScreenRect? graphBounds = null;
        if (rects.Length > 0)
        {
            var left = rects.Min(r => r.X);
            var top = rects.Min(r => r.Y);
            graphBounds = new(left, top, rects.Max(r => r.X + r.W) - left, rects.Max(r => r.Y + r.H) - top);
        }
        return new(choices, route, floor.Resources, profile, rooms[floor.Current], graphBounds);
    }

    public static float Score(Room room, Profile profile, Resources? resources)
    {
        var riskMultiplier = profile switch { Profile.PreserveHonour => 1.8f, Profile.NoHit => 1.6f, Profile.Rewards => 0.7f, _ => 1f };
        if (resources?.HonourPercent is < 35f) riskMultiplier *= 1.5f;
        var risk = room.Type.ToLowerInvariant() switch
        {
            "escape" => 1f, "ritual" => 2f, "chalice" => 3f, "hourglass" => 4f, "gauntlet" => 5f, "boss" => 0f, _ => 4f
        };
        var affliction = (room.Affliction + " " + SekhemasCatalog.Description(room.Affliction)).Trim().ToLowerInvariant();
        if (affliction.Length > 0 && affliction is not ("none" or "no affliction"))
        {
            risk += 3f;
            if (HasAny(affliction, "ends the trial", "cannot restore", "deceptive mirror", "spiked exit", "death toll", "additional random minor")) risk += 12f;
            else if (HasAny(affliction, "honour", "honor", "damage", "trap")) risk += 5f;
            else if (HasAny(affliction, "movement", "speed", "sluggish", "blind", "vision")) risk += 2f;
            if (profile == Profile.NoHit && HasAny(affliction, "on room completion", "after completing", "deceptive mirror")) risk += 20f;
        }
        var reward = room.Reward.ToLowerInvariant();
        var benefit = HasAny(reward, "large fountain", "honour", "honor") ? 7f :
            HasAny(reward, "fountain", "boon", "merchant") ? 4f :
            HasAny(reward, "gold") ? 5f : HasAny(reward, "silver") ? 3f :
            HasAny(reward, "bronze", "cache", "key", "water", "pledge") ? 2f : 0f;
        if (profile == Profile.Rewards && HasAny(reward, "key", "cache")) benefit *= 2f;
        if (HasAny(reward, "curse", "affliction")) benefit -= 3f;
        if (resources?.HonourPercent is < 50f && HasAny(reward, "fountain", "honour", "honor")) benefit *= 1.6f;
        return benefit - risk * riskMultiplier;
    }

    public static string RoomType(string id) => id.Split('_').ElementAtOrDefault(1) switch
    {
        "Arena" => "Hourglass", "Lair" => "Chalice", "Explore" => "Escape",
        { Length: > 0 } name => name, _ => ""
    };

    public static string RewardName(string id)
    {
        var value = id.ToLowerInvariant();
        var tier = value.Contains("gold") ? "Gold" : value.Contains("silver") ? "Silver" : "Bronze";
        if (value.Contains("key")) return tier + " Key";
        if (HasAny(value, "cache", "chest")) return tier + " Cache";
        if (HasAny(value, "fountain", "water")) return HasAny(value, "large", "major", "legend") ? "Large Fountain" : "Fountain";
        if (HasAny(value, "honour", "honor")) return "Honour";
        if (value.Contains("merchant")) return "Merchant";
        if (value.Contains("pledge")) return "Pledge to Kochai";
        if (value.Contains("boon")) return "Boon";
        return id;
    }

    public static MarkerKind? Classify(string path)
    {
        if (!path.StartsWith("Metadata/", StringComparison.Ordinal)) return null;
        if (path.Contains("HourglassLethal", StringComparison.Ordinal)) return MarkerKind.Crystal;
        if (path.Contains("SanctumGenericLever", StringComparison.Ordinal)) return MarkerKind.Lever;
        if (HasAny(path, "SanctumLogicDoor", "FloorTransitionDoor", "KethDoor", "SanctumAirlockBlocker")) return MarkerKind.Exit;
        if (path.Contains("PortalPlatform", StringComparison.Ordinal)) return MarkerKind.Portal;
        // Actual keyed reward caches inherit MarakethChestBase in the game table. The SmallChests
        // family contains ordinary pots, urns and breakable chests, which are not trial rewards.
        if (path.StartsWith("Metadata/Chests/MarakethSanctum/", StringComparison.Ordinal) && SekhemasCatalog.RewardChestName(path) != null)
            return MarkerKind.Chest;
        if (path.Contains("Hourglass", StringComparison.Ordinal)) return MarkerKind.Hourglass;
        if (path.Contains("Chalice", StringComparison.Ordinal)) return MarkerKind.Chalice;
        return null;
    }

    public static Marker? EntityMarker(Poe2Live.EntityDot dot)
    {
        if (dot.IconComplete || dot.Opened || !dot.IsAlive || Classify(dot.Metadata) is not { } kind) return null;
        string label = kind switch
        {
            MarkerKind.Crystal => "Crystal", MarkerKind.Lever => "Lever", MarkerKind.Exit => "Trial door",
            MarkerKind.Portal => "Portal", MarkerKind.Hourglass => "Hourglass", MarkerKind.Chalice => "Chalice",
            _ => SekhemasCatalog.RewardChestName(dot.Metadata) ?? "Reward cache"
        };
        return new(dot.Id, dot.Grid, kind, label);
    }

    private static bool HasAny(string text, params string[] words) => words.Any(word => text.Contains(word, StringComparison.Ordinal));
}
