using System.Globalization;
using System.Text.RegularExpressions;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>
/// Read-only live reader for classic PoE2 Expedition encounters (in maps and Grand Expedition Logbooks):
/// accumulates the Detonator, Remnants (<c>ExpeditionRelic</c> + <c>ExpeditionRelicUpside*/Downside*</c>
/// mods), Runic/Normal/Chest markers (<c>ExpeditionMarker</c> → <c>Animated+0x288</c> → <c>.ao</c> path),
/// Logbook caves/bosses, placed explosives (<c>ExpeditionExplosive</c>), remaining explosive count from
/// the HUD detonator widget, and explosive radius/range bonuses from the area mod list.
/// </summary>
public sealed class Poe2Expedition
{
    public enum TargetKind
    {
        RunicMonster,
        NormalMonster,
        ChestCurrency,
        ChestMaps,
        ChestUniques,
        ChestJewellery,
        ChestLeague,
        ChestEssence,
        ChestFragments,
        ChestArmour,
        ChestWeapon,
        ChestOther,
        Cave,
        Boss,
        Monolith,
    }

    public readonly record struct MonolithInput(NumVec2 Grid, double BestEx, string BestName, bool Collected);

    public sealed record Remnant(uint Id, NumVec2 Grid, Vector3 World, IReadOnlyList<string> Mods);
    public sealed record Target(uint Id, NumVec2 Grid, Vector3 World, TargetKind Kind, string SubMeta, double ValueEx = 0, string Label = "");

    public sealed record Snapshot(
        bool HasEncounter,
        bool Detonated,
        bool IsLogbook,
        NumVec2 DetonatorGrid,
        Vector3 DetonatorWorld,
        int TotalExplosives,
        int RemainingExplosives,
        int RadiusBonusPct,
        int RangeBonusPct,
        float AutoRadiusGrid,
        float AutoRangeGrid,
        IReadOnlyList<Remnant> Remnants,
        IReadOnlyList<Target> Targets,
        IReadOnlyList<Vector3> PlacedExplosives,
        bool CounterVerified = true)
    {
        public static readonly Snapshot None = new(
            false, false, false, NumVec2.Zero, default, 0, 0, 0, 0,
            Poe2.Expedition.BaseRadiusGrid, Poe2.Expedition.BaseRangeGrid,
            Array.Empty<Remnant>(), Array.Empty<Target>(), Array.Empty<Vector3>(), false);
    }

