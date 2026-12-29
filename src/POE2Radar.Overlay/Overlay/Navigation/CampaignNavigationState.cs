using POE2Radar.Overlay.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>Per-instance campaign route state. The caller holds the navigation lock for mutations.</summary>
public sealed class CampaignNavigationState
{
    private readonly HashSet<string> _automatic = new(StringComparer.Ordinal);
    private readonly HashSet<string> _categoryAutomatic = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _knownAliases = new(StringComparer.Ordinal);
    private Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private AutoRadarSettings? _lastSettings;
    public bool Suspended { get; private set; }
    public IReadOnlyDictionary<string, string> Aliases => _aliases;

    public List<NavTarget> CleanTargets(IReadOnlyList<NavTarget> candidates, IReadOnlyList<NavTarget> completed, bool enabled,
        bool deduplicateBosses = true)
    {
        _aliases = enabled && deduplicateBosses ? AutoRadarMatcher.BossDuplicates(candidates) : new(StringComparer.Ordinal);
        if (!enabled) return candidates.ToList();
        var active = candidates.Where(t => t.IsEntity && !_aliases.ContainsKey(t.Id)).ToArray();
        foreach (var tile in candidates)
        {
            if (tile.IsEntity || tile.UserDefined || _retired.Contains(tile.Id)) continue;
            var distance = AutoRadarMatcher.Classify(tile) == AutoRadarMatcher.TargetCategory.Boss ? 65f : 45f;
            var shadow = AutoRadarMatcher.TryGetShadowingEntityId(tile, active, distance);
            if (shadow != null) _aliases[tile.Id] = shadow;
            else if (completed.Any(e => NumVec2.DistanceSquared(tile.Grid, e.Grid) <= distance * distance &&
                AutoRadarMatcher.MatchesCompletion(tile, e))) _retired.Add(tile.Id);
        }
        foreach (var (from, to) in _aliases)
        {
            if (_knownAliases.Count < 4096 || _knownAliases.ContainsKey(from)) _knownAliases[from] = to;
            if (_dismissed.Contains(from) || _dismissed.Contains(to)) { _dismissed.Add(from); _dismissed.Add(to); }
        }
        return candidates.Where(t => (t.UserDefined || !_retired.Contains(t.Id)) && !_aliases.ContainsKey(t.Id)).ToList();
    }

    public string ActiveId(string id) => _aliases.TryGetValue(id, out var alias) ? alias : id;

    /// <summary>Move selected routes between equivalent static and live targets, preserving the user's slot and choice.</summary>
    public void Reconcile(List<string> selected, IReadOnlyList<NavTarget> targets, ISet<uint> completedIds, bool clean)
    {
        var available = targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < selected.Count;)
        {
            var id = selected[i];
            var replacement = clean ? ActiveId(id) : id;
            if (clean && replacement == id && !available.Contains(id))
            {
                // A live entity can leave the awake list. Its known static fallback is still useful.
                var fallback = _knownAliases.FirstOrDefault(kv => kv.Value == id && available.Contains(kv.Key));
                if (!string.IsNullOrEmpty(fallback.Key)) replacement = fallback.Key;
            }
            if ((clean && _retired.Contains(replacement) && !available.Contains(replacement)) ||
                (replacement.StartsWith("e:", StringComparison.Ordinal) && uint.TryParse(replacement.AsSpan(2), out var completedId) && completedIds.Contains(completedId)))
            {
                selected.RemoveAt(i);
                _dismissed.Add(replacement);
                continue;
            }
            if (replacement != id)
            {
                var auto = _automatic.Remove(id);
                var category = _categoryAutomatic.Remove(id);
                if (selected.Contains(replacement))
                {
                    // If either of the duplicate selections was manual, retain that status.
                    if (!auto) { _automatic.Remove(replacement); _categoryAutomatic.Remove(replacement); }
                    selected.RemoveAt(i);
                    continue;
                }
                selected[i] = replacement;
                if (auto) _automatic.Add(replacement);
                if (category) _categoryAutomatic.Add(replacement);
            }
            i++;
        }
        _automatic.IntersectWith(selected);
        _categoryAutomatic.IntersectWith(selected);
    }

    public void Sync(List<string> selected, IReadOnlyList<NavTarget> targets, AutoRadarSettings settings,
        NumVec2 player, int cap, Func<NavTarget, bool> exclude)
    {
        if (_lastSettings != null && _lastSettings != settings)
        {
            if (!_lastSettings.Enabled && settings.Enabled) _dismissed.Clear();
            Suspended = false;
        }
        _lastSettings = settings;
        if (!settings.Enabled)
        {
            selected.RemoveAll(id => _categoryAutomatic.Contains(id));
            _categoryAutomatic.Clear();
            _automatic.IntersectWith(selected);
            return;
        }
        var desired = targets.Where(t => AutoRadarMatcher.ShouldAutoSelect(t, settings)).ToArray();
        var desiredIds = desired.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        selected.RemoveAll(id => _automatic.Contains(id) && !desiredIds.Contains(id));
        _automatic.IntersectWith(selected);
        _categoryAutomatic.IntersectWith(selected);
        if (Suspended || selected.Count >= cap) return;
        foreach (var target in desired.OrderBy(t => NumVec2.DistanceSquared(t.Grid, player)).ThenBy(t => t.Id, StringComparer.Ordinal))
        {
            if (selected.Count >= cap) break;
            if (exclude(target) || _dismissed.Contains(target.Id) || selected.Contains(target.Id)) continue;
            selected.Add(target.Id);
            MarkAutomatic(target.Id, category: true);
        }
    }

    public void MarkAutomatic(string id, bool category)
    {
        _automatic.Add(id);
        if (category) _categoryAutomatic.Add(id);
    }

    public bool CanAutoSelect(string id) => !Suspended && !_dismissed.Contains(id);

    public void MarkManual(string id)
    {
        _automatic.Remove(id);
        _categoryAutomatic.Remove(id);
        _dismissed.Remove(id);
        foreach (var (from, to) in _knownAliases)
        {
            if (from == id) _dismissed.Remove(to);
            if (to == id) _dismissed.Remove(from);
        }
    }

    public void Dismiss(string id)
    {
        _automatic.Remove(id);
        _categoryAutomatic.Remove(id);
        _dismissed.Add(id);
        foreach (var (from, to) in _knownAliases)
        {
            if (from == id) _dismissed.Add(to);
            if (to == id) _dismissed.Add(from);
        }
    }

    public void ClearAutomatic()
    {
        _automatic.Clear();
        _categoryAutomatic.Clear();
        Suspended = true;
    }

    /// <summary>Re-arm auto-selection after a <see cref="ClearAutomatic"/> (F7) — used when in-game
    /// path targeting is turned back ON, so Auto-Radar resumes exactly as before the disable.</summary>
    public void Resume() => Suspended = false;
}
