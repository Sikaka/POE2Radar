using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>Classifies campaign and map objectives for automatic draw-only routes (adapted from PR #15).</summary>
public static class AutoRadarMatcher
{
    public enum TargetCategory { None, Transition, Boss, Waypoint, Checkpoint, Reward, Mechanic }

    private static readonly string[] BossTerms =
        ["boss", "arena", "throne", "executioner", "candlemass", "beira", "devourer", "crowbell", "king in the mists", "asala"];
    private static readonly string[] RewardTerms =
        ["passive", "permanent", "skill gem", "support gem", "spirit gem", "maximum life", "max life",
         "cold resistance", "fire resistance", "lightning resistance", "chaos resistance", "% cold res", "% fire res",
         "% lightning res", "% chaos res", "weapon set", "spirit reward", "+30 spirit", "resistance ring", "quest reward"];
    private static readonly string[] MechanicTerms =
        ["ritual", "breach", "expedition", "strongbox", "essence", "shrine", "abyss", "waygate", "gateway",
         "monolith", "runeshape", "rune", "quest chest", "questchest", "rare chest", "artificer", "landmark_",
         "tools", "lute", "hut", "gallows", "bench", "flask", "riches", "trove", "supplies", "lever", "generator", "altar", "vendor"];
    private static readonly string[] TransitionTerms = ["transition", "entrance", "exit", "stairs", "portal", "miningshaft"];
    private static readonly string[] ExitAliases = ["hall of the dead", "the heart of keth", "dreadnought"];
    private static readonly string[] MechanicEntrances = ["waygatedevice", "gateway", "abysssubarea", "expeditionsubarea"];

    private static string Label(NavTarget target) => target.CanonicalName ?? target.Name ?? "";

    public static TargetCategory Classify(NavTarget target)
    {
        var name = Label(target);
        var path = target.MatchKey ?? "";
        if (Contains(name, "waypoint") || Contains(path, "waypoint")) return TargetCategory.Waypoint;
        if (Contains(name, "checkpoint") || Contains(path, "checkpoint")) return TargetCategory.Checkpoint;
        if (target.Objective != null)
        {
            var category = target.Objective.Kind switch
            {
                CampaignPoiCatalog.TargetKind.Transition => TargetCategory.Transition,
                CampaignPoiCatalog.TargetKind.Boss => TargetCategory.Boss,
                CampaignPoiCatalog.TargetKind.Reward => TargetCategory.Reward,
                CampaignPoiCatalog.TargetKind.Mechanic => TargetCategory.Mechanic,
                _ => TargetCategory.None
            };
            if (category != TargetCategory.None) return category;
        }
        // A waygate or a league sub-encounter entrance is a mechanic, even if its name contains "gate".
        if (ContainsAny(name, MechanicEntrances) || ContainsAny(path, MechanicEntrances)) return TargetCategory.Mechanic;
        if (target.IsTransitionEntity || Contains(path, "areatransition") ||
            Contains(path, "/rooms/unique/exit") || Contains(path, "/rooms/unique/entrance") ||
            ZoneGuide.Shared.IsKnownAreaName(name) ||
            (name.StartsWith("Return to ", StringComparison.OrdinalIgnoreCase) && ZoneGuide.Shared.IsKnownAreaName(name[10..])) ||
            ContainsAny(name, ExitAliases) ||
            name.Equals("Entrance", StringComparison.OrdinalIgnoreCase) || name.Equals("Exit", StringComparison.OrdinalIgnoreCase))
            return TargetCategory.Transition;

        if (target.IsUniqueBoss || ContainsAny(name, BossTerms) || Contains(path, "boss") || Contains(path, "arena"))
            return TargetCategory.Boss;
        if (ContainsAny(name, RewardTerms) || (target.IsCommunity && target.IsChest)) return TargetCategory.Reward;
        if (ContainsAny(name, MechanicTerms) || ContainsAny(path, MechanicTerms))
            return TargetCategory.Mechanic;
        if (ContainsAny(name, TransitionTerms) || ContainsAny(path, TransitionTerms)) return TargetCategory.Transition;
        return target.IsCommunity ? TargetCategory.Mechanic : TargetCategory.None;
    }

    public static bool ShouldAutoSelect(NavTarget target, AutoRadarSettings? settings)
    {
        if (settings is not { Enabled: true } || !target.AutoEligible) return false;
        return Classify(target) switch
        {
            TargetCategory.Waypoint => settings.Waypoints,
            TargetCategory.Checkpoint => settings.Checkpoints,
            TargetCategory.Boss => settings.Bosses || (settings.Rewards && ContainsAny(Label(target), RewardTerms)),
            TargetCategory.Reward => settings.Rewards,
            TargetCategory.Mechanic => settings.Mechanics,
            TargetCategory.Transition => settings.Transitions,
            _ => false,
        };
    }

    // Marker matching is more specific than category filtering: two nearby mechanics must not be
    // treated as the same objective just because both are classified as mechanics.
    public static bool SameObjective(NavTarget tile, NavTarget entity)
    {
        if (tile.IsEntity || !entity.IsEntity || tile.UserDefined) return false;
        if (tile.Objective != null && entity.Objective != null)
            return string.Equals(tile.Objective.Id, entity.Objective.Id, StringComparison.OrdinalIgnoreCase);
        if (entity.Objective is { } liveObjective && CampaignPoiCatalog.MatchesLabel(liveObjective, Label(tile))) return true;
        if (tile.Objective is { } staticObjective && CampaignPoiCatalog.MatchesLabel(staticObjective, Label(entity))) return true;
        var category = Classify(tile);
        var other = Classify(entity);
        var tileName = BaseLabel(Label(tile));
        var entityName = BaseLabel(Label(entity));
        if (tileName.Length > 0 && tileName.Equals(entityName, StringComparison.OrdinalIgnoreCase) &&
            (category == other || tile.IsCommunity && entity.IsCommunity)) return true;
        if (category != other) return false;
        if (category is TargetCategory.Waypoint or TargetCategory.Checkpoint) return true;
        if (category == TargetCategory.Boss)
            return tileName.Equals("Boss Room", StringComparison.OrdinalIgnoreCase) ||
                tileName.Equals("Boss Arena", StringComparison.OrdinalIgnoreCase) ||
                (entityName.Length >= 5 && Contains(tileName, entityName));
        if (category == TargetCategory.Transition)
            return entity.IsTransitionEntity && (GenericTransition(tileName) || GenericTransition(entityName));
        return false;
    }

    public static string? TryGetShadowingEntityId(NavTarget tile, IReadOnlyList<NavTarget> targets, float maxDistance = 45f)
    {
        if (tile.IsEntity || tile.UserDefined) return null;
        string? best = null;
        var bestDistance = maxDistance * maxDistance;
        foreach (var candidate in targets)
        {
            if (!candidate.IsEntity) continue;
            var distance = NumVec2.DistanceSquared(tile.Grid, candidate.Grid);
            if (distance > bestDistance || !SameObjective(tile, candidate)) continue;
            if (best != null && distance == bestDistance && string.CompareOrdinal(candidate.Id, best) >= 0) continue;
            best = candidate.Id;
            bestDistance = distance;
        }
        return best;
    }

    /// <summary>Completed exits remain destinations; matching defeated bosses and opened/consumed rewards retire the marker.</summary>
    public static bool MatchesCompletion(NavTarget tile, NavTarget completed)
    {
        var category = Classify(tile);
        return category is not (TargetCategory.None or TargetCategory.Transition) && SameObjective(tile, completed);
    }

    public static bool IsCompleted(Poe2Live.EntityDot entity) => entity.IconComplete || !entity.IsAlive ||
        (entity.Category == Poe2Live.EntityCategory.Chest && entity.Opened);

    /// <summary>Several identical live boss statues in one arena share the lowest stable entity ID.</summary>
    public static Dictionary<string, string> BossDuplicates(IReadOnlyList<NavTarget> targets)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var bosses = targets.Where(t => t.IsUniqueBoss && t.IsEntity)
            .OrderBy(t => uint.TryParse(t.Id.AsSpan(2), out var id) ? id : uint.MaxValue).ToArray();
        var kept = new List<NavTarget>();
        foreach (var boss in bosses)
        {
            var same = kept.FirstOrDefault(t => string.Equals(Label(t), Label(boss), StringComparison.OrdinalIgnoreCase)
                && NumVec2.DistanceSquared(t.Grid, boss.Grid) <= 100f * 100f);
            if (!string.IsNullOrEmpty(same.Id)) aliases[boss.Id] = same.Id;
            else kept.Add(boss);
        }
        return aliases;
    }

    private static string BaseLabel(string name)
    {
        var paren = name.IndexOf('(');
        return (paren >= 0 ? name[..paren] : name).Trim();
    }

    private static bool GenericTransition(string label) =>
        label.Equals("Exit", StringComparison.OrdinalIgnoreCase) || label.Equals("Entrance", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("Transition", StringComparison.OrdinalIgnoreCase) || label.Equals("Area Transition", StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string text, string term) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
    private static bool ContainsAny(string text, string[] terms) => terms.Any(t => Contains(text, t));
}
