using System.Text.Json;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Maps;

/// <summary>One kind of item that dropped in a map: how many, and what one was worth then (0 = no price).</summary>
public sealed record MapDrop(string Name, int Count, double Ex, string Category);

/// <summary>One map: its bonuses, the character's item rarity while in it, and what dropped.</summary>
public sealed record MapRun(string Id, DateTime StartUtc, DateTime EndUtc, double ActiveSec, string Code, int Level, string League,
    string[] Mods, bool Complete, double? Rarity, int? RarityMin, int? RarityMax, int[] Kills, long Gold, double ExPerDivine, MapDrop[] Drops)
{
    [System.Text.Json.Serialization.JsonIgnore] public double Value => Drops.Sum(d => d.Count * d.Ex);
    [System.Text.Json.Serialization.JsonIgnore] public int KillCount => Kills.Sum();
}

/// <summary>
/// Records, per map, the bonuses the game lists for it, the character's item rarity and everything that dropped with a
/// fixed identity (currency, runes, omens…; gear is left out, its price depends on its mods). Every drop near the player
/// counts once by entity id, also those the loot filter hides or nobody picks up. Leaving and coming back continues the
/// same map. All updates come from the world thread; <see cref="Runs"/> may be read from any thread.
/// </summary>
public sealed class MapRunTracker
{
    public readonly record struct Drop(uint Id, string Name, bool Gold, System.Numerics.Vector2 At, Func<int> Stack);
    public readonly record struct Monster(uint Id, int Rarity, bool Alive);
    public readonly record struct Priced(string Name, double Ex, string Category);

    private static readonly TimeSpan Resume = TimeSpan.FromMinutes(60), SaveEvery = TimeSpan.FromSeconds(20), Settle = TimeSpan.FromSeconds(3);
    private const double MinSeconds = 45;
    private const int MinKills = 20;

    private sealed class Item { public string Name { get; set; } = ""; public int Count { get; set; } public bool Gold { get; set; } public float X { get; set; } public float Y { get; set; } }

    /// <summary>A map still being recorded, with the ids already counted (kept on disk, so a restart goes on).</summary>
    private sealed class Live
    {
        public string Id { get; set; } = ""; public string Code { get; set; } = ""; public string League { get; set; } = "";
        public DateTime Start { get; set; } public DateTime Last { get; set; }
        public double Active { get; set; } public int Level { get; set; } public bool Complete { get; set; }
        public string[] Mods { get; set; } = [];
        public double RaritySum { get; set; } public double RarityTime { get; set; } public int? RarityMin { get; set; } public int? RarityMax { get; set; }
        public Dictionary<uint, Item> Items { get; set; } = new();
        public Dictionary<uint, int> Killed { get; set; } = new();
        [System.Text.Json.Serialization.JsonIgnore] public HashSet<uint> Alive = new();
        [System.Text.Json.Serialization.JsonIgnore] public HashSet<uint> Present = new();
    }

    private readonly string _path, _currentPath;
    private readonly Func<string, Priced?> _price;
    private readonly object _gate = new();
    private readonly List<MapRun> _done = new();
    private Live? _cur, _prev;                  // _prev = the last map, until this one is known to be another
    private nint _area;
    private string[]? _candidate;
    private DateTime _enteredUtc, _savedUtc;
    private MapRun? _curView;
    private double _exPerDivine = 1;

