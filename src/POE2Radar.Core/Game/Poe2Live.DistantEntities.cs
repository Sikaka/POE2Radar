using System.Diagnostics;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    // A separate, incremental walk keeps dormant objects out of the awake reader's component caches.
    // Published dots contain coordinates only: no address is passed to the render thread.
    private readonly Queue<nint> _distantQueue = new();
    private readonly HashSet<nint> _distantVisited = new();
    private readonly Dictionary<uint, EntityDot> _distantPending = new();
    private Dictionary<uint, EntityDot> _distantSnapshot = new();
    private nint _distantArea;
    private uint _distantAreaHash;
    private nint _distantHead;
    private long _nextDistantScan;
    private bool _distantTrialOnly;
    private const int DistantNodeBudget = 256;

    /// <summary>Add validated sleeping-map entities that aren't present in the authoritative awake list.</summary>
    public void AppendDistantEntities(List<EntityDot> awake, nint area, uint areaHash, TerrainData? terrain, bool enabled, bool trialOnly = false)
    {
        if (!enabled && _distantArea == 0) return;
        if (!enabled || area == 0 || area != _distantArea || areaHash != _distantAreaHash || trialOnly != _distantTrialOnly)
        {
            _distantTrialOnly = trialOnly;
            _distantArea = enabled ? area : 0;
            _distantAreaHash = enabled ? areaHash : 0;
            ResetDistantScan();
            _distantSnapshot.Clear();
            _nextDistantScan = 0;
        }
        if (!enabled || terrain is null) return;

        var now = Environment.TickCount64;
        var map = area + AwakeOffset + (Poe2.AreaInstance.SleepingEntities - Poe2.AreaInstance.AwakeEntities);
        var head = Ptr(map);
        if (head == 0 || head == Ptr(area + AwakeOffset) ||
            !_reader.TryReadStruct<int>(map + 8, out var size) || size is < 1 or > 100000 ||
            !_reader.TryReadStruct<byte>(head + Poe2.StdMapNode.IsNil, out var sentinel) || sentinel != 1)
        {
            ResetDistantScan();
            _distantSnapshot.Clear();
            return;
        }
        if (_distantHead != 0 && _distantHead != head)
        {
            ResetDistantScan();
            _distantSnapshot.Clear();
            _nextDistantScan = 0;
        }
        if (_distantQueue.Count == 0 && now >= _nextDistantScan)
        {
            ResetDistantScan();
            _distantHead = head;
            _distantQueue.Enqueue(Ptr(head + Poe2.StdMapNode.Parent));
        }

        var started = Stopwatch.GetTimestamp();
        Span<byte> row = stackalloc byte[0x30];
        for (var i = 0; i < DistantNodeBudget && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 2 &&
            _distantQueue.TryDequeue(out var node); i++)
        {
            if (node < 0x10000 || node >= 0x7FFFFFFFFFFF || node == head || !_distantVisited.Add(node)) continue;
            if (_distantVisited.Count > 100000)
            {
                ResetDistantScan();
                _distantSnapshot.Clear();
                _nextDistantScan = now + 1000;
                return;
            }
            if (_reader.TryReadBytes(node, row) != row.Length || row[Poe2.StdMapNode.IsNil] != 0) continue;
            _distantQueue.Enqueue((nint)BitConverter.ToInt64(row[Poe2.StdMapNode.Left..]));
            _distantQueue.Enqueue((nint)BitConverter.ToInt64(row[Poe2.StdMapNode.Right..]));
            var id = BitConverter.ToUInt32(row[Poe2.StdMapNode.KeyId..]);
            var entity = (nint)BitConverter.ToInt64(row[Poe2.StdMapNode.ValueEntityPtr..]);
            if (id == 0 || id >= Poe2.EntityList.VisualIdThreshold || entity < 0x10000 || entity >= 0x7FFFFFFFFFFF ||
                !_reader.TryReadStruct<uint>(entity + Poe2.Entity.Id, out var liveId) || liveId != id) continue;
            if (ReadDistantDot(id, entity, terrain, AreaCode(area), trialOnly) is { } dot) _distantPending[id] = dot;
        }

        if (_distantHead != 0 && _distantQueue.Count == 0)
        {
            _distantSnapshot = new(_distantPending);
            ResetDistantScan();
            _nextDistantScan = now + 500;
        }

        var awakeIds = awake.Select(e => e.Id).ToHashSet();
        foreach (var id in awakeIds)
        {
            _distantSnapshot.Remove(id);
            _distantPending.Remove(id);
        }
        foreach (var (id, dot) in _distantSnapshot)
            awake.Add(dot);
    }

    private void ResetDistantScan()
    {
        _distantHead = 0;
        _distantQueue.Clear();
        _distantVisited.Clear();
        _distantPending.Clear();
    }

    private EntityDot? ReadDistantDot(uint id, nint entity, TerrainData terrain, string areaCode, bool trialOnly)
    {
        var meta = ReadMetadata(entity);
        if (!meta.StartsWith("Metadata/", StringComparison.Ordinal)) return null;
        var trial = SekhemasAdvisor.IsTrial(areaCode) && SekhemasAdvisor.Classify(meta) != null;
        if (trialOnly && !trial) return null;
        var abyss = meta.EndsWith("/Abyss/AbyssCrack", StringComparison.Ordinal) ||
            meta.EndsWith("/Abyss/AbyssFinalNodeBase", StringComparison.Ordinal) ||
            meta.EndsWith("/Abyss/AbyssSubAreaTransition", StringComparison.Ordinal) ||
            meta.Contains("AbyssJumpInteractable", StringComparison.Ordinal);
        var category = CategoryForMetadata(meta);
        if (!trial && !abyss && category is not (EntityCategory.Monster or EntityCategory.Chest) &&
            CampaignPoiCatalog.MatchEntity(areaCode, meta) == null) return null;

        var render = ResolveComponent(entity, "Render");
        if (render == 0 || !_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out var world)) return null;
        var grid = new NumVec2(world.X / Poe2.WorldToGridRatio, world.Y / Poe2.WorldToGridRatio);
        if (!float.IsFinite(grid.X) || !float.IsFinite(grid.Y) || !float.IsFinite(world.Z) ||
            grid.X < 0 || grid.Y < 0 || grid.X >= terrain.Width || grid.Y >= terrain.Height) return null;

        var rarity = category is EntityCategory.Monster or EntityCategory.Chest ? Rarity.Normal : Rarity.NonMonster;
        var hp = default(VitalStruct);
        var opened = false;
        if (category == EntityCategory.Monster)
        {
            var life = ResolveComponent(entity, "Life");
            if (life == 0 || !_reader.TryReadStruct<VitalStruct>(life + _healthOff, out hp) ||
                !hp.LooksValidAtKnownOffset())
            {
                // Trial hazards (including escape crystals) can use monster metadata without a Life component.
                if (!trial) return null;
                category = EntityCategory.Other;
                rarity = Rarity.NonMonster;
                hp = default;
            }
            else if (hp.Current <= 0) return null;
        }
        if (category == EntityCategory.Chest)
        {
            var chest = ResolveComponent(entity, "Chest");
            if (chest == 0 || !_reader.TryReadStruct<byte>(chest + Poe2.ChestComponent.OpenState, out var state)) return null;
            opened = state != 0;
        }
        if (category is EntityCategory.Monster or EntityCategory.Chest)
        {
            var omp = ResolveComponent(entity, "ObjectMagicProperties");
            if (omp != 0 && _reader.TryReadStruct<int>(omp + Poe2.ObjectMagicProperties.Rarity, out var r) && r is >= 0 and <= 3)
                rarity = (Rarity)r;
        }
        var icon = ResolveComponent(entity, "MinimapIcon");
        var complete = icon != 0 && _reader.TryReadStruct<int>(icon + Poe2.MinimapIcon.CompletedState, out var value) && value != 0;
        if (!complete && trial) complete = TrialObjectiveUsed(entity, meta);
        var positioned = ResolveComponent(entity, "Positioned");
        byte reaction = 0;
        if (positioned != 0) _reader.TryReadStruct<byte>(positioned + Poe2.Positioned.Reaction, out reaction);
        return new EntityDot(id, 0, grid, world, category, meta, hp.Current, hp.Max, icon != 0,
            reaction, rarity, opened, complete, MinimapIconId: ReadCampaignIconId(icon));
    }
}
