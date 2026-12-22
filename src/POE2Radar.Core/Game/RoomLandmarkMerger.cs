namespace POE2Radar.Core.Game;

/// <summary>Merge confirmed room geometry with tile markers, with the catalog's primary-room precedence.</summary>
public static class RoomLandmarkMerger
{
    public sealed record Candidate(Poe2Live.Landmark Marker, int Left, int Top, int Right, int Bottom,
        string Group, int ExpectedCount);

    public static List<Poe2Live.Landmark> Merge(IReadOnlyList<Poe2Live.Landmark> tiles, IReadOnlyList<Candidate> rooms)
    {
        var accepted = rooms.Where(r => r.Marker.UserDefined).ToList();
        var automatic = rooms.Where(r => !r.Marker.UserDefined)
            .OrderBy(r => r.Marker.CatalogAlternative)
            .DistinctBy(r => (r.Group, r.Left, r.Top, r.Right, r.Bottom));
        foreach (var group in automatic.GroupBy(r => r.Group))
        {
            var primary = group.Where(r => !r.Marker.CatalogAlternative).ToArray();
            var alternatives = group.Where(r => r.Marker.CatalogAlternative).ToArray();
            static bool WithinCount(Candidate[] candidates) => candidates.Length > 0 &&
                (candidates[0].ExpectedCount <= 0 || candidates.Length <= candidates[0].ExpectedCount);
            if (WithinCount(primary)) accepted.AddRange(primary);
            else if (WithinCount(alternatives)) accepted.AddRange(alternatives);
        }
        // Generic boss room names are only useful when there is one unambiguous room in the area.
        if (accepted.Count(r => !r.Marker.UserDefined && Label(r.Marker) == "Boss Room") > 1)
            accepted.RemoveAll(r => !r.Marker.UserDefined && Label(r.Marker) == "Boss Room");

        var roomEntries = accepted.Select(r => r.Marker.CatalogEntryIndex).Where(i => i >= 0).ToHashSet();
        var merged = tiles.Where(t => t.UserDefined || !t.CatalogAlternative || !roomEntries.Contains(t.CatalogEntryIndex)).ToList();
        foreach (var room in accepted)
        {
            // An explicit named room may share its bounds with unrelated shrines/rewards. Only a
            // marker of the same objective covers it. An explicit user room remains authoritative.
            if (!room.Marker.UserDefined && merged.Any(t => Covers(t, room))) continue;
            merged.Add(room.Marker);
        }
        return merged;
    }

    private static string Label(Poe2Live.Landmark marker) => marker.CuratedName ?? marker.Name;

    private static bool Covers(Poe2Live.Landmark existing, Candidate room)
    {
        var point = existing.Center;
        if (point.X < room.Left || point.X > room.Right || point.Y < room.Top || point.Y > room.Bottom) return false;
        if (existing.Objective != null && room.Marker.Objective != null)
            return string.Equals(existing.Objective.Id, room.Marker.Objective.Id, StringComparison.OrdinalIgnoreCase);
        var name = Label(existing);
        var label = Label(room.Marker);
        if (room.Marker.Objective is { } objective && CampaignPoiCatalog.MatchesLabel(objective, name)) return true;
        if (string.Equals(name, label, StringComparison.OrdinalIgnoreCase)) return true;
        // Named boss room rules may use a "Boss - " prefix while curated tiles carry the
        // boss name followed by reward or phase information. They cover the same objective.
        if (label.StartsWith("Boss - ", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(BossName(name), BossName(label), StringComparison.OrdinalIgnoreCase)) return true;
        return label switch
        {
            "Checkpoint" => Contains(name, "checkpoint") || Contains(existing.Path, "checkpoint"),
            "Boss Room" or "Boss Arena" => (Contains(existing.Path, "boss") || Contains(existing.Path, "arena") || Contains(name, "boss")) &&
                !Contains(existing.Path, "entrance") && !Contains(existing.Path, "transition") && !Contains(existing.Path, "boss_side") &&
                !Contains(existing.Path, "boss_exit"),
            "Exit" or "Entrance" => Contains(existing.Path, "areatransition") || ZoneGuide.Shared.IsKnownAreaName(name)
                || Contains(name, "exit") || Contains(name, "entrance") || Contains(name, "transition"),
            _ => false,
        };
    }

    private static string BossName(string name)
    {
        if (name.StartsWith("Boss - ", StringComparison.OrdinalIgnoreCase)) name = name[7..];
        var annotation = name.IndexOf(" (", StringComparison.Ordinal);
        return (annotation >= 0 ? name[..annotation] : name).Trim();
    }

    private static bool Contains(string value, string part) => value.Contains(part, StringComparison.OrdinalIgnoreCase);
}