    private static readonly Regex RxRadiusPct = new(@"(\d+)%\s+increased\s+(?:[^\n]*?\s)?Explosive\s+Radius", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxRangePct  = new(@"(\d+)%\s+increased\s+(?:[^\n]*?\s)?Explosive\s+Placement\s+Range", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MemoryReader _reader;
    private nint _lastArea;
    private bool _bonusesRead;
    private int _radiusBonusPct;
    private int _rangeBonusPct;
    private int _maxExplosivesSeen;
    private bool _hasDetonator;
    private NumVec2 _detonatorGrid;
    private Vector3 _detonatorWorld;
    private bool _detonated;
    private nint _hudCounterEl;
    private nint _hudPanelEl;
    private long _nextHudDiscovery;

    private readonly Dictionary<uint, Remnant> _remnants = new();
    private readonly Dictionary<uint, Target> _targets = new();

    public Poe2Expedition(MemoryReader reader) => _reader = reader;

    public void Reset()
    {
        _lastArea = 0;
        _bonusesRead = false;
        _radiusBonusPct = 0;
        _rangeBonusPct = 0;
        _maxExplosivesSeen = 0;
        _hasDetonator = false;
        _detonatorGrid = NumVec2.Zero;
        _detonatorWorld = default;
        _detonated = false;
        _hudCounterEl = 0;
        _hudPanelEl = 0;
        _nextHudDiscovery = 0;
        _remnants.Clear();
        _targets.Clear();
    }

    public static bool IsExpeditionEntity(string meta) =>
        meta.Contains("Expedition", StringComparison.OrdinalIgnoreCase) &&
        (meta.EndsWith("/ExpeditionDetonator", StringComparison.Ordinal) ||
         meta.EndsWith("/ExpeditionRelic", StringComparison.Ordinal) ||
         meta.EndsWith("/ExpeditionMarker", StringComparison.Ordinal) ||
         meta.EndsWith("/ExpeditionExplosive", StringComparison.Ordinal) ||
         meta.Contains("ExpeditionSubareaEntrance", StringComparison.OrdinalIgnoreCase) ||
         meta.Contains("ExpeditionChamber", StringComparison.OrdinalIgnoreCase) ||
         meta.Contains("ExpeditionBossDispenser", StringComparison.OrdinalIgnoreCase) ||
         meta.Contains("Expedition2Encounter", StringComparison.OrdinalIgnoreCase));

    /// <summary>Update Expedition state from the world tick's already-read entity list (cheap: no duplicate
    /// entity walk; caches Animated metadata per marker entity once per area).</summary>
    public Snapshot Read(
        Poe2Live live,
        nint inGameState,
        nint areaInstance,
        string areaCode,
        IReadOnlyList<Poe2Live.EntityDot> entities,
        IReadOnlyList<MonolithInput>? monoliths = null)
    {
        if (areaInstance == 0 || inGameState == 0)
        {
            if (_lastArea != 0) Reset();
            return Snapshot.None;
        }
        if (areaInstance != _lastArea)
        {
            Reset();
            _lastArea = areaInstance;
        }

        var isLogbook = areaCode.StartsWith("ExpeditionLogBook_", StringComparison.OrdinalIgnoreCase);
        var placed = new List<Vector3>(16);
        foreach (var e in entities)
        {
            var meta = e.Metadata;
            if (e.Address == 0 || !float.IsFinite(e.Grid.X) || !float.IsFinite(e.Grid.Y) ||
                !float.IsFinite(e.World.Z) || e.Grid.X < 0 || e.Grid.Y < 0 || !IsExpeditionEntity(meta)) continue;

            if (meta.EndsWith("/ExpeditionDetonator", StringComparison.Ordinal))
            {
                _hasDetonator = true;
                _detonatorGrid = e.Grid;
                _detonatorWorld = e.World;
                if (e.IconComplete) _detonated = true;
                continue;
            }

            if (meta.EndsWith("/ExpeditionExplosive", StringComparison.Ordinal))
            {
                placed.Add(e.World);
                continue;
            }

            if (meta.EndsWith("/ExpeditionRelic", StringComparison.Ordinal))
            {
                if (_remnants.Count >= 512 && !_remnants.ContainsKey(e.Id)) return Snapshot.None;
                if (live.ReadExpeditionRemnantMods(e.Address) is { Count: > 0 } mods)
                {
                    _remnants[e.Id] = new Remnant(e.Id, e.Grid, e.World, mods);
                }
                else if (!_remnants.ContainsKey(e.Id))
                {
                    _remnants[e.Id] = new Remnant(e.Id, e.Grid, e.World, Array.Empty<string>());
                }
                continue;
            }

            if (meta.EndsWith("/ExpeditionMarker", StringComparison.Ordinal))
            {
                if (_targets.ContainsKey(e.Id) || _targets.Count >= 2048) continue;
                var sub = ReadAnimatedMeta(live, e.Address);
                if (sub.Length == 0) continue;
                var kind = ClassifyMarker(sub);
                if (kind is { } k)
                    _targets[e.Id] = new Target(e.Id, e.Grid, e.World, k, sub);
                continue;
            }

            if (meta.Contains("ExpeditionSubareaEntrance", StringComparison.OrdinalIgnoreCase)
                || meta.Contains("ExpeditionChamber", StringComparison.OrdinalIgnoreCase))
            {
                _targets[e.Id] = new Target(e.Id, e.Grid, e.World, TargetKind.Cave, meta);
                continue;
            }

            if (meta.Contains("ExpeditionBossDispenser", StringComparison.OrdinalIgnoreCase))
            {
                _targets[e.Id] = new Target(e.Id, e.Grid, e.World, TargetKind.Boss, meta);
                continue;
            }
        }

        if (!_hasDetonator)
            return Snapshot.None;

        // Read area bonus modifiers (Explosive Radius / Range %) once per area from UiRoot[6].
        if (!_bonusesRead)
        {
            ReadAreaBonuses(inGameState);
            _bonusesRead = true;
        }

        // Read remaining explosives from the Expedition HUD widget (UiRoot[102]).
        var remaining = ReadRemainingExplosives(inGameState);
        if (remaining >= 0)
        {
            var totalNow = remaining + placed.Count;
            if (totalNow > _maxExplosivesSeen) _maxExplosivesSeen = totalNow;
        }

        var total = _maxExplosivesSeen;
        var remDisplay = remaining;
        var autoRadius = Poe2.Expedition.BaseRadiusGrid * (100 + _radiusBonusPct) / 100f;
        var autoRange  = Poe2.Expedition.BaseRangeGrid  * (100 + _rangeBonusPct)  / 100f;

        // Merge priced Runeshape Monoliths (Expedition2Encounter inside Grand Expeditions) as high-value targets.
        IReadOnlyList<Target> allTargets;
        if (monoliths is { Count: > 0 })
        {
            var merged = new List<Target>(_targets.Count + monoliths.Count);
            merged.AddRange(_targets.Values);
            uint mId = 0x7F000000u;
            foreach (var m in monoliths)
            {
                if (m.Collected || m.BestEx <= 0) continue;
                // Match the live entity's world Z if present; else fall back to detonator Z.
                var wz = _detonatorWorld.Z;
                foreach (var e in entities)
                {
                    if (e.Metadata.IndexOf("Expedition2Encounter", StringComparison.OrdinalIgnoreCase) >= 0
                        && NumVec2.DistanceSquared(e.Grid, m.Grid) < 9f)
                    { wz = e.World.Z; break; }
                }
                var world = new Vector3 { X = m.Grid.X * Poe2.WorldToGridRatio, Y = m.Grid.Y * Poe2.WorldToGridRatio, Z = wz };
                merged.Add(new Target(mId++, m.Grid, world, TargetKind.Monolith, "Expedition2Encounter", m.BestEx, m.BestName));
            }
            allTargets = merged;
        }
        else
        {
            allTargets = _targets.Values.ToArray();
        }

        return new Snapshot(
            HasEncounter: _hasDetonator,
            Detonated: _detonated,
            IsLogbook: isLogbook,
            DetonatorGrid: _detonatorGrid,
            DetonatorWorld: _detonatorWorld,
            TotalExplosives: total,
            RemainingExplosives: remDisplay,
            RadiusBonusPct: _radiusBonusPct,
            RangeBonusPct: _rangeBonusPct,
            AutoRadiusGrid: autoRadius,
            AutoRangeGrid: autoRange,
            Remnants: _remnants.Values.ToArray(),
            Targets: allTargets,
            PlacedExplosives: placed,
            CounterVerified: remaining >= 0);
    }

    public static TargetKind? ClassifyMarker(string subMeta)
    {
        if (string.IsNullOrEmpty(subMeta)) return null;
        if (subMeta.Contains("elitemarker", StringComparison.OrdinalIgnoreCase)) return TargetKind.RunicMonster;
        if (subMeta.Contains("monstermarker", StringComparison.OrdinalIgnoreCase)) return TargetKind.NormalMonster;
        if (subMeta.Contains("ChestCurrency", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestCurrency;
        if (subMeta.Contains("ChestMaps", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestMaps;
        if (subMeta.Contains("ChestUniques", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestUniques;
        if (subMeta.Contains("ChestTrinkets", StringComparison.OrdinalIgnoreCase)
            || subMeta.Contains("ChestJewellery", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestJewellery;
        if (subMeta.Contains("ChestLeague", StringComparison.OrdinalIgnoreCase)
            || subMeta.Contains("ChestExpedition", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestLeague;
        if (subMeta.Contains("ChestEssence", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestEssence;
        if (subMeta.Contains("ChestFragments", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestFragments;
        if (subMeta.Contains("ChestArmour", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestArmour;
        if (subMeta.Contains("ChestWeapon", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestWeapon;
        if (subMeta.Contains("chestmarker", StringComparison.OrdinalIgnoreCase)
            || subMeta.Contains("ChestMarkers", StringComparison.OrdinalIgnoreCase)) return TargetKind.ChestOther;
        return null;
    }

    private string ReadAnimatedMeta(Poe2Live live, nint entity)
    {
        var anim = live.ResolveEntityComponent(entity, "Animated");
        if (anim == 0) return "";
        var baseEnt = Ptr(anim + Poe2.Animated.BaseAnimatedEntity);
        if (baseEnt == 0) return "";
        var det = Ptr(baseEnt + Poe2.Entity.EntityDetailsPtr);
        if (det == 0) return "";
        var meta = ReadStdWString(det + Poe2.EntityDetails.Name);
        return meta.StartsWith("Metadata/", StringComparison.OrdinalIgnoreCase) &&
               meta.EndsWith(".ao", StringComparison.OrdinalIgnoreCase) ? meta : "";
    }

    private int ReadRemainingExplosives(nint inGameState)
    {
        // Fast path: cached HUD counter element if still valid and visible.
        if (_hudCounterEl != 0 && Ptr(_hudCounterEl + Poe2.UiElement.Self) == _hudCounterEl &&
            TryCounterFromDetonatorPanel(_hudPanelEl) == _hudCounterEl)
        {
            var s = ReadStdWString(_hudCounterEl + Poe2.UiElement.Text).Trim();
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cachedCount) && cachedCount is >= 0 and <= 99)
                return cachedCount;
        }
        _hudCounterEl = 0;
        _hudPanelEl = 0;
        var now = Environment.TickCount64;
        if (now < _nextHudDiscovery) return -1;
        _nextHudDiscovery = now + 1200;

        var uiRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) return -1;

        // Root and HUD child indices shift dynamically as league UI panels mount (e.g. 102.10.17 vs 103.10.17 vs 103.10.16).
        // Probe preferred HUD child first, then all visible root children, scanning all children of their HUD bar
        // container (index 10 first, then any visible container child) for the validated detonator panel layout.
        if (Children(uiRoot, out var rootFirst, out var rootCount) && rootCount > 0 && rootCount <= 256)
        {
            int preferred = Poe2.Expedition.HudUiChildIndex;
            for (int pass = 0; pass < 2; pass++)
            {
                for (long i = 0; i < rootCount; i++)
                {
                    if (pass == 0 && i != preferred) continue;
                    if (pass == 1 && i == preferred) continue;
                    var hud = Ptr(rootFirst + (nint)(i * 8));
                    if (hud == 0 || !HierarchicallyVisible(hud)) continue;
                    var found = FindCounterInHud(hud);
                    if (found >= 0) return found;
                }
            }
        }

        // Bounded structural fallback inside the two observed HUD containers: locate element with "place explosives" text,
        // then check sibling subtree for the visible integer counter.
        var q = new Queue<(nint el, int d)>();
        foreach (var index in new[] { Poe2.Expedition.HudUiChildIndex, 102 }.Distinct())
        {
            var hud = Child(uiRoot, index);
            if (hud != 0 && HierarchicallyVisible(hud)) q.Enqueue((hud, 0));
        }
        var seen = new HashSet<nint>();
        while (q.Count > 0 && seen.Count < 1500)
        {
            var (el, d) = q.Dequeue();
            if (el == 0 || d > 7 || !seen.Add(el)) continue;
            var txt = ReadStdWString(el + Poe2.UiElement.Text);
            if (txt.Contains("place explosives", StringComparison.OrdinalIgnoreCase))
            {
                var panel = Ptr(Ptr(Ptr(el + Poe2.UiElement.Parent) + Poe2.UiElement.Parent) + Poe2.UiElement.Parent);
                var c = TryCounterFromDetonatorPanel(panel);
                if (c != 0)
                {
                    var s = ReadStdWString(c + Poe2.UiElement.Text).Trim();
                    if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 99)
                    {
                        _hudCounterEl = c;
                        _hudPanelEl = panel;
                        return n;
                    }
                }
            }
            if (Children(el, out var f, out var cn) && cn <= 64)
                for (long i = 0; i < cn; i++) q.Enqueue((Ptr(f + (nint)(i * 8)), d + 1));
        }
        return -1;
    }

    private int FindCounterInHud(nint hud)
    {
        if (!Children(hud, out var gFirst, out var gCount) || gCount <= 0 || gCount > 64) return -1;
        // Check child 10 first (the known HUD bar container), then all other visible container children.
        for (int pass = 0; pass < 2; pass++)
        {
            for (long gi = 0; gi < gCount; gi++)
            {
                if (pass == 0 && gi != 10) continue;
                if (pass == 1 && gi == 10) continue;
                var group = Ptr(gFirst + (nint)(gi * 8));
                if (group == 0 || !HierarchicallyVisible(group)) continue;
                if (!Children(group, out var pFirst, out var pCount) || pCount <= 0 || pCount > 64) continue;
                for (long pi = 0; pi < pCount; pi++)
                {
                    var panel = Ptr(pFirst + (nint)(pi * 8));
                    var counter = TryCounterFromDetonatorPanel(panel);
                    if (counter == 0) continue;
                    var s = ReadStdWString(counter + Poe2.UiElement.Text).Trim();
                    if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 99)
                    {
                        _hudCounterEl = counter;
                        _hudPanelEl = panel;
                        return n;
                    }
                }
            }
        }
        return -1;
    }

    private nint TryCounterFromDetonatorPanel(nint panel)
    {
        if (panel == 0 || Ptr(panel + Poe2.UiElement.Self) != panel) return 0;
        var hint = Child(Child(Child(panel, 1), 0), 0);
        if (hint == 0 || !ReadStdWString(hint + Poe2.UiElement.Text).Contains("place explosives", StringComparison.OrdinalIgnoreCase))
            return 0;
        var c = Child(Child(Child(Child(Child(panel, 1), 1), 0), 0), 0);
        return c != 0 && HierarchicallyVisible(c) ? c : 0;
    }

    private void ReadAreaBonuses(nint inGameState)
    {
        var uiRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) return;
        var mapInfo = Child(uiRoot, Poe2.Expedition.MapInfoUiChildIndex);
        if (mapInfo == 0) return;

        var q = new Queue<nint>();
        q.Enqueue(mapInfo);
        var seen = new HashSet<nint>();
        var seenText = new HashSet<string>(StringComparer.Ordinal);
        int rad = 0, rng = 0;
        while (q.Count > 0 && seen.Count < 800)
        {
            var el = q.Dequeue();
            if (el == 0 || !seen.Add(el)) continue;
            var txt = ReadStdWString(el + Poe2.UiElement.Text);
            if (txt.Length > 10 && txt.Contains("Explosive", StringComparison.OrdinalIgnoreCase) && seenText.Add(txt))
            {
                var mr = RxRadiusPct.Match(txt);
                if (mr.Success && int.TryParse(mr.Groups[1].Value, out var rv)) rad += rv;
                var mg = RxRangePct.Match(txt);
                if (mg.Success && int.TryParse(mg.Groups[1].Value, out var gv)) rng += gv;
            }
            if (Children(el, out var f, out var cn) && cn <= 64)
                for (long i = 0; i < cn; i++) q.Enqueue((Ptr(f + (nint)(i * 8))));
        }
        _radiusBonusPct = Math.Clamp(rad, 0, 500);
        _rangeBonusPct = Math.Clamp(rng, 0, 500);
    }

    // ── low-level helpers ────────────────────────────────────────────────────────────────────────

    private bool HierarchicallyVisible(nint el)
    {
        var cur = el; var guard = 0;
        while (cur != 0 && guard++ < 16)
        {
            if (!_reader.TryReadStruct<uint>(cur + Poe2.UiElement.Flags, out var f) || (f & (1u << Poe2.UiElement.FlagVisibleBit)) == 0)
                return false;
            var par = Ptr(cur + Poe2.UiElement.Parent);
            if (par == cur) break;
            cur = par;
        }
        return true;
    }

    private bool Children(nint el, out nint first, out long n)
    {
        first = Ptr(el + Poe2.UiElement.Children); n = 0;
        if (first == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        var bytes = (long)last - (long)first;
        if (bytes <= 0 || bytes % 8 != 0) return false;
        n = bytes / 8;
        return n is > 0 and <= 4096;
    }

    private nint Child(nint el, int idx)
        => el != 0 && Children(el, out var f, out var n) && idx >= 0 && idx < n ? Ptr(f + (nint)(idx * 8)) : 0;

    private string ReadStdWString(nint addr)
    {
        if (!_reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 512) return "";
        if (len < 8) return _reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(addr);
        return ptr == 0 ? "" : _reader.ReadStringUtf16(ptr, len);
    }

    private static bool IsCanon(nint p) => (ulong)p >= 0x10000 && (ulong)p <= 0x7FFFFFFFFFFF;

    private nint Ptr(nint addr)
        => _reader.TryReadStruct<nint>(addr, out var p) && IsCanon(p) ? p : 0;
}
