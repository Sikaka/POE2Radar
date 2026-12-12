using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// Classifies navigation targets (static landmarks and live entity POIs) against
/// <see cref="AutoRadarSettings"/> so the master Auto-Radar switch only auto-selects the
/// target categories the player enabled (transitions/exits, bosses, waypoints, checkpoints, mechanics).
/// </summary>
public static class AutoRadarMatcher
{
    private enum TargetCategory
    {
        None = 0,
        Transition = 1,
        Boss = 2,
        Waypoint = 3,
        Checkpoint = 4,
        Mechanic = 5,
    }

    private static readonly string[] BossTerms =
    [
        "boss", "arena", "throne", "bunker", "executioner", "candlemass", "beira",
        "devourer", "crowbell", "king in the mists", "asala",
    ];

    private static readonly string[] MechanicTerms =
    [
        "ritual", "breach", "expedition", "strongbox", "strongboxes", "essence",
        "shrine", "abyss", "waygate", "gateway", "monolith", "runeshape", "rune",
        "questchests", "quest chest", "rare chest", "artificer", "landmark_", "skill gem",
        "support gem", "spirit gem", "passive", "maximum life", "permanent buff",
        "tools", "lute", "hut", "gallows", "bench", "flask", "riches", "trove",
    ];

    private static readonly string[] TransitionTerms =
    [
        "transition", "entrance", "exit", "stairs", "portal", "miningshaft", "gate",
    ];

    private static readonly string[] KnownExitAliases =
    [
        "hall of the dead",
        "the heart of keth",
        "dreadnought",
    ];

    public static bool ShouldAutoSelect(NavTarget target, AutoRadarSettings? settings)
    {
        if (settings is null || !settings.Enabled) return false;

        return Classify(target) switch
        {
            TargetCategory.Waypoint   => settings.Waypoints,
            TargetCategory.Checkpoint => settings.Checkpoints,
            TargetCategory.Boss       => settings.Bosses,
            TargetCategory.Mechanic   => settings.Mechanics,
            TargetCategory.Transition => settings.Transitions,
            _                         => false,
        };
    }

    /// <summary>
    /// Return the entity ID (<c>"e:..."</c>) of a co-located live entity target of the same functional
    /// category shadowing a static tile target, or <c>null</c> when none shadows it.
    /// </summary>
    public static string? TryGetShadowingEntityId(
        NavTarget target,
        IReadOnlyList<NavTarget> allTargets,
        float maxDistance = 45f)
    {
        if (target.IsEntity || allTargets.Count == 0) return null;

        var cat = Classify(target);
        var maxSq = maxDistance * maxDistance;
        for (var i = 0; i < allTargets.Count; i++)
        {
            var other = allTargets[i];
            if (!other.IsEntity) continue;
            if (NumVec2.DistanceSquared(target.Grid, other.Grid) > maxSq) continue;

            if ((cat != TargetCategory.None && Classify(other) == cat)
                || string.Equals(target.Name, other.Name, StringComparison.OrdinalIgnoreCase))
                return other.Id;
        }
        return null;
    }

    /// <summary>
    /// True when a static tile target (<see cref="NavTarget.IsEntity"/> == <c>false</c>) sits next
    /// to a live entity target of the same functional category (e.g. static Waypoint tile alongside
    /// the live Waypoint entity), so Auto-Radar prefers the live entity without booking two slots.
    /// </summary>
    public static bool IsShadowedByEntityTarget(
        NavTarget target,
        IReadOnlyList<NavTarget> allTargets,
        float maxDistance = 45f) =>
        TryGetShadowingEntityId(target, allTargets, maxDistance) is not null;

    /// <summary>
    /// True when a completed/dead/opened entity corresponds to the same functional category as a
    /// co-located static tile landmark (preventing an ordinary chest from dismissing an Exit/Waypoint).
    /// </summary>
    public static bool DoesEntityMatchTileCompletion(
        Poe2Live.EntityCategory entityCategory,
        Poe2Live.Rarity entityRarity,
        string entityMetadata,
        string tileLabel,
        string tilePath)
    {
        var tileCat = Classify(new NavTarget("t:", tileLabel, NumVec2.Zero, tilePath, IsEntity: false));
        var isBossEntity = entityCategory == Poe2Live.EntityCategory.Monster && entityRarity == Poe2Live.Rarity.Unique;
        var entCat = Classify(NavEntityProbe(
            entityMetadata,
            entityCategory == Poe2Live.EntityCategory.Transition,
            isBossEntity));

        if (tileCat == TargetCategory.Waypoint)
            return entCat == TargetCategory.Waypoint;
        if (tileCat == TargetCategory.Checkpoint)
            return entCat == TargetCategory.Checkpoint;
        if (tileCat == TargetCategory.Boss)
            return isBossEntity || entCat == TargetCategory.Boss;
        if (tileCat == TargetCategory.Mechanic)
            return entCat == TargetCategory.Mechanic
                   && entityCategory != Poe2Live.EntityCategory.Monster;
        return false;
    }

    private static NavTarget NavEntityProbe(string metadata, bool isTransition, bool isBoss) =>
        new("e:", "", NumVec2.Zero, metadata, IsEntity: true, IsUniqueBoss: isBoss, IsTransitionEntity: isTransition);

    private static TargetCategory Classify(NavTarget target)
    {
        var name = target.Name ?? string.Empty;
        var path = target.MatchKey ?? string.Empty;

        if (ContainsAny(name, "waypoint") || ContainsAny(path, "waypoint"))
            return TargetCategory.Waypoint;

        if (ContainsAny(name, "checkpoint") || ContainsAny(path, "checkpoint"))
            return TargetCategory.Checkpoint;

        // Explicit exits (Transition entity, AreaTransitions folder, progression zone names such as
        // "Buried Shrines", known exit aliases, or exact "Entrance"/"Exit" labels) must run BEFORE
        // generic Boss/Mechanic keyword matching so exits aren't hijacked by "shrine"/"boss"/"arena".
        if (target.IsTransitionEntity
            || ContainsAny(path, "areatransition", "/rooms/unique/exit", "/rooms/unique/entrance")
            || ZoneGuide.Shared.IsKnownAreaName(name)
            || ContainsAny(name, KnownExitAliases)
            || string.Equals(name, "Entrance", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Exit", StringComparison.OrdinalIgnoreCase))
            return TargetCategory.Transition;

        if (target.IsUniqueBoss || ContainsAny(name, BossTerms) || ContainsAny(path, "boss", "arena"))
            return TargetCategory.Boss;

        if (ContainsAny(name, MechanicTerms) || ContainsAny(path, MechanicTerms))
            return TargetCategory.Mechanic;

        if (ContainsAny(name, TransitionTerms) || ContainsAny(path, TransitionTerms))
            return TargetCategory.Transition;

        return TargetCategory.None;
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (var i = 0; i < terms.Length; i++)
            if (text.Contains(terms[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