    public MapRunTracker(string directory, Func<string, Priced?> price)
    {
        _path = Path.Combine(directory, "map_runs.ndjson");
        _currentPath = Path.Combine(directory, "map_run_current.json");
        _price = price;
        try
        {
            if (File.Exists(_path))
                foreach (var line in File.ReadLines(_path))
                    try { if (JsonSerializer.Deserialize<MapRun>(line) is { Mods: not null, Drops: not null, Kills: not null } r) _done.Add(r); }
                    catch (JsonException) { /* skip a torn line */ }
            if (File.Exists(_currentPath)) _prev = JsonSerializer.Deserialize<Live>(File.ReadAllText(_currentPath));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>Finished maps, oldest first, and the one being played (null outside maps).</summary>
    public (IReadOnlyList<MapRun> Done, MapRun? Current) Runs { get { lock (_gate) return (_done.ToArray(), _curView); } }

    public static bool IsMap(string code) => code.StartsWith("Map", StringComparison.Ordinal) || code.StartsWith("ExpeditionLogBook_", StringComparison.Ordinal);

    /// <summary>One look at the current area. <paramref name="panel"/> and <paramref name="rarity"/> are null when unread.</summary>
    public void Update(DateTime now, nint area, string code, int level, string league, double exPerDivine, Poe2Live.MapPanel? panel, int? rarity,
        IEnumerable<Drop> drops, IEnumerable<Monster> monsters)
    {
        if (exPerDivine > 0) _exPerDivine = exPerDivine;
        if (!IsMap(code))
        {
            if (_cur != null) Leave();
            _area = area;
            // Too late to come back to it: the map is over.
            if (_prev != null && now - _prev.Last > Resume) { Finish(_prev); _prev = null; SaveCurrent(); }
            return;
        }
        if (_cur == null || _area != area)
        {
            if (_cur != null) Leave();
            _area = area; _enteredUtc = now; _candidate = null;
            _cur = new Live { Id = now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), Code = code, Level = level, League = league, Start = now, Last = now };
        }
        var cur = _cur;
        var dt = Math.Clamp((now - cur.Last).TotalSeconds, 0, 2);
        cur.Last = now; cur.Active += dt;
        if (league.Length > 0) cur.League = league;
        if (rarity is { } r)
        {
            cur.RaritySum += r * dt; cur.RarityTime += dt;
            cur.RarityMin = Math.Min(cur.RarityMin ?? r, r); cur.RarityMax = Math.Max(cur.RarityMax ?? r, r);
        }

        foreach (var m in monsters)
            if (m.Alive) cur.Alive.Add(m.Id);
            else if (cur.Alive.Contains(m.Id)) cur.Killed.TryAdd(m.Id, Math.Clamp(m.Rarity, 0, 3));

        var present = new HashSet<uint>();
        foreach (var d in drops)
        {
            present.Add(d.Id);
            if (cur.Items.ContainsKey(d.Id)) continue;
            var n = d.Stack();
            // Picked up and thrown back: a new id where the same stack just vanished. Hidden drops have no position.
            var again = d.At != default && cur.Items.Any(p => p.Value.Count == n && p.Value.Name == d.Name && !present.Contains(p.Key) && !cur.Present.Contains(p.Key)
                && Math.Abs(p.Value.X - d.At.X) < 15 && Math.Abs(p.Value.Y - d.At.Y) < 15);
            cur.Items[d.Id] = new Item { Name = d.Name, Count = again ? 0 : n, Gold = d.Gold, X = d.At.X, Y = d.At.Y };
        }
        cur.Present = present;

        // Right after a zone change the panel can still show the last area, so only a text seen twice counts.
        if (panel != null && now - _enteredUtc >= Settle)
        {
            var lines = panel.Lines.ToArray();
            if (_candidate != null && _candidate.SequenceEqual(lines))
            {
                cur.Mods = lines;
                cur.Complete |= panel.Complete;
                if (_prev != null) { if (SameMap(_prev, cur)) Merge(_prev, cur); else Finish(_prev); _prev = null; }
            }
            _candidate = lines;
        }
        lock (_gate) _curView = View(cur);
        if (now - _savedUtc >= SaveEvery) { _savedUtc = now; SaveCurrent(); }
    }

    /// <summary>Keep what is being recorded (on exit).</summary>
    public void Flush() => SaveCurrent();

    public void Delete(string id)
    {
        lock (_gate)
        {
            if (_done.RemoveAll(r => r.Id == id) == 0) return;
            Write(_path, string.Concat(_done.Select(r => JsonSerializer.Serialize(r) + "\n")));
        }
    }

    private void Leave()
    {
        if (_prev != null) Finish(_prev);
        _prev = _cur; _cur = null;
        lock (_gate) _curView = null;
        SaveCurrent();
    }

    private static bool SameMap(Live a, Live b)
    {
        if (a.Code != b.Code || a.Level != b.Level || b.Start - a.Last > Resume) return false;
        if (a.Mods.Length == 0 || b.Mods.Length == 0) return a.Mods.Length == b.Mods.Length;
        return a.Mods.Intersect(b.Mods).Count() >= 0.8 * Math.Min(a.Mods.Length, b.Mods.Length);   // the list can grow during a map
    }

    private static void Merge(Live old, Live cur)
    {
        cur.Id = old.Id; cur.Start = old.Start; cur.Active += old.Active; cur.Complete |= old.Complete;
        cur.RaritySum += old.RaritySum; cur.RarityTime += old.RarityTime;
        cur.RarityMin = old.RarityMin is { } lo ? Math.Min(lo, cur.RarityMin ?? lo) : cur.RarityMin;
        cur.RarityMax = old.RarityMax is { } hi ? Math.Max(hi, cur.RarityMax ?? hi) : cur.RarityMax;
        foreach (var (id, it) in old.Items) cur.Items[id] = it;
        foreach (var (id, k) in old.Killed) cur.Killed[id] = k;
    }

    private void Finish(Live l)
    {
        var run = View(l);
        if (l.Active < MinSeconds || run.KillCount < MinKills) return;   // looked in and left
        lock (_gate)
        {
            _done.Add(run);
            try { File.AppendAllText(_path, JsonSerializer.Serialize(run) + "\n"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Map statistics not saved: {ex.Message}"); }
        }
    }

    private MapRun View(Live l)
    {
        var kills = new int[4];
        foreach (var k in l.Killed.Values) kills[k]++;
        var drops = l.Items.Values.Where(i => !i.Gold && i.Count > 0).GroupBy(i => i.Name).Select(g =>
        {
            var p = _price(g.Key);
            return new MapDrop(p?.Name ?? g.Key, g.Sum(i => i.Count), p is { } x ? Math.Round(x.Ex, 4) : 0, p?.Category ?? "");
        }).OrderByDescending(d => d.Count * d.Ex).ThenByDescending(d => d.Count).ToArray();
        return new MapRun(l.Id, l.Start, l.Last, Math.Round(l.Active), l.Code, l.Level, l.League, l.Mods, l.Complete,
            l.RarityTime > 0 ? Math.Round(l.RaritySum / l.RarityTime, 1) : l.RarityMin, l.RarityMin, l.RarityMax, kills,
            l.Items.Values.Where(i => i.Gold).Sum(i => (long)i.Count), Math.Round(_exPerDivine, 2), drops);
    }

    private void SaveCurrent()
    {
        // Before the new map is recognised the last one still matters more: it may be the same map.
        var keep = _prev ?? _cur;
        if (keep == null) { try { File.Delete(_currentPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        else Write(_currentPath, JsonSerializer.Serialize(keep));
    }

    private static void Write(string path, string text)
    {
        try { File.WriteAllText(path + ".tmp", text); File.Move(path + ".tmp", path, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Map statistics not saved: {ex.Message}"); }
    }
}
