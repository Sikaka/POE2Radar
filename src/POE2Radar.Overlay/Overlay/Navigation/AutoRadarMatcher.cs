using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// Classifies navigation targets (static landmarks and live entity POIs) against
/// <see cref="AutoRadarSettings"/> so the master Auto-Radar switch only auto-selects the
/// target categories the player enabled (transitions/exits, bosses, waypoints, checkpoints, mechanics).
/// </summary>
public static class AutoRadarMatcher
{
    private static readonly string[] BossTerms =
    [
        "boss", "arena", "throne", "bunker", "executioner", "candlemass", "beira",
        "devourer", "crowbell", "king in the mists", "asala",
    ];

    private static readonly string[] MechanicTerms =
    [
        "ritual", "breach", "expedition", "strongbox", "strongboxes", "essence",
        "shrine", "abyss", "waygate", "monolith", "runeshape", "rune",
        "questchests", "quest chest", "rare chest", "artificer", "landmark_", "skill gem",
        "support gem", "spirit gem", "passive", "maximum life", "permanent buff",
        "tools", "lute", "hut", "gallows", "bench", "flask", "riches", "trove",
    ];

    private static readonly string[] TransitionTerms =
    [
        "transition", "entrance", "exit", "stairs", "portal", "miningshaft", "gate",
    ];

    public static bool ShouldAutoSelect(NavTarget target, AutoRadarSettings? settings)
    {
        if (settings is null || !settings.Enabled) return false;

        var name = target.Name ?? string.Empty;
        var path = target.MatchKey ?? string.Empty;

        if (ContainsAny(name, "waypoint") || ContainsAny(path, "waypoint"))
            return settings.Waypoints;

        if (ContainsAny(name, "checkpoint") || ContainsAny(path, "checkpoint"))
            return settings.Checkpoints;

        if (target.IsUniqueBoss || ContainsAny(name, BossTerms) || ContainsAny(path, "boss", "arena"))
            return settings.Bosses;

        if (ContainsAny(name, MechanicTerms) || ContainsAny(path, MechanicTerms))
            return settings.Mechanics;

        if (target.IsTransitionEntity || ContainsAny(name, TransitionTerms) || ContainsAny(path, TransitionTerms))
            return settings.Transitions;

        // Remaining curated static tile landmarks (e.g. "Mawdun Mine", "The Ardura Caravan", "Ogham Village")
        // represent zone exits/destinations.
        if (!target.IsEntity)
            return settings.Transitions;

        return false;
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
