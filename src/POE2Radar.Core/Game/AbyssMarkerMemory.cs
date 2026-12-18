namespace POE2Radar.Core.Game;

/// <summary>Area-scoped memory of previously observed Abyss positions and completion (PR #25).</summary>
public sealed class AbyssMarkerMemory
{
    private readonly Dictionary<(string Kind, int X, int Y), Poe2Live.EntityDot> _markers = new();
    private nint _area;
    private uint _hash;

    public void Reset() { _markers.Clear(); _area = 0; _hash = 0; }

    public static string? Kind(string metadata)
    {
        if (metadata.EndsWith("/Abyss/AbyssCrack", StringComparison.Ordinal)) return "Abyss Crack";
        if (metadata.EndsWith("/Abyss/AbyssFinalNodeBase", StringComparison.Ordinal)) return "Abyss Pit";
        if (metadata.EndsWith("/Abyss/AbyssSubAreaTransition", StringComparison.Ordinal)) return "Abyss Entrance";
        return null;
    }

    public void Update(List<Poe2Live.EntityDot> dots, nint area, uint hash, bool enabled)
    {
        if (!enabled || area != _area || hash != _hash)
        {
            _markers.Clear();
            _area = area;
            _hash = hash;
        }
        if (!enabled || area == 0) return;
        var present = new HashSet<(string Kind, int X, int Y)>();
        var ids = new HashSet<uint>(dots.Select(d => d.Id));
        for (var i = 0; i < dots.Count; i++)
        {
            var d = dots[i];
            if (Kind(d.Metadata) is not { } kind || !float.IsFinite(d.Grid.X) || !float.IsFinite(d.Grid.Y) ||
                d.Grid.X < 0 || d.Grid.Y < 0 || d.Grid.X > 100000 || d.Grid.Y > 100000) continue;
            var key = (kind, (int)MathF.Round(d.Grid.X), (int)MathF.Round(d.Grid.Y));
            if (_markers.TryGetValue(key, out var old) && old.IconComplete) d = d with { IconComplete = true };
            d = d with { Poi = true };
            dots[i] = d;
            if (_markers.Count < 512 || _markers.ContainsKey(key)) _markers[key] = d with { Address = 0 };
            present.Add(key);
        }
        var entrances = _markers.Where(m => m.Key.Kind == "Abyss Entrance").Select(m => m.Value.Grid).ToArray();
        foreach (var key in _markers.Keys.ToArray())
        {
            var d = _markers[key];
            if (key.Kind == "Abyss Pit" && entrances.Any(p => System.Numerics.Vector2.DistanceSquared(p, d.Grid) < 25))
                _markers[key] = d = d with { IconComplete = true };
            if (!present.Contains(key) && ids.Add(d.Id)) dots.Add(d);
        }
        // Update the currently loaded pit too when its depths entrance opens at the same location.
        for (var i = 0; i < dots.Count; i++)
            if (Kind(dots[i].Metadata) == "Abyss Pit" && entrances.Any(p => System.Numerics.Vector2.DistanceSquared(p, dots[i].Grid) < 25))
                dots[i] = dots[i] with { IconComplete = true };
    }
}
