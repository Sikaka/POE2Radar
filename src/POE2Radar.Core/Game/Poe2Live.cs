using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>
/// Live PoE2 game-state reader for the radar overlay. Resolves the top-level chain each tick
/// (GameState → InGameState → AreaInstance) and exposes the player position, the entity list,
/// the walkable terrain grid, and the large-map UI state — all via offsets validated live and
/// recorded in <see cref="Poe2"/> / resources/community-offsets.md.
///
/// <para>Construct once with the AOB-resolved GameState pointer slot (see Bootstrap). Call
/// <see cref="TryResolve"/> at the start of each tick; everything else takes the resolved
/// AreaInstance / InGameState.</para>
/// </summary>
public sealed partial class Poe2Live
{
    private readonly MemoryReader _reader;
    private readonly nint _gameStateSlot;

    // Per-entity frozen data, keyed by entity object address (stable within an area).
    private readonly Dictionary<nint, nint> _renderAddr = new();   // entity → Render component
    private readonly Dictionary<nint, nint> _lifeAddr = new();     // entity → Life component (0 = none)
    private readonly Dictionary<nint, long> _lifeRetryAt = new(); // transient component misses
    private readonly Dictionary<nint, nint> _posAddr = new();      // entity → Positioned component (0 = none)
    private readonly Dictionary<nint, nint> _ompAddr = new();      // entity → ObjectMagicProperties (0 = none)
    private readonly Dictionary<nint, nint> _chestAddr = new();    // entity → Chest component (0 = none)
    private readonly Dictionary<nint, nint> _shrineAddr = new();   // entity → Shrine component (0 = none)
    private readonly Dictionary<nint, EntityCategory> _category = new();
    private readonly Dictionary<nint, string> _meta = new();
    private readonly Dictionary<nint, nint> _iconAddr = new();     // entity → MinimapIcon component (0 = none); game POI
    private readonly Dictionary<nint, Rarity> _rarity = new();     // entity → rarity (static per spawn; cached)
    private readonly Dictionary<nint, string[]> _mods = new();     // entity → affix mod ids (static per spawn; cached; empty = no mods)
    private readonly Dictionary<nint, (Rarity rarity, string? art, bool identified, string? name)> _itemIdent = new(); // WorldItem entity → dropped-item identity (static; cached)
    private readonly Dictionary<nint, ItemAffixes> _itemAffix = new(); // WorldItem entity → magic/rare base, item level + explicit mods (static; cached)
    private readonly Dictionary<nint, uint> _idAt = new();         // entity address → last-seen std::map key id (recycle guard)
    // Bounds the number of NEW (uncached) monster mod reads per Entities() pass so walking into a large
    // pack can't stall the world tick. Cached monsters cost nothing; new ones fill over a few ticks.
    private int _modReadBudget;
    private const int ModReadBudgetPerPass = 16;
    private readonly byte[] _modVecBuf = new byte[24]; // one StdVector (First/Last/End)
    // Same budgeting for the (cheap, read-once) dropped-item identity reads.
    private int _itemReadBudget;
    private const int ItemReadBudgetPerPass = 12;
    private nint _entCacheKey;   // AreaInstance address the entity caches were built for

    // Reused across Entities() calls (tick thread only) to avoid per-tick allocations. The std::map
    // walk reads each 48-byte node in ONE ReadProcessMemory (fields are contiguous), not 5 syscalls.
    private readonly Queue<nint> _entQueue = new();
    private readonly HashSet<nint> _entVisited = new();
    private readonly byte[] _nodeBuf = new byte[0x30];
    // Reused camera-matrix buffers (read every render frame).
    private readonly byte[] _camBytes = new byte[64];
    private readonly float[] _camMatrix = new float[16];

    public Poe2Live(MemoryReader reader, nint gameStateSlot)
    {
        _reader = reader;
        _gameStateSlot = gameStateSlot;
    }

    public enum EntityCategory { Player, Monster, Npc, Chest, Transition, Object, Other }

    /// <summary>Monster rarity from ObjectMagicProperties.Rarity. NonMonster = not applicable.</summary>
    public enum Rarity { Normal = 0, Magic = 1, Rare = 2, Unique = 3, NonMonster = -1 }

    public readonly record struct EntityDot(
        uint Id, nint Address, System.Numerics.Vector2 Grid, Vector3 World, EntityCategory Category, string Metadata,
        int HpCur, int HpMax, bool Poi, byte Reaction, Rarity Rarity, bool Opened, bool IconComplete = false,
        IReadOnlyList<string>? Mods = null, string? ItemArt = null, bool ItemIdentified = true, string? ItemName = null,
        string? ItemBase = null, IReadOnlyList<ItemModRoll>? ItemMods = null, int ItemLevel = 0)
    {
        // ItemLevel (positional): a magic/rare drop's item level (Mods +0x240), 0 when unread.
        // ItemBase / ItemMods (positional): for a magic/rare drop, the inner item's base metadata path
        // ("Metadata/Items/Armours/Boots/FourBootsDex3") and, once identified, its explicit mods with rolled
        // values. The input to the "worth picking up" rare scorer. Null otherwise.
        // ItemName (positional): a dropped item's rendered BASE-TYPE display name (Base +0x10 → +0x30),
        // e.g. "Greater Orb of Augmentation". The price key for NON-uniques (currency/runes/essences),
        // where one .dds art is shared across tiers so art can't disambiguate. Null for non-items / unread.
        // ItemIdentified (positional): for a dropped unique, whether the game has identified it (Mods+0x90).
        // Drives the loot overlay's unique rule — unID → reveal the resolved name; ID → value only. Defaults
        // true so non-item / non-unique entities are never treated as "unidentified".
        /// <summary>The monster's affix mod ids (auras/buffs), never null. Empty for non-monsters,
        /// unrolled monsters, or before the budgeted mod read has filled this entity in.</summary>
        public IReadOnlyList<string> ModList => Mods ?? Array.Empty<string>();
        // ItemArt (positional): for a dropped-item (WorldItem) entity, the basename of its 2D art (.dds),
        // e.g. "Earthbound" — the price-lookup key (matches poe2scout IconUrl basename). Null for non-items
        // / not-yet-read. When set, Rarity carries the dropped item's rarity (Unique=3) for gating.

        /// <summary>Monsters are "alive" only with positive HP; non-life entities are always shown.</summary>
        public bool IsAlive => HpMax <= 0 || HpCur > 0;
        public bool HasLife => HpMax > 0;
        /// <summary>GameHelper2 rule: friendly when (Reaction &amp; 0x7F) == 1.</summary>
        public bool IsFriendly => (Reaction & 0x7F) == 1;
        public float HpFraction => HpMax > 0 ? Math.Clamp((float)HpCur / HpMax, 0f, 1f) : 1f;
    }

    public readonly record struct MapUi(bool IsVisible, float ShiftX, float ShiftY, float Zoom);

    /// <summary>A static tile-based landmark: a notable terrain feature and its grid centroid.
    /// <paramref name="CuratedName"/> is an optional curated friendly label (null when none matches);
    /// <paramref name="Name"/> is the derived-from-path fallback.</summary>
    public readonly record struct Landmark(string Name, string Path, System.Numerics.Vector2 Center, int TileCount,
        string? CuratedName = null, bool Community = false, int CatalogEntryIndex = -1, bool CatalogAlternative = false,
        bool UserDefined = false, System.Numerics.Vector2? StableCenter = null)
    {
        /// <summary>Stable per-CLUSTER identity for nav selection. A tile path can now yield several
        /// landmarks (one per spatial cluster — e.g. each stair-up section of a multi-level dungeon),
        /// so the path alone is ambiguous; qualify it with the integer centroid, which is stable per
        /// area (tiles are static terrain).</summary>
        public string Key => $"{Path}@{(int)(StableCenter ?? Center).X},{(int)(StableCenter ?? Center).Y}";
    }

    public sealed record TerrainData(byte[] Walkable, int Width, int Height);

    /// <summary>Resolve the in-game chain. Returns false during loading / character select.</summary>
    public bool TryResolve(out nint inGameState, out nint areaInstance, out nint localPlayer)
    {
        inGameState = areaInstance = localPlayer = 0;
        var gameState = Ptr(_gameStateSlot);
        if (gameState == 0) return false;

        // InGameState = first element of the CurrentStatePtr StdVector; fall back to States[].
        var candidates = new List<nint>(Poe2.GameState.StateSlotCount + 1);
        var vecFirst = Ptr(gameState + Poe2.GameState.CurrentStatePtr);
        if (vecFirst != 0) candidates.Add(Ptr(vecFirst));
        for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
            candidates.Add(Ptr(gameState + Poe2.GameState.States + (nint)(i * Poe2.GameState.StateSlotStride)));

        foreach (var igs in candidates)
        {
            if (igs == 0) continue;
            var ai = Ptr(igs + Poe2.InGameState.AreaInstanceData);
            if (ai == 0) continue;
            var lp = ResolveLocalPlayer(ai);
            if (lp == 0) continue;
            inGameState = igs; areaInstance = ai; localPlayer = lp;
            return true;
        }
        return false;
    }

    private nint ResolveLocalPlayer(nint area)
    {
        if (!_reader.TryReadStruct<StdVector>(area + Poe2.AreaInstance.LocalPlayers, out var players) ||
            players.First == 0 || players.End < players.Last)
            return 0;
        var bytes = (long)players.Last - (long)players.First;
        if (bytes is < 8 or > 32 || bytes % 8 != 0) return 0;
        for (var address = players.First; address < players.Last; address += 8)
        {
            var player = Ptr(address);
            if (player != 0 && ReadMetadata(player).StartsWith("Metadata/Characters/", StringComparison.Ordinal))
                return player;
        }
        return 0;
    }

    /// <summary>
    /// Session-local area identity for snapshot and route state. The API retains its areaHash field
    /// name while the 1.0 server-side hash is being qualified.
    /// </summary>
    public uint AreaHash(nint areaInstance)
    {
        return _reader.TryReadStruct<ulong>(areaInstance + Poe2.AreaInstance.InstanceSequence, out var sequence)
            ? unchecked((uint)sequence + 1)
            : 0;
    }

    /// <summary>Monster/area level (validated live: 27, 32).</summary>
    public int AreaLevel(nint areaInstance)
    {
        _reader.TryReadStruct<byte>(areaInstance + Poe2.AreaInstance.CurrentAreaLevel, out var l);
        return l;
    }

    private string _areaCode = ""; private nint _areaCodeFor = -1;

    /// <summary>Area code identifier (e.g. "G1_town"). Cached per area.</summary>
    public string AreaCode(nint areaInstance)
    {
        if (areaInstance == _areaCodeFor) return _areaCode;
        _areaCodeFor = areaInstance;
        var info = Ptr(areaInstance + Poe2.AreaInstance.AreaInfoPtr);
        var s = Ptr(info + Poe2.AreaInfo.Code);
        _areaCode = s == 0 ? "" : _reader.ReadStringUtf16(s, 64);
        return _areaCode;
    }

    private string _areaName = ""; private nint _areaNameFor = -1;

    /// <summary>Area display name (e.g. "Glacial Tarn"). Cached per area.</summary>
    public string AreaName(nint areaInstance)
    {
        if (areaInstance == _areaNameFor) return _areaName;
        _areaNameFor = areaInstance;
        var info = Ptr(areaInstance + Poe2.AreaInstance.AreaInfoPtr);
        var s = Ptr(info + Poe2.AreaInfo.Name);
        _areaName = s == 0 ? "" : _reader.ReadStringUtf16(s, 64);
        return _areaName;
    }

    private string _league = ""; private nint _leagueFor = -1;

    /// <summary>Current league name from ServerData, cached after a successful read in each area.</summary>
    public string LeagueName(nint areaInstance)
    {
        if (areaInstance == _leagueFor) return _league;
        var serverData = Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr);
        _league = serverData == 0 ? "" : ReadStdWString(serverData + Poe2.ServerData.League);
        if (_league.Length != 0) _leagueFor = areaInstance;
        return _league;
    }

    private nint _plPlayer, _plPlayerFor;
    private nint PlayerComp(nint localPlayer)
    {
        if (localPlayer != _plPlayerFor) { _plPlayerFor = localPlayer; _plPlayer = ResolveComponent(localPlayer, "Player"); }
        return _plPlayer;
    }

    /// <summary>Local character name (validated via StdWString @ Player+0x1B0).</summary>
    public string PlayerName(nint localPlayer)
    {
        var c = PlayerComp(localPlayer);
        return c == 0 ? "" : ReadStdWString(c + Poe2.PlayerComponent.Name);
    }

    /// <summary>Local character level (byte @ Player+0x204).</summary>
    public int PlayerLevel(nint localPlayer)
    {
        var c = PlayerComp(localPlayer);
        return c != 0 && _reader.TryReadStruct<byte>(c + Poe2.PlayerComponent.Level, out var b) ? b : 0;
    }

    /// <summary>Drops the per-entity component caches when the area instance changes. A cached component
    /// address from the previous area can still be readable, so reads through it return a frozen position.
    /// <see cref="Entities"/> calls this itself; an instance that reads the player without walking the
    /// entity list (the overlay's render thread) must call it once per frame.</summary>
    public void SyncEntityCaches(nint areaInstance)
    {
        if (areaInstance == _entCacheKey) return;
        _renderAddr.Clear(); _lifeAddr.Clear(); _lifeRetryAt.Clear(); _posAddr.Clear(); _ompAddr.Clear(); _chestAddr.Clear(); _shrineAddr.Clear();
        _category.Clear(); _meta.Clear(); _iconAddr.Clear(); _rarity.Clear(); _mods.Clear(); _itemIdent.Clear(); _itemAffix.Clear(); _idAt.Clear(); _abysses.Clear();
        _entCacheKey = areaInstance;
    }

    /// <summary>Player grid position (from the Render component's world position ÷ grid ratio).</summary>
    public System.Numerics.Vector2? PlayerGrid(nint localPlayer) => EntityGrid(localPlayer);

    /// <summary>Player world position (the Render component's CurrentWorldPosition, incl. Z). RENDER-RATE
    /// safe — resolves + caches the player's Render component on demand (same path as <see cref="PlayerGrid"/>),
    /// so the render thread can anchor the guidance line at the player's live feet without the local player
    /// needing to be in the (world-rate) entity list.</summary>
    public Vector3? PlayerWorld(nint localPlayer) => EntityWorld(localPlayer);

    public readonly record struct Vitals(int HpCur, int HpUnreserved, int ManaCur, int ManaUnreserved,
        int EsCur, int EsUnreserved)
    {
        public float HpPct   => HpUnreserved   > 0 ? 100f * HpCur   / HpUnreserved   : 100f;
        public float ManaPct => ManaUnreserved > 0 ? 100f * ManaCur / ManaUnreserved : 100f;
        // ES% is 100 when there is no ES pool (Max 0, or the offset couldn't be confirmed) so an
        // "ES" / "Either" flask trigger never fires on a build that has no shield to restore.
        public float EsPct   => EsUnreserved   > 0 ? 100f * EsCur   / EsUnreserved   : 100f;
        public bool  HasEs   => EsUnreserved > 0;
    }

    private nint _plLife, _plLifeFor;

    // Self-healing vital offsets. Components are resolved by NAME (robust across patches), but the
    // VitalStruct offsets WITHIN the Life component slide between patches (e.g. 2026-06-04: Health
    // 0x1A8→0x1B0, Mana 0x1F8→0x208, ES 0x230→0x248 — each by a different small amount). We validate
    // each configured offset against a live Life component once; if it doesn't read a valid pool we
    // re-anchor it (see ResolveVitalOffset) so a minor layout shift degrades gracefully (auto-flask +
    // HP bars keep working) instead of silently reading 0. The same offsets back the monster HP reads
    // (identical component layout). Logged loudly so the table still gets updated.
    //
    // Health and ES BOTH self-heal; Mana is best-effort (kept for the mana flask but never gated on).
    // _esOffKnown gates the ES read: if ES can't be confirmed near its offset we suppress the read
    // entirely (→ ES% reads 100 → the ES/Either trigger never fires) rather than risk reading a decoy
    // and misfiring the flask.
    private int _healthOff = Poe2.Life.Health, _manaOff = Poe2.Life.Mana, _esOff = Poe2.Life.EnergyShield;
    private bool _esOffKnown = true;
    private bool _vitalOffsetsResolved;

    // Stricter than VitalStruct.LooksValid: ReservedFraction is reservation in basis-points, so a real
    // pool keeps it in [0, 10000]. The Life component is littered with decoy structs that pass the
    // loose check but carry out-of-range/garbage ReservedFraction — this filters most of them out.
    private static bool LooksLikeRealPool(in VitalStruct v)
        => v.LooksValid() && v.ReservedFraction >= 0 && v.ReservedFraction <= 10000;

    // Resolve one pool's offset within the Life component, healing small drift. Returns the configured
    // offset if it still reads a valid pool (the normal case); otherwise searches a TIGHT window
    // anchored on the configured offset and returns the valid pool nearest to it, or -1 if none. The
    // window is deliberately narrow so the distant decoy VitalStructs (verified live to sit well away
    // from each real pool) stay out of reach — we heal a slide, we don't hunt blindly.
    private int ResolveVitalOffset(nint lifeComp, int configured, bool allowEmpty = false)
    {
        // The known slot can temporarily have Current > Max after a maximum-life modifier.
        // Keep strict validation for candidate offsets so an adjacent decoy cannot win the scan.
        if (_reader.TryReadStruct<VitalStruct>(lifeComp + configured, out var v)
            && (v.LooksValidAtKnownOffset() || (allowEmpty && v.IsEmpty)))
            return configured;
        int best = -1, bestDist = int.MaxValue;
        for (var off = Math.Max(0x80, configured - 0x18); off <= configured + 0x30; off += 4)
        {
            if (_reader.TryReadStruct<VitalStruct>(lifeComp + off, out var c) && LooksLikeRealPool(c))
            {
                var d = Math.Abs(off - configured);
                if (d < bestDist) { bestDist = d; best = off; }
            }
        }
        return best;
    }

    private void EnsureVitalOffsets(nint lifeComp)
    {
        if (_vitalOffsetsResolved || lifeComp == 0) return;

        // Health is safety-critical and reliably the FIRST valid pool, so it gets an extra fallback:
        // if it won't anchor near its configured offset, take the first valid pool in the component.
        var health = ResolveVitalOffset(lifeComp, Poe2.Life.Health);
        if (health < 0)
        {
            for (var off = 0x80; off <= 0x400; off += 4)
                if (_reader.TryReadStruct<VitalStruct>(lifeComp + off, out var v) && LooksLikeRealPool(v)) { health = off; break; }
            if (health < 0) return; // not in-game yet / unreadable — retry next call (don't latch)
        }

        _vitalOffsetsResolved = true;
        _healthOff = health;
        if (_healthOff != Poe2.Life.Health)
            Console.WriteLine($"Poe2Live: Life Health offset appears to have drifted — auto-relocated " +
                $"0x{Poe2.Life.Health:X}->0x{_healthOff:X} (life flask + HP bars keep working). Update " +
                $"Poe2.Life + re-validate (Research --vitals).");

        // A character without ES has a zero pool at the configured offset. A nearby positive
        // value is not evidence of drift in that case.
        var es = ResolveVitalOffset(lifeComp, Poe2.Life.EnergyShield, allowEmpty: true);
        _esOffKnown = es >= 0;
        if (es >= 0)
        {
            _esOff = es;
            if (_esOff != Poe2.Life.EnergyShield)
                Console.WriteLine($"Poe2Live: Life EnergyShield offset appears to have drifted — auto-relocated " +
                    $"0x{Poe2.Life.EnergyShield:X}->0x{_esOff:X} (ES flask keeps working). Update Poe2.Life + re-validate (Research --vitals).");
        }
        else
        {
            Console.WriteLine($"Poe2Live: Life EnergyShield offset (0x{Poe2.Life.EnergyShield:X}) couldn't be confirmed — " +
                "ES flask trigger suppressed (reads as full) until the table is updated (Research --vitals).");
        }

        // Mana: best-effort relocation only. The mana flask is never gated on a confident read — if it
        // drifts past the window it keeps the configured offset (reads 0 → mana% 100 → no misfire).
        var mana = ResolveVitalOffset(lifeComp, Poe2.Life.Mana);
        if (mana >= 0) _manaOff = mana;
    }

    /// <summary>
    /// Local player HP/mana as current vs. *unreserved* max (auras reserve part of the pool, so
    /// raw Max would understate the real % full). Drives the auto-flask thresholds. Returns null
    /// when the Life component / vitals can't be read plausibly (Max &lt;= 0) — the caller MUST treat
    /// that as "unknown" and NOT fire flasks, rather than assuming full/empty.
    /// </summary>
    public Vitals? PlayerVitals(nint localPlayer)
    {
        if (localPlayer != _plLifeFor) { _plLifeFor = localPlayer; _plLife = ResolveComponent(localPlayer, "Life"); }
        if (_plLife == 0) return null;
        EnsureVitalOffsets(_plLife);
        if (!_reader.TryReadStruct<VitalStruct>(_plLife + _healthOff, out var hp) || hp.Max <= 0) return null;
        _reader.TryReadStruct<VitalStruct>(_plLife + _manaOff, out var mana);
        VitalStruct es = default; // suppressed (stays 0 → ES% 100) when the offset isn't confirmed
        if (_esOffKnown) _reader.TryReadStruct<VitalStruct>(_plLife + _esOff, out es);
        return new Vitals(hp.Current, Unreserved(hp), mana.Current, Unreserved(mana), es.Current, Unreserved(es));
    }

    private static int Unreserved(VitalStruct v)
    {
        var reserved = (int)Math.Ceiling(v.ReservedFraction / 10000f * v.Max) + v.ReservedFlat;
        return Math.Max(0, v.Max - reserved);
    }

    /// <summary>
    /// Walk the awake-entity std::map and project each to a grid dot with a category. Visuals /
    /// decorations (id ≥ 0x40000000) are skipped. Render addresses + categories are cached per
    /// entity for the area's lifetime; the per-tick cost is then ~1 pointer read per entity.
    /// </summary>
    public List<EntityDot> Entities(nint areaInstance, nint localPlayer = 0)
    {
        SyncEntityCaches(areaInstance);

        var dots = new List<EntityDot>(256);
        var map = areaInstance + ResolveAwakeOffset(areaInstance, localPlayer);
        var head = Ptr(map);
        _reader.TryReadStruct<int>(map + 8, out var size);
        if (head == 0 || size <= 0 || size > 100000) return dots;

        var root = Ptr(head + Poe2.StdMapNode.Parent);
        _entQueue.Clear(); _entQueue.Enqueue(root);
        _entVisited.Clear();
        _modReadBudget = ModReadBudgetPerPass;
        _itemReadBudget = ItemReadBudgetPerPass;
        _awakeIds.Clear();
        while (_entQueue.Count > 0 && _entVisited.Count < 200000)
        {
            var node = _entQueue.Dequeue();
            if (node == 0 || node == head || !_entVisited.Add(node)) continue;

            // One read for the whole node — Left/Right/IsNil/KeyId/ValueEntityPtr are contiguous in
            // 48 bytes, so this replaces 5 separate ReadProcessMemory syscalls per node with one.
            if (_reader.TryReadBytes(node, _nodeBuf) < _nodeBuf.Length) continue;
            if (_nodeBuf[Poe2.StdMapNode.IsNil] != 0) continue; // sentinel/nil — don't traverse its children

            var id = BitConverter.ToUInt32(_nodeBuf, Poe2.StdMapNode.KeyId);
            var entity = (nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.ValueEntityPtr);
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Left));
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Right));

            if (entity == 0 || id >= Poe2.EntityList.VisualIdThreshold) continue;

            // Recycle guard: entity object addresses are reused within an area as things die/spawn.
            // The std::map key id is the stable per-entity identity (monotonic, never reused in an
            // area), so if THIS address now carries a different id than we cached it under, the prior
            // occupant is gone — evict its frozen component addresses/category/rarity/icon so we don't
            // read a freed/reused Life or Render (stale HP bars over corpses, POIs flickering at stale
            // positions). Re-resolves fresh below.
            if (_idAt.TryGetValue(entity, out var prevId) && prevId != id) EvictEntity(entity);
            _idAt[entity] = id;
            _awakeIds.Add(id);

            if (BuildDot(id, entity) is { } dot) dots.Add(dot);
        }

        // Far monsters: the game moves entities outside the player's activity bubble (~150 grid) into a
        // second "sleeping" std::map, so the awake walk alone only shows packs once you're on top of them.
        ScanSleeping(areaInstance);
        foreach (var (id, entity) in _sleepShown)
        {
            if (_awakeIds.Contains(id)) continue; // woke up — already drawn from the awake map
            // Freed or recycled since the last scan? Its id field no longer matches.
            if (!_reader.TryReadStruct<uint>(entity + Poe2.Entity.Id, out var liveId) || liveId != id) continue;
            if (BuildDot(id, entity) is { } dot) dots.Add(dot);
        }
        RememberAbysses(dots);
        return dots;
    }

    /// <summary>One segment of an abyss crack. The game marks its icon complete once you've walked it open.</summary>
    public static bool IsAbyssCrack(string meta) => meta.EndsWith("/Abyss/AbyssCrack", StringComparison.Ordinal);
    /// <summary>An abyss pit (where a crack ends). The game marks its icon complete when the pit closes.</summary>
    public static bool IsAbyssPit(string meta) => meta.EndsWith("/Abyss/AbyssFinalNodeBase", StringComparison.Ordinal);

    /// <summary>The way down to the Abyssal Depths. It opens on top of the last pit, whose own icon then never completes.</summary>
    public static bool IsAbyssEntrance(string meta) => meta.EndsWith("/Abyss/AbyssSubAreaTransition", StringComparison.Ordinal);
    private static bool IsAbyssMarker(string meta) => IsAbyssCrack(meta) || IsAbyssPit(meta) || IsAbyssEntrance(meta);

    private readonly Dictionary<uint, EntityDot> _abysses = new();

    /// <summary>Keep every abyss crack/pit/entrance seen this area on the list. The client drops them ~280 grid away,
    /// and re-creates them with the completed flag cleared for a moment when you come back, so both the
    /// position and "completed" are remembered here until the area changes.</summary>
    private void RememberAbysses(List<EntityDot> dots)
    {
        _abyssPresent.Clear();
        for (var i = 0; i < dots.Count; i++)
        {
            var d = dots[i];
            if (!IsAbyssMarker(d.Metadata)) continue;
            if (!d.IconComplete && _abysses.TryGetValue(d.Id, out var prev) && prev.IconComplete)
                dots[i] = d = d with { IconComplete = true };
            _abysses[d.Id] = d with { Address = 0 }; // the entity may be freed later — never read through it
            _abyssPresent.Add(d.Id);
        }
        foreach (var (id, d) in _abysses)
            if (!_abyssPresent.Contains(id)) dots.Add(d);

        foreach (var entrance in _abysses.Values)
        {
            if (!IsAbyssEntrance(entrance.Metadata)) continue;
            for (var i = 0; i < dots.Count; i++)
                if (IsAbyssPit(dots[i].Metadata) && System.Numerics.Vector2.DistanceSquared(dots[i].Grid, entrance.Grid) < 25f)
                    dots[i] = dots[i] with { IconComplete = true };
        }
    }

    private readonly HashSet<uint> _abyssPresent = new();

    private readonly HashSet<uint> _awakeIds = new();
    private readonly List<(uint id, nint entity)> _sleepShown = new();
    private nint _sleepScanArea;
    private long _sleepScanAt;
    private const int SleepScanIntervalMs = 500;
    // The sleeping map is mostly doodads (~10k+ per map); categorizing each costs a metadata read once.
    // Bound new categorizations per scan so entering a zone doesn't stall the world tick.
    private const int SleepCategorizeBudget = 1500;

    /// <summary>Refresh the list of monsters and abyss markers in the sleeping entity map (every <see cref="SleepScanIntervalMs"/>,
    /// sooner while the first-time categorization is still catching up).</summary>
    private void ScanSleeping(nint areaInstance)
    {
        var now = Environment.TickCount64;
        if (areaInstance == _sleepScanArea && now < _sleepScanAt) return;
        _sleepScanArea = areaInstance;
        _sleepScanAt = now + SleepScanIntervalMs;
        _sleepShown.Clear();

        var map = areaInstance + AwakeOffset + (Poe2.AreaInstance.SleepingEntities - Poe2.AreaInstance.AwakeEntities);
        var head = Ptr(map);
        _reader.TryReadStruct<int>(map + 8, out var size);
        if (head == 0 || size <= 0 || size > 100000) return;

        var budget = SleepCategorizeBudget;
        _entQueue.Clear(); _entQueue.Enqueue(Ptr(head + Poe2.StdMapNode.Parent));
        _entVisited.Clear();
        while (_entQueue.Count > 0 && _entVisited.Count < 200000)
        {
            var node = _entQueue.Dequeue();
            if (node == 0 || node == head || !_entVisited.Add(node)) continue;
            if (_reader.TryReadBytes(node, _nodeBuf) < _nodeBuf.Length) continue;
            if (_nodeBuf[Poe2.StdMapNode.IsNil] != 0) continue;

            var id = BitConverter.ToUInt32(_nodeBuf, Poe2.StdMapNode.KeyId);
            var entity = (nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.ValueEntityPtr);
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Left));
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Right));
            if (entity == 0 || id >= Poe2.EntityList.VisualIdThreshold) continue;

            if (_idAt.TryGetValue(entity, out var prevId) && prevId != id) EvictEntity(entity);
            _idAt[entity] = id;
            if (!_category.ContainsKey(entity))
            {
                if (budget <= 0) { _sleepScanAt = now + 50; continue; } // finish categorizing next tick
                budget--;
            }
            var cat = Categorize(entity);
            if (cat == EntityCategory.Monster
                || cat == EntityCategory.Chest
                || _meta.GetValueOrDefault(entity, "") is var m && (IsAbyssMarker(m) || m.Contains("AbyssJumpInteractable", StringComparison.Ordinal)))
                _sleepShown.Add((id, entity));
        }
    }

    /// <summary>Read one entity's position and per-category state into a dot (null if it has no position).</summary>
    private EntityDot? BuildDot(uint id, nint entity)
    {
        {
            var world = EntityWorld(entity);
            if (world is not { } wv) return null;
            var g = new System.Numerics.Vector2(wv.X / Poe2.WorldToGridRatio, wv.Y / Poe2.WorldToGridRatio);

            var cat = Categorize(entity);
            // Scenery filed under /Monsters/ (Beyond portals, boss props…) has no Life component: it can't be
            // fought and never "dies", so as a Monster it would stay a red dot forever.
            if (cat == EntityCategory.Monster && LifeComponent(entity) == 0) cat = EntityCategory.Other;
            int hpCur = 0, hpMax = 0;
            var rarity = Rarity.NonMonster;
            var opened = false;
            if (cat is EntityCategory.Monster or EntityCategory.Player) (hpCur, hpMax) = ReadHp(entity);
            if (cat is EntityCategory.Monster or EntityCategory.Chest) rarity = ReadRarity(entity);
            if (cat == EntityCategory.Chest) opened = ReadChestOpened(entity);
            var meta = _meta.GetValueOrDefault(entity, "");
            var mods = cat == EntityCategory.Monster ? ReadMods(entity) : null;
            // Dropped items (WorldItem containers, categorized Other) carry a price-lookup identity: art
            // basename + rarity, read once off the inner item entity. Rarity then reflects the item.
            string? itemArt = null, itemName = null, itemBase = null;
            ItemModRoll[]? itemMods = null;
            var itemLevel = 0;
            var itemIdentified = true;
            if (cat == EntityCategory.Other && meta.Contains("WorldItem", StringComparison.Ordinal))
            {
                (rarity, itemArt, itemIdentified, itemName) = ReadItemIdentity(entity);
                if (rarity is Rarity.Magic or Rarity.Rare)
                    (itemBase, itemMods, itemLevel) = ReadItemAffixes(entity);
                else if (rarity == Rarity.Normal)
                    itemLevel = ReadItemAffixes(entity).ItemLevel;   // a white base's worth depends on it
            }

            var (poi, iconComplete) = ReadIcon(entity);
            if (!iconComplete && meta.StartsWith("Metadata/Shrines/", StringComparison.OrdinalIgnoreCase) && ReadShrineUsedState(entity) == 1)
                iconComplete = true;
            return new EntityDot(id, entity, g, wv, cat, meta, hpCur, hpMax,
                poi, ReadReaction(entity), rarity, opened, iconComplete, mods, itemArt, itemIdentified, itemName,
                itemBase, itemMods, itemLevel);
        }
    }

    /// <summary>Drop every frozen per-entity cache entry for an address whose occupant has changed
    /// (the std::map key id no longer matches). Forces a fresh component re-resolve next read.</summary>
    private void EvictEntity(nint entity)
    {
        _renderAddr.Remove(entity); _lifeAddr.Remove(entity); _lifeRetryAt.Remove(entity); _posAddr.Remove(entity);
        _ompAddr.Remove(entity); _chestAddr.Remove(entity); _shrineAddr.Remove(entity); _category.Remove(entity);
        _meta.Remove(entity); _iconAddr.Remove(entity); _rarity.Remove(entity); _mods.Remove(entity); _itemIdent.Remove(entity); _itemAffix.Remove(entity);
    }

    /// <summary>
    /// The entity's POI state from its MinimapIcon component:
    /// <list type="bullet">
    /// <item><c>poi</c> — the game marks it as a map POI (component present).</item>
    /// <item><c>complete</c> — the game has FADED the icon because its encounter is finished
    ///   (CompletedState != 0). The component stays put once resolved, so we cache only its ADDRESS
    ///   and read the flag live every tick (it flips, e.g. on claiming an expedition reward).</item>
    /// </list>
    /// </summary>
    private (bool poi, bool complete) ReadIcon(nint entity)
    {
        if (!_iconAddr.TryGetValue(entity, out var icon))
        {
            icon = ResolveComponent(entity, "MinimapIcon");
            _iconAddr[entity] = icon; // cache even if 0, to avoid re-walking non-POI entities
        }
        if (icon == 0) return (false, false);
        var complete = _reader.TryReadStruct<int>(icon + Poe2.MinimapIcon.CompletedState, out var s) && s != 0;
        return (true, complete);
    }

    /// <summary>The live state of a runeshape-monolith device (the persistent Expedition2Encounter POI
    /// entity), read off the device → StateMachine → RuneStation chain (see <see cref="Poe2.RuneStation"/>).
    /// <paramref name="Resolved"/> false means the station chain didn't resolve (e.g. transient read, or the
    /// device isn't a monolith). Feeds <see cref="RuneMonolithCatalog.Offers"/> to compute the rewards the
    /// monolith will offer WITHOUT opening its panel. Persists out of the network bubble → readable
    /// area-wide. <paramref name="Collected"/> = the MinimapIcon completed flag (reward already claimed).</summary>
    public readonly record struct MonolithState(
        bool Resolved, int HoleCount, int AnchorIdx, int AnchorPos, bool IsUnique, bool Collected);

    /// <summary>Resolve a monolith device's hole count + anchor rune. Stateless per call (no caching — the
    /// station ptr is stable per area but cheap to re-walk, and the caller throttles at world rate).</summary>
    public MonolithState ReadMonolith(nint device)
    {
        var (_, collected) = ReadIcon(device);
        var fail = new MonolithState(false, 0, -1, -1, false, collected);

        var sm = ResolveComponent(device, "StateMachine");
        if (sm == 0) return fail;
        var first = Ptr(sm + Poe2.StateMachine.ListenerVec);
        if (first == 0 || !_reader.TryReadStruct<nint>(sm + Poe2.StateMachine.ListenerVec + 8, out var last)) return fail;
        var n = ((long)last - first) / 8;
        if (n is <= 0 or > 256) return fail;

        nint station = 0;
        for (long i = 0; i < n; i++)
        {
            var node = Ptr(first + (nint)(i * 8));
            if (node == 0) continue;
            var sub = Ptr(node);                                   // = station + ListenerSub
            if (sub == 0) continue;
            var cand = sub - Poe2.RuneStation.ListenerSub;
            if (Ptr(cand + Poe2.RuneStation.Owner) == device) { station = cand; break; }
        }
        if (station == 0) return fail;

        if (!_reader.TryReadStruct<int>(station + Poe2.RuneStation.HoleCount, out var holes) || holes is <= 0 or > 16)
            return fail;
        if (!_reader.TryReadStruct<nint>(station + Poe2.RuneStation.AnchorRef, out var rowPtr)) return fail;
        if (rowPtr == 0) return new MonolithState(true, holes, -1, -1, true, collected); // actual null anchor
        if (rowPtr < 0x10000 || rowPtr >= 0x7FFFFFFFFFFF ||
            !_reader.TryReadStruct<int>(station + Poe2.RuneStation.AnchorPos, out var pos) || pos < 0 || pos >= holes)
            return new MonolithState(true, holes, -1, -1, false, collected);

        var idx = -1;
        var namePtr = Ptr(rowPtr + Poe2.RuneStation.RowNamePtr);
        if (namePtr != 0)
            RuneMonolithCatalog.Instance.TryFindRuneIndex(_reader.ReadStringUtf16(namePtr, 64), out idx);
        if (idx < 0)
        {
            // On localized clients the name may not match the English recipe data. Validate the table
            // bounds and derive its row width from the known 34 rows before falling back to the row index.
            var holder = Ptr(station + Poe2.RuneStation.AnchorHolder);
            var vector = holder == 0 ? 0 : Ptr(holder + Poe2.RuneStation.TableVectorPtr);
            if (vector != 0 && _reader.TryReadStruct<StdVector>(vector, out var table))
            {
                var span = (long)table.Last - table.First;
                var stride = span / Poe2.RuneStation.RuneCount;
                var delta = (long)rowPtr - table.First;
                if (table.First >= 0x10000 && table.Last <= table.End &&
                    span > 0 && span % Poe2.RuneStation.RuneCount == 0 && stride is >= 0x30 and <= 0x180 &&
                    delta >= 0 && delta < span && delta % stride == 0)
                    idx = (int)(delta / stride);
            }
        }
        return new MonolithState(true, holes, idx, pos, false, collected);
    }

    /// <summary>Diagnostics for <see cref="ReadMonolith"/>: the raw pointers and numbers behind the anchor
    /// decode, so a failed decode can be explained from a user's machine (Research <c>--monolith</c>).</summary>
    public string DescribeMonolithAnchor(nint device)
    {
        var sm = ResolveComponent(device, "StateMachine");
        if (sm == 0) return "StateMachine component not found";
        var first = Ptr(sm + Poe2.StateMachine.ListenerVec);
        _reader.TryReadStruct<nint>(sm + Poe2.StateMachine.ListenerVec + 8, out var last);
        var n = first == 0 ? 0 : ((long)last - first) / 8;
        nint station = 0;
        for (long i = 0; i < n && i < 256; i++)
        {
            var node = Ptr(first + (nint)(i * 8));
            var sub = node == 0 ? 0 : Ptr(node);
            if (sub == 0) continue;
            var cand = sub - Poe2.RuneStation.ListenerSub;
            if (Ptr(cand + Poe2.RuneStation.Owner) == device) { station = cand; break; }
        }
        if (station == 0) return $"station not found (listeners={n})";

        var sb = new System.Text.StringBuilder();
        sb.Append($"station=0x{station:X}");
        var rowPtr = Ptr(station + Poe2.RuneStation.AnchorRef);
        var holder = Ptr(station + Poe2.RuneStation.AnchorHolder);
        var p1 = holder == 0 ? 0 : Ptr(holder + 0x28);
        long tableBase = 0;
        if (p1 != 0) _reader.TryReadStruct<long>(p1, out tableBase);
        sb.Append($" rowPtr=0x{rowPtr:X} holder=0x{holder:X} p1=0x{p1:X} tableBase=0x{tableBase:X}");
        if (rowPtr != 0 && tableBase != 0)
        {
            var delta = (long)rowPtr - tableBase;
            sb.Append($" delta=0x{delta:X} ({delta}) delta%0x{Poe2.RuneStation.RuneStride:X}={delta % Poe2.RuneStation.RuneStride}");
            sb.Append($" delta/stride={(double)delta / Poe2.RuneStation.RuneStride:F2} (valid rows 0..{Poe2.RuneStation.RuneCount - 1})");
            foreach (var stride in new[] { 0x60, 0x64, 0x68, 0x6c, 0x70, 0x78, 0x7c, 0x80, 0x88, 0x90 })
                if (delta >= 0 && delta % stride == 0) sb.Append($" [fits stride 0x{stride:X} → idx {delta / stride}]");
        }
        // the first 0x80 bytes of the station, as 8-byte words, in case a field moved
        sb.Append("\n      station words:");
        for (int off = 0; off < 0x80; off += 8)
            if (_reader.TryReadStruct<long>(station + off, out var w)) sb.Append($" +{off:X2}={w:X}");
        return sb.ToString();
    }

    private Rarity ReadRarity(nint entity)
    {
        // Rarity is fixed at spawn — read it once per entity and cache the value (not just the addr).
        if (_rarity.TryGetValue(entity, out var cached)) return cached;
        if (!_ompAddr.TryGetValue(entity, out var omp))
        {
            omp = ResolveComponent(entity, "ObjectMagicProperties");
            _ompAddr[entity] = omp;
        }
        if (omp == 0) { _rarity[entity] = Rarity.Normal; return Rarity.Normal; }
        if (!_reader.TryReadStruct<int>(omp + Poe2.ObjectMagicProperties.Rarity, out var r))
            return Rarity.Normal; // transient read failure — don't poison the cache
        var rarity = r is >= 0 and <= 3 ? (Rarity)r : Rarity.Normal;
        _rarity[entity] = rarity;
        return rarity;
    }

    /// <summary>
    /// The monster's affix mod ids (auras/buffs) from ObjectMagicProperties+Mods. Like rarity, mods are
    /// fixed at spawn, so the result is cached per entity (even when empty) and read at most once. New
    /// (uncached) reads are bounded by <see cref="_modReadBudget"/> per pass so a fresh pack fills over a
    /// few world ticks rather than stalling one. Reads ONLY the rolled-affix vector (+0x168); the +0x150
    /// rarity-placeholder filler (MonsterRare/Magic/Unique{N}) is intentionally excluded.
    /// </summary>
    private string[]? ReadMods(nint entity)
    {
        if (_mods.TryGetValue(entity, out var cached)) return cached.Length == 0 ? null : cached;
        if (_modReadBudget <= 0) return null;                  // out of budget this pass — retry next tick (don't cache)

        if (!_ompAddr.TryGetValue(entity, out var omp))
        {
            omp = ResolveComponent(entity, "ObjectMagicProperties");
            _ompAddr[entity] = omp;
        }
        if (omp == 0) { _mods[entity] = Array.Empty<string>(); return null; }
        _modReadBudget--;

        // StdVector at omp+Mods: [First, Last, End]. Element stride ModElemStride; each element holds a
        // record pointer at +ModRecordPtr; the record's +ModIdString is a UTF-16 mod-id string.
        if (_reader.TryReadBytes(omp + Poe2.ObjectMagicProperties.Mods, _modVecBuf) < _modVecBuf.Length)
            return null; // transient read failure — leave uncached, retry next tick
        var first = (nint)BitConverter.ToInt64(_modVecBuf, 0);
        var last = (nint)BitConverter.ToInt64(_modVecBuf, 8);
        var len = (long)last - first;
        const int stride = Poe2.ObjectMagicProperties.ModElemStride;
        if (first == 0 || len <= 0 || len > 0x4000 || len % stride != 0)
        {
            _mods[entity] = Array.Empty<string>(); return null; // no/garbage affix vector — cache as empty
        }
        var n = (int)(len / stride);
        if (n > 100) { _mods[entity] = Array.Empty<string>(); return null; }

        var list = new List<string>(n);
        for (var i = 0; i < n; i++)
        {
            var rec = Ptr(first + (nint)(i * stride + Poe2.ObjectMagicProperties.ModRecordPtr));
            if (rec == 0) continue;
            // record's +ModIdString qword is a POINTER to the UTF-16 mod id (not the string inline) — must
            // deref even when the offset is 0 (Ptr(rec+0) = *rec). Skipping this deref read the record
            // pointer's own bytes as text → garbage → every monster cached as "no mods".
            var idPtr = Ptr(rec + Poe2.ObjectMagicProperties.ModIdString);
            if (idPtr == 0) continue;
            var s = _reader.ReadStringUtf16(idPtr, 64);
            if (LooksLikeModId(s) && !list.Contains(s)) list.Add(s);
        }
        var arr = list.Count == 0 ? Array.Empty<string>() : list.ToArray();
        _mods[entity] = arr;
        return arr.Length == 0 ? null : arr;
    }

    /// <summary>
    /// Resolve a dropped item's identity for price lookup: unwrap the WorldItem container → inner item
    /// entity, read its rarity (Mods+0x94) and 2D-art basename (RenderItem+0x28 → UTF-16 .dds path). Like
    /// other item facts these are fixed once dropped, so the result is cached per entity and read at most
    /// once; new reads are bounded per pass by <see cref="_itemReadBudget"/>. Returns (rarity, artBasename);
    /// artBasename is null when the item can't be resolved.
    /// </summary>
    private (Rarity, string?, bool, string?) ReadItemIdentity(nint entity)
    {
        if (_itemIdent.TryGetValue(entity, out var cached)) return cached;
        if (_itemReadBudget <= 0) return (Rarity.NonMonster, null, true, null);   // out of budget — retry next tick (don't cache)

        var wi = ResolveComponent(entity, "WorldItem");
        var item = wi == 0 ? 0 : Ptr(wi + Poe2.WorldItemComponent.ItemEntity);
        if (item == 0) { var v = (Rarity.NonMonster, (string?)null, true, (string?)null); _itemIdent[entity] = v; return v; }
        _itemReadBudget--;

        var result0 = ReadIdentityFromItem(item);
        _itemIdent[entity] = result0;
        return result0;
    }

    /// <summary>
    /// An identified magic/rare drop's base metadata path + explicit mods (id + rolled values). Fixed once
    /// dropped, so cached per entity; new reads share <see cref="_itemReadBudget"/> with identity reads.
    /// ModArrayStruct (stride 0x40): +0x00 Values StdVector&lt;int&gt; (one per stat, in stat order),
    /// +0x28 → Mods.dat row whose first qword → UTF-16 mod id.
    /// </summary>
    private ItemAffixes ReadItemAffixes(nint entity)
    {
        if (_itemAffix.TryGetValue(entity, out var cached)) return cached;
        if (_itemReadBudget <= 0) return ItemAffixes.None;   // retry next tick (don't cache)
        _itemReadBudget--;

        var wi = ResolveComponent(entity, "WorldItem");
        var item = wi == 0 ? 0 : Ptr(wi + Poe2.WorldItemComponent.ItemEntity);
        var result = item == 0 ? ItemAffixes.None : ReadItemAffixesOf(item);
        _itemAffix[entity] = result;
        return result;
    }

    /// <summary>A magic/rare item's base metadata path, item level and explicit mods (empty when
    /// unidentified: the client doesn't have them). Uncached; for an item ENTITY (inventory hover etc.).</summary>
    public ItemAffixes ReadItemAffixesOf(nint item)
    {
        var modsComp = item == 0 ? 0 : ResolveComponent(item, "Mods");
        if (modsComp == 0) return ItemAffixes.None;

        var baseMeta = ReadMetadata(item);
        _reader.TryReadStruct<int>(modsComp + Poe2.ModsComponent.ItemLevel, out var ilvl);
        if (ilvl is < 1 or > 100) ilvl = 0;
        var list = new List<ItemModRoll>();
        if (_reader.TryReadStruct<StdVector>(modsComp + Poe2.ModsComponent.ExplicitMods, out var v))
        {
            var span = (long)v.Last - (long)v.First;
            const int stride = Poe2.ModsComponent.ModArrayStride;
            if (v.First != 0 && span > 0 && span % stride == 0 && span <= 16 * stride)
            {
                for (var i = 0; i < span / stride; i++)
                {
                    var rec = v.First + (nint)(i * stride);
                    var row = Ptr(rec + Poe2.ModsComponent.ModRecordPtr);
                    var idPtr = row == 0 ? 0 : Ptr(row + Poe2.ModsComponent.ModRecordIdPtr);
                    if (idPtr == 0) continue;
                    var id = _reader.ReadStringUtf16(idPtr, 80);
                    if (!LooksLikeModId(id)) continue;
                    list.Add(new ItemModRoll(id, ReadModValues(rec)));
                }
            }
        }
        return new ItemAffixes(string.IsNullOrEmpty(baseMeta) ? null : baseMeta,
            list.Count == 0 ? null : list.ToArray(), ilvl);
    }

    /// <summary>Base metadata path + explicit mods (null when none/unidentified) + item level (0 = unread).</summary>
    public readonly record struct ItemAffixes(string? BaseMeta, ItemModRoll[]? Mods, int ItemLevel)
    {
        public static readonly ItemAffixes None = new(null, null, 0);
    }

    /// <summary>Rolled values of one ModArrayStruct: Values StdVector&lt;int&gt; at +0x00 (max 8).</summary>
    private int[] ReadModValues(nint modArray)
    {
        if (!_reader.TryReadStruct<StdVector>(modArray, out var vv) || vv.First == 0) return Array.Empty<int>();
        var count = Math.Min(((long)vv.Last - (long)vv.First) / 4, 8);
        if (count <= 0) return Array.Empty<int>();
        var vals = new int[count];
        for (var i = 0; i < count; i++)
            if (!_reader.TryReadStruct(vv.First + (nint)(i * 4), out vals[i])) return vals[..i];
        return vals;
    }

    /// <summary>Read an item ENTITY's identity directly (rarity/art/identified/base-type name) — the shared
    /// core of <see cref="ReadItemIdentity"/> without the WorldItem unwrap or per-entity cache, for callers
    /// (ritual shop, inventory) that already hold the item entity. See the field notes inline.</summary>
    private (Rarity, string?, bool, string?) ReadIdentityFromItem(nint item)
    {
        // Rarity (+0x94) + Identified (+0x90) from the item's Mods component (distinct from monster
        // ObjectMagicProperties+0x144). Identified defaults true (non-uniques / no Mods comp aren't "unID").
        var rarity = Rarity.NonMonster;
        var identified = true;
        var modsComp = ResolveComponent(item, "Mods");
        if (modsComp != 0)
        {
            if (_reader.TryReadStruct<int>(modsComp + Poe2.ModsComponent.Rarity, out var r) && r is >= 0 and <= 3)
                rarity = (Rarity)r;
            if (_reader.TryReadStruct<int>(modsComp + Poe2.ModsComponent.Identified, out var idf))
                identified = idf != 0;
        }

        // 2D-art .dds path → basename (the price key). RenderItem+0x28 is a pointer to the UTF-16 path.
        string? art = null;
        var renderItem = ResolveComponent(item, "RenderItem");
        if (renderItem != 0)
        {
            var pathPtr = Ptr(renderItem + Poe2.RenderItemComponent.ResourcePath);
            if (pathPtr != 0)
            {
                var full = _reader.ReadStringUtf16(pathPtr, 128);
                art = ArtBasename(full);
            }
        }

        // Rendered base-type display NAME (Base +0x10 → row +0x30 → UTF-16). The price key for NON-uniques:
        // currency/runes/essences TIERS share one .dds art (Orb/Greater/Perfect → "CurrencyAddModToMagic"),
        // so only the exact name (e.g. "Greater Orb of Augmentation") disambiguates them.
        string? name = null;
        var baseComp = ResolveComponent(item, "Base");
        if (baseComp != 0)
        {
            var nameRow = Ptr(baseComp + Poe2.BaseComponent.NameRow);
            // A std::wstring, not a bare pointer: names under 8 characters (most Chinese ones) sit inline.
            if (nameRow != 0 && ReadStdWString(nameRow + Poe2.BaseComponent.RowDisplayName) is { } s && !string.IsNullOrWhiteSpace(s)) name = s.Trim();
        }

        return (rarity, art, identified, name);
    }

    /// <summary>"Art/2DItems/Weapons/.../Uniques/Earthbound.dds" → "Earthbound" (last path segment, no
    /// extension). Returns null for empty/garbage so callers can ignore it.</summary>
    private static string? ArtBasename(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var slash = path.LastIndexOf('/');
        var start = slash >= 0 ? slash + 1 : 0;
        var dot = path.LastIndexOf('.');
        var end = dot > start ? dot : path.Length;
        if (end <= start) return null;
        var name = path[start..end];
        return name.Length >= 2 ? name : null;
    }

    /// <summary>A GGG mod id is a non-trivial identifier: letters/digits/underscore only, has a letter.</summary>
    private static bool LooksLikeModId(string s)
    {
        if (s.Length is < 3 or > 64) return false;
        var hasLetter = false;
        foreach (var c in s)
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) { hasLetter = true; continue; }
            if (c is (>= '0' and <= '9') or '_') continue;
            return false;
        }
        return hasLetter;
    }

    private byte ReadReaction(nint entity)
    {
        if (!_posAddr.TryGetValue(entity, out var pos))
        {
            pos = ResolveComponent(entity, "Positioned");
            _posAddr[entity] = pos;
        }
        if (pos == 0) return 0;
        return _reader.TryReadStruct<byte>(pos + Poe2.Positioned.Reaction, out var b) ? b : (byte)0;
    }

    /// <summary>The entity's Life component, or 0 when it has none. A miss is re-checked once a second rather
    /// than cached for good: a monster read while still streaming in may not list its components yet.</summary>
    private nint LifeComponent(nint entity)
    {
        if (_lifeAddr.TryGetValue(entity, out var life) && life != 0) return life;
        var now = Environment.TickCount64;
        if (_lifeRetryAt.TryGetValue(entity, out var at) && now < at) return 0;
        life = ResolveComponent(entity, "Life");
        _lifeAddr[entity] = life;
        if (life == 0) _lifeRetryAt[entity] = now + 1000; else _lifeRetryAt.Remove(entity);
        return life;
    }

    private (int cur, int max) ReadHp(nint entity)
    {
        var life = LifeComponent(entity);
        if (life == 0) return (0, 0);
        // Use the (possibly auto-relocated) Health offset so monster HP bars survive the same vital-
        // block drift the player vitals do. _healthOff == Poe2.Life.Health unless drift was detected.
        if (!_reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) return (0, 0);
        return (v.Current, v.Max);
    }

    private List<Landmark>? _landmarks;
    private nint _landmarksKey = -1;
    private bool _landmarksHaveTerrain;
    private bool _landmarksHaveCommunity;

    /// <summary>Optional Overlay-supplied matcher: given a tile path, returns a friendly label (possibly
    /// empty) when the user wants that tile surfaced as a landmark, or null to ignore it. Lets users add
    /// their own landmark/tile patterns at runtime on top of the built-in keyword filter + curated list.
    /// Set by RadarApp; call <see cref="InvalidateLandmarks"/> after the pattern set changes so the
    /// per-area scan cache rebuilds.</summary>
    public Func<string, string?>? CustomLandmarkMatch { get; set; }

    /// <summary>Optional Overlay-supplied curated-label lookup: (areaCode, tilePath) → friendly label,
    /// or null. Lets a user-editable overlay sit on top of the baked-in <see cref="CustomLandmarkData"/>
    /// (the "Landmarks" tab). When unset, the baked data is used directly. Call <see cref="InvalidateLandmarks"/>
    /// after edits so the per-area scan rebuilds.</summary>
    public Func<string, string, string?>? CuratedLookup { get; set; }

    /// <summary>Resolve a tile's curated label: the injected user overlay if wired, else the baked list.</summary>
    private string? Curated(string areaCode, string tilePath)
        => CuratedLookup is { } f ? f(areaCode, tilePath) : CustomLandmarkData.TryMatch(areaCode, tilePath);

    /// <summary>Max gap (in TILES, Chebyshev) between cells still treated as one landmark cluster.
    /// Larger merges nearby copies of a reusable tile into fewer markers; smaller splits them. Set by
    /// the Overlay from <c>RadarSettings.LandmarkClusterGap</c>; call <see cref="InvalidateLandmarks"/>
    /// after changing it so the per-area scan rebuilds. Clamped to a sane range when used.</summary>
    public int LandmarkClusterGap { get; set; } = 2;

    /// <summary>Drop the cached per-area landmark scan so the next <see cref="Landmarks"/> call rebuilds
    /// it (e.g. after the user edits the custom landmark patterns from the dashboard).</summary>
    public void InvalidateLandmarks() => _landmarksKey = -1;

    private List<string>? _tilePaths;
    private nint _tilePathsKey = -1;

    /// <summary>
    /// All DISTINCT terrain-tile paths in the area (sorted), scanned once per area and cached. This is
    /// the full vocabulary of tile names — what the dashboard's add-rule picker browses so a tile rule
    /// can target any tile, not just the ones already surfaced as landmarks.
    /// </summary>
    public IReadOnlyList<string> TilePaths(nint areaInstance)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        if (areaInstance == _tilePathsKey && _tilePaths is not null) return _tilePaths;
        if (!TryTileTable(terrain, out _, out var first, out var count)) return Array.Empty<string>();
        _tilePaths = ScanTilePaths(first, count);
        _tilePathsKey = areaInstance;
        return _tilePaths;
    }

    private bool TryTileTable(nint terrain, out long tilesX, out nint first, out long count)
    {
        count = 0;
        first = Ptr(terrain + Poe2.Terrain.TileDetailsPtr);
        if (!_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out tilesX) || tilesX <= 0 ||
            first == 0 || !_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.TileDetailsPtr + 8, out var last))
            return false;
        var bytes = (long)last - (long)first;
        count = bytes / Poe2.TileStructureSize;
        return bytes % Poe2.TileStructureSize == 0 && count is > 0 and <= 1_000_000;
    }

    private List<string> ScanTilePaths(nint first, long count)
    {
        // Distinct by TgtFilePtr (one read per tile type — dozens, not per tile), collect the paths.
        var seenPtr = new HashSet<nint>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (long i = 0; i < count; i++)
        {
            var tgt = Ptr(first + (nint)(i * Poe2.TileStructureSize) + Poe2.TileStructure.TgtFilePtr);
            if (tgt == 0 || !seenPtr.Add(tgt)) continue;
            var p = ReadStdWString(tgt + Poe2.TgtFileStruct.TgtPath);
            if (!string.IsNullOrEmpty(p)) paths.Add(p);
        }
        var result = paths.ToList();
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// Static tile-based landmarks for the area (boss arenas, treasure, waypoints, mechanics…).
    /// Scans the terrain tile grid once per area (cached): each tile's TgtPath, grouped by path
    /// for "interesting" features, with the grid centroid of each group. This is the pre-explored
    /// "X is over here" layer — terrain-feature granularity, not a per-monster spawn table.
    /// </summary>
    public IReadOnlyList<Landmark> Landmarks(nint areaInstance, TerrainData? grid = null, bool includeRooms = false, bool includeCommunity = false)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        if (areaInstance != _landmarksKey || _landmarks is null || (grid is not null && !_landmarksHaveTerrain) || includeCommunity != _landmarksHaveCommunity)
        {
            if (!TryTileTable(terrain, out var tilesX, out var first, out var count)) return Array.Empty<Landmark>();
            _landmarks = ScanLandmarks(AreaCode(areaInstance), tilesX, first, count, grid, includeCommunity);
            _landmarksHaveTerrain = grid is not null;
            _landmarksHaveCommunity = includeCommunity;
            _landmarksKey = areaInstance;
        }
        return includeRooms && grid is not null ? WithRoomLandmarks(areaInstance, grid, _landmarks) : _landmarks;
    }

    private List<Landmark> ScanLandmarks(string areaCode, long tilesX, nint first, long count, TerrainData? grid, bool includeCommunity)
    {
        var result = new List<Landmark>();

        // Collect each kept path's tile cells (in tile-index space) so we can CLUSTER them spatially
        // rather than average every instance into one centroid. A reusable tile (e.g. a "stairs up"
        // wall piece) recurs in several disjoint spots — multi-level dungeons have multiple stair-up /
        // stair-down sections connecting layers — and averaging them lands a marker in the dead space
        // between, pointing at nothing. Clustering yields one landmark per actual spot. Cache path by
        // TgtFilePtr so we read each distinct tile type's StdWString once (dozens), not per tile.
        var pathCache = new Dictionary<nint, (string? Path, string? Label, RadarTargetCatalog.TileRule? Rule, bool UserDefined)>();
        var cellsByPath = new Dictionary<(string Path, string? Label, RadarTargetCatalog.TileRule? Rule, bool UserDefined), List<(int tx, int ty)>>();
        var estimateSupplies = grid != null && areaCode is ['G', >= '1' and <= '6', '_', ..] &&
            !areaCode.Contains("_town", StringComparison.OrdinalIgnoreCase) &&
            CustomLandmarkMatch?.Invoke(SupplyTerrain.Path) != null;
        var blankTypes = new HashSet<nint>();
        var blankTiles = new HashSet<(int X, int Y)>();

        for (long i = 0; i < count; i++)
        {
            var tile = first + (nint)(i * Poe2.TileStructureSize);
            var tgtFile = Ptr(tile + Poe2.TileStructure.TgtFilePtr);
            if (tgtFile == 0) continue;
            if (!pathCache.TryGetValue(tgtFile, out var entry))
            {
                var p = ReadStdWString(tgtFile + Poe2.TgtFileStruct.TgtPath);
                if (estimateSupplies && SupplyTerrain.IsBlank(p)) blankTypes.Add(tgtFile);
                // Surface a tile as a landmark ONLY if the curated community list names it for this area
                // OR a user "Tile" display rule matches it (CustomLandmarkMatch). The old generic keyword
                // sweep was removed — it surfaced decorative terrain (e.g. every "...Vault_Door..." tile)
                // as noise; users now opt into any tile via Tile rules + the dashboard picker.
                var detail = includeCommunity || LandmarkOverrideLookup != null ? Ptr(tgtFile + Poe2.TgtFileStruct.TgtDetailPtr) : 0;
                var detailName = detail != 0 ? ReadStdWString(detail + Poe2.TgtDetailStruct.Name) : null;
                var user = LandmarkOverrideLookup?.Invoke(areaCode, p, detailName) ?? default;
                var curated = user.Found ? user.Label : Curated(areaCode, p);
                var custom = CustomLandmarkMatch?.Invoke(p);
                var label = curated ?? NonEmpty(custom);
                var keep = curated != null || custom != null;
                var userDefined = user.Found || custom != null;
                RadarTargetCatalog.TileRule? rule = null;
                // Apply catalog counts and room precedence to matching legacy labels too. Explicit
                // user overrides and Tile rules retain their own selection and suppression semantics.
                if (includeCommunity && !userDefined && !string.IsNullOrEmpty(p))
                {
                    var candidate = RadarTargetCatalog.Shared.TryMatchTileRule(areaCode, p, detailName);
                    if (candidate != null && (curated == null || string.Equals(curated, candidate.Label, StringComparison.OrdinalIgnoreCase)))
                    {
                        rule = candidate;
                        label = candidate.Label;
                    }
                }
                entry = (keep || rule != null ? p : null, label, rule, userDefined);
                pathCache[tgtFile] = entry;
            }
            if (blankTypes.Contains(tgtFile))
                blankTiles.Add(((int)(i % tilesX), (int)(i / tilesX)));
            if (entry.Path is null) continue;
            var key = (entry.Path, entry.Label, entry.Rule, entry.UserDefined);
            (cellsByPath.TryGetValue(key, out var cells) ? cells : cellsByPath[key] = new())
                .Add(((int)(i % tilesX), (int)(i / tilesX)));
        }

        var cell = Poe2.Terrain.TileGridCells;
        var community = new List<(Landmark Mark, RadarTargetCatalog.TileRule Rule)>();
        foreach (var ((path, label, rule, userDefined), cells) in cellsByPath)
        {
            var name = LandmarkName(path);
            // Curated label wins; else a non-empty user label; else null (derived name shows). Same
            // for every cluster of this path (they're the same feature type in different spots).
            foreach (var cluster in ClusterTiles(cells, Math.Clamp(LandmarkClusterGap, 0, 64)))
            {
                double sx = 0, sy = 0;
                foreach (var (tx, ty) in cluster) { sx += tx; sy += ty; }
                var originalCenter = new System.Numerics.Vector2(
                    (float)(sx / cluster.Count * cell), (float)(sy / cluster.Count * cell));
                var center = LandmarkSnapper.ComputeClusterCenter(cluster, cell, grid);
                var mark = new Landmark(name, path, center, cluster.Count, label, rule != null,
                    rule?.EntryIndex ?? -1, rule?.IsAlternative ?? false, userDefined, originalCenter);
                if (rule is null) result.Add(mark);
                else community.Add((mark, rule));
            }
        }
        // The alternate patterns describe the same target. Prefer observed primary candidates,
        // then one well-bounded alternative, and drop unexpectedly common decorative matches.
        foreach (var entry in community.GroupBy(c => c.Rule.EntryIndex))
        {
            var primary = entry.Where(c => !c.Rule.IsAlternative).ToArray();
            static bool WithinCount((Landmark Mark, RadarTargetCatalog.TileRule Rule)[] group) =>
                group.Length > 0 && (group[0].Rule.IsGlobal || group[0].Rule.ExpectedCount <= 0 || group.Length <= group[0].Rule.ExpectedCount);
            var candidates = WithinCount(primary) ? primary : entry.Where(c => c.Rule.IsAlternative).GroupBy(c => c.Rule)
                .Select(g => g.ToArray()).FirstOrDefault(WithinCount);
            if (candidates == null) continue;
            foreach (var candidate in candidates)
                if (!result.Any(m => string.Equals(m.CuratedName, candidate.Mark.CuratedName, StringComparison.OrdinalIgnoreCase) &&
                    System.Numerics.Vector2.DistanceSquared(m.Center, candidate.Mark.Center) <= cell * cell * 4))
                    result.Add(candidate.Mark);
        }
        if (grid != null && blankTiles.Count >= 9)
            result.AddRange(SupplyTerrain.Estimates(grid, blankTiles));
        return result;
    }

    /// <summary>
    /// Group same-path tile cells into spatially-disjoint clusters: two cells join when within a
    /// Chebyshev gap of <c>≤ gap</c> tiles (gap=2 bridges a one-tile hole inside a feature while
    /// keeping well-separated copies apart; larger merges more, 0 = only directly-touching cells).
    /// Plain BFS over a cell set — O(tiles) for the small kept-path counts, so a tile type that recurs
    /// across the map yields one cluster per location instead of a single meaningless average.
    /// </summary>
    private static List<List<(int tx, int ty)>> ClusterTiles(List<(int tx, int ty)> cells, int gap)
    {
        var set = new HashSet<(int, int)>(cells);
        var visited = new HashSet<(int, int)>();
        var clusters = new List<List<(int tx, int ty)>>();
        var queue = new Queue<(int, int)>();
        foreach (var start in cells)
        {
            if (!visited.Add(start)) continue;
            var cluster = new List<(int tx, int ty)>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var (cx, cy) = queue.Dequeue();
                cluster.Add((cx, cy));
                for (var dx = -gap; dx <= gap; dx++)
                    for (var dy = -gap; dy <= gap; dy++)
                    {
                        var nb = (cx + dx, cy + dy);
                        if (set.Contains(nb) && visited.Add(nb)) queue.Enqueue(nb);
                    }
            }
            clusters.Add(cluster);
        }
        return clusters;
    }

    /// <summary>Null for null/empty, else the string — so an empty user label means "surface but use the
    /// path-derived name" rather than showing a blank curated label.</summary>
    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string LandmarkName(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>Resolve a named component on <paramref name="entity"/> using the per-area lookup cache.</summary>
    internal nint ResolveEntityComponent(nint entity, string componentName) => ResolveComponent(entity, componentName);

    // Called only by the optional Expedition reader after the ordinary entity walk.
    internal IReadOnlyList<string>? ReadExpeditionRemnantMods(nint entity) => ReadMods(entity);

    /// <summary>Read the packed walkable grid (one nibble per cell, 2 cells/byte) into a flat 0/1 array.</summary>
    public TerrainData? Terrain(nint areaInstance)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        var first = Ptr(terrain + Poe2.Terrain.GridWalkableData);
        if (!_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.GridWalkableData + 8, out var last) || last == 0) return null;
        if (!_reader.TryReadStruct<int>(terrain + Poe2.Terrain.BytesPerRow, out var bytesPerRow) || bytesPerRow <= 0 || bytesPerRow > 65536) return null;
        var totalBytes = (long)last - (long)first;
        if (first == 0 || totalBytes <= 0 || totalBytes > 64 * 1024 * 1024 || totalBytes % bytesPerRow != 0) return null;

        var rows = (int)(totalBytes / bytesPerRow);
        var width = bytesPerRow * 2;
        if (rows <= 0 || rows > 65536) return null;

        var raw = new byte[totalBytes];
        if (_reader.TryReadBytes(first, raw) != raw.Length) return null;

        var walk = new byte[width * rows];
        for (var y = 0; y < rows; y++)
        {
            var rowBase = (long)y * bytesPerRow;
            for (var x = 0; x < width; x++)
            {
                var b = raw[rowBase + (x >> 1)];
                var nibble = (x & 1) == 0 ? (b & 0x0F) : (b >> 4);
                walk[y * width + x] = (byte)(nibble != 0 ? 1 : 0);
            }
        }
        return new TerrainData(walk, width, rows);
    }

    private readonly List<nint> _mapEls = new();
    private readonly HashSet<nint> _everHidden = new();  // elements observed with visible-bit clear
    private readonly HashSet<nint> _everVisible = new(); // elements observed with visible-bit set
    private nint _mapCacheKey = -1;

    public const string SupplyChestMetadata = "Metadata/Chests/Conquerors/SuppliesChest";
    public const string SupplyChestDirectoryMetadata = "Metadata/Chests/Conquerors/Supplies/Chest";
    public const string SupplyChestName = "Supplies Chest";

    public static bool IsSupplyChest(string metadata) =>
        metadata.StartsWith(SupplyChestMetadata, StringComparison.OrdinalIgnoreCase) ||
        metadata.StartsWith(SupplyChestDirectoryMetadata, StringComparison.OrdinalIgnoreCase);

    // Map pin coordinates match the chest entity to half a cell. Pack those coordinates into the
    // overlay's ID range so the route keeps its identity when the chest moves in or out of range.
    // The awake map reader excludes actual entities with IDs in this range.
    private static uint SupplyChestId(NumVec2 grid)
    {
        var x = (uint)MathF.Round(grid.X * 2);
        var y = (uint)MathF.Round(grid.Y * 2);
        return Poe2.EntityList.VisualIdThreshold | (x << 15) | y;
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct MapPin
    {
        [FieldOffset(0)] public uint Icon;
        [FieldOffset(4)] public Vector3 World;
        [FieldOffset(20)] public uint Flags;

        public readonly NumVec2 Grid => new(World.X / Poe2.WorldToGridRatio, World.Y / Poe2.WorldToGridRatio);
    }

    private byte[] _mapPinBytes = [];
    private const uint SupplyChestMapIcon = 0x4AB; // Conquerors supplies marker, observed in Steam 1.0.

    /// <summary>Add revealed native supply pins to the entity view used by the overlay and navigation.
    /// Keep the live chest (including its opened state) when it is present at the pin's coordinates.</summary>
    public void AddSupplyChestPins(List<EntityDot> entities, nint inGameState, nint areaInstance, NumVec2 player)
    {
        for (var i = 0; i < entities.Count; i++)
        {
            var chest = entities[i];
            if (IsSupplyChest(chest.Metadata) && ValidPinGrid(chest.Grid))
                entities[i] = chest with { Id = SupplyChestId(chest.Grid) };
        }

        EnsureMapElements(inGameState, areaInstance);
        foreach (var element in _mapEls)
        {
            var address = element + Poe2.MapUiElement.Pins;
            if (!_reader.TryReadStruct<StdVector>(address, out var vector) || vector.First == 0 ||
                vector.Last <= vector.First || vector.End < vector.Last)
                continue;

            var size = (long)(vector.Last - vector.First);
            const int stride = 28;
            if (size > 65536 || size % stride != 0) continue;
            if (_mapPinBytes.Length < size) _mapPinBytes = new byte[(int)size];
            var bytes = _mapPinBytes.AsSpan(0, (int)size);
            if (_reader.TryReadBytes(vector.First, bytes) != bytes.Length ||
                !_reader.TryReadStruct<StdVector>(address, out var after) ||
                after.First != vector.First || after.Last != vector.Last)
                continue;

            var pins = MemoryMarshal.Cast<byte, MapPin>(bytes);
            // A nearby native player marker corroborates that this vector belongs to the current map.
            var currentMap = false;
            foreach (var pin in pins)
            {
                if (pin.Icon != 0 || pin.Flags != 0x100 || NumVec2.DistanceSquared(pin.Grid, player) > 128 * 128 ||
                    !ValidPinGrid(pin.Grid)) continue;
                currentMap = true;
                break;
            }
            if (!currentMap) continue;

            foreach (var pin in pins)
            {
                if (pin.Icon != SupplyChestMapIcon || (pin.Flags & 1) == 0 || !ValidPinGrid(pin.Grid) ||
                    !float.IsFinite(pin.World.Z)) continue;
                var id = SupplyChestId(pin.Grid);
                var existing = entities.FindIndex(e => e.Id == id);
                if (existing >= 0)
                {
                    entities[existing] = entities[existing] with { Poi = true };
                    continue;
                }
                entities.Add(new EntityDot(id, 0, pin.Grid, pin.World, EntityCategory.Chest, SupplyChestMetadata,
                    0, 0, true, 0, Rarity.NonMonster, false));
            }
        }
    }

    private static bool ValidPinGrid(NumVec2 grid) =>
        grid.X is >= 0 and < 16383.5f && grid.Y is >= 0 and < 16383.5f;

    /// <summary>
    /// The map elements are discovered once per area. The map is open when an element that has been
    /// observed both visible and hidden is currently visible. Read its live projection fields, or
    /// use the first map element and visible-element count until a toggle has been observed.
    /// </summary>
    public MapUi ReadMap(nint inGameState, nint areaInstance)
    {
        EnsureMapElements(inGameState, areaInstance);

        var visibleCount = 0;
        var any = false; MapUi anyUi = default;
        var sawToggler = false; var togglerVisible = false; var haveTogglerUi = false; MapUi togglerUi = default;
        foreach (var el in _mapEls)
        {
            if (!TryReadMapElement(el, out var vis, out var sx, out var sy, out var zoom)) continue;
            var ui = new MapUi(vis, sx, sy, zoom);
            if (vis) { _everVisible.Add(el); visibleCount++; } else _everHidden.Add(el);
            if (!any) { any = true; anyUi = ui; }

            // A genuine toggler has been seen in BOTH states; permanently-on/off elements never qualify.
            if (_everVisible.Contains(el) && _everHidden.Contains(el))
            {
                sawToggler = true;
                if (vis) togglerVisible = true;
                if (vis || !haveTogglerUi) { togglerUi = ui; haveTogglerUi = true; }
            }
        }
        if (!any)
        {
            _mapEls.Clear();
            _everHidden.Clear();
            _everVisible.Clear();
            return default;
        }

        // No toggle observed yet this area: the open minimap lights up one element beyond the
        // always-on baseline, so >=2 visible ≈ open. Superseded as soon as a real toggle is seen.
        var projection = haveTogglerUi ? togglerUi : anyUi;
        return projection with { IsVisible = sawToggler ? togglerVisible : visibleCount >= 2 };
    }

    private void EnsureMapElements(nint inGameState, nint areaInstance)
    {
        if (areaInstance != _mapCacheKey)
        {
            _mapCacheKey = areaInstance;
            _mapEls.Clear();
            _everHidden.Clear();
            _everVisible.Clear();
            _retryMapRootsAt = 0;
        }
        if (_mapEls.Count == 0 && Environment.TickCount64 >= _retryMapRootsAt)
        {
            _retryMapRootsAt = Environment.TickCount64 + 2000;
            DiscoverMapElements(inGameState);
        }
    }

    private void DiscoverMapElements(nint inGameState)
    {
        MapRootOffset = Poe2.InGameState.UiRoot;
        ScanMapTree(Ptr(inGameState + MapRootOffset), 30000);
        if (_mapEls.Count != 0) return;

        // Nearby in-game UI interfaces. A self pointer plus two map elements in
        // the same subtree guards against mistaking unrelated UI for the map.
        for (var offset = 0x2C0; offset <= 0x360; offset += 8)
        {
            if (offset == Poe2.InGameState.UiRoot) continue;
            var root = Ptr(inGameState + offset);
            if (root == 0 || Ptr(root + Poe2.UiElement.Self) != root) continue;
            ScanMapTree(root, 3000);
            if (_mapEls.Count >= 2)
            {
                MapRootOffset = offset;
                return;
            }
            _mapEls.Clear();
        }
    }

    private void ScanMapTree(nint uiRoot, int limit)
    {
        if (uiRoot == 0) return;
        var queue = new Queue<nint>(); queue.Enqueue(uiRoot);
        var visited = new HashSet<nint>();
        var body = new byte[Poe2.MapUiElement.Zoom + 8];
        while (queue.Count > 0 && visited.Count < limit)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;

            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.Children + 8, out var lastC))
            {
                var n = ((long)lastC - (long)first) / 8;
                if (n is > 0 and <= 8192)
                    for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }

            if (_reader.TryReadBytes(el, body) < body.Length) continue;
            if (BitConverter.ToSingle(body, Poe2.MapUiElement.DefaultShift) != 0f) continue;
            if (BitConverter.ToSingle(body, Poe2.MapUiElement.DefaultShift + 4) != -20f) continue;
            var zoom = BitConverter.ToSingle(body, Poe2.MapUiElement.Zoom);
            if (!float.IsFinite(zoom) || zoom is <= 0.05f or >= 8f) continue;
            _mapEls.Add(el);
        }
    }

    private bool TryReadMapElement(nint el, out bool visible, out float shiftX, out float shiftY, out float zoom)
    {
        visible = false; shiftX = shiftY = zoom = 0;
        if (!_reader.TryReadStruct<float>(el + Poe2.MapUiElement.DefaultShift + 4, out var dsy) || dsy != -20f) return false;
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Shift, out shiftX);
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Shift + 4, out shiftY);
        if (!_reader.TryReadStruct<float>(el + Poe2.MapUiElement.Zoom, out zoom)
            || !float.IsFinite(zoom) || zoom is <= 0.05f or >= 8f) return false;
        visible = IsVisible(el);
        return true;
    }

    /// <summary>Element's own visibility bit (0x0B of Flags). Note: full visibility is hierarchical.</summary>
    public bool IsVisible(nint element)
    {
        if (!_reader.TryReadStruct<uint>(element + Poe2.UiElement.Flags, out var flags)) return false;
        return (flags & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;
    }

    // ── UiElement screen geometry (GameHelper UiElementBase port; shared with Poe2Runeforge) ──────────

    /// <summary>Screen-space rect (pixels) of ANY UiElement, via the GameHelper UiElementBase math:
    /// parent-chain unscaled position × resolution scale. Same geometry as <see cref="Poe2Runeforge"/>
    /// (sans its scroll viewport). <paramref name="winW"/>/<paramref name="winH"/> are the current game
    /// window size. Returns false on a read failure, a degenerate (≤1 px) rect, or when the element's own
    /// visibility bit is clear (so a render-thread caller can read live tag rects and a stale/closed tag
    /// just drops out). Touches no per-entity cache → safe to call from a separate reader stack per frame.</summary>
    public bool TryUiElementRect(nint el, float winW, float winH, out float x, out float y, out float w, out float h,
        string? requireFirstLine = null)
    {
        x = y = w = h = 0f;
        if (el == 0) return false;
        if (!_reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags)) return false;
        if ((flags & (1u << Poe2.UiElement.FlagVisibleBit)) == 0) return false;   // not (locally) visible
        // Stale-address guard: a loot-tag element captured at world rate can be freed/recycled before this
        // frame. Require the element to STILL show the matched first-line text; a recycled element holding
        // unrelated UI fails this and drops out (no garbage rect → no jitter). Caller passes the matched text.
        if (requireFirstLine is { Length: > 0 })
        {
            var t = ReadStdWString(el + Poe2.UiElement.Text);
            var nl = t.IndexOf('\n');
            if (!string.Equals((nl >= 0 ? t[..nl] : t).Trim(), requireFirstLine, StringComparison.Ordinal)) return false;
        }
        if (!_reader.TryReadStruct<byte>(el + Poe2.UiElement.ScaleIndex, out var idx)) return false;
        _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMul, out var mul);
        // Size as ONE atomic 8-byte read (W,H contiguous at 0x288/0x28C) — never split into two reads, or a
        // mid-update read tears W from one frame and H from another.
        _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.SizeW, out var sz);
        var (sw, sh) = UiScaleValue(idx, mul, winW, winH);
        if (sw <= 0f || sh <= 0f) return false;
        var (px, py) = UiUnscaledPos(el, 0, winW, winH);
        if (!float.IsFinite(px) || !float.IsFinite(py)) return false;
        x = px * sw; y = py * sh; w = sz.X * sw; h = sz.Y * sh;
        return w > 1f && h > 1f;
    }

    /// <summary>A UiElement's RelativePos (canvas/parent-relative position) as ONE atomic 8-byte read,
    /// VALIDATED. Used by the render thread to re-read atlas node positions per frame so the overlay tracks
    /// pan smoothly. Returns false — so the caller falls back to the last baked position — when the element
    /// is stale/freed/recycled (its Self pointer no longer matches: atlas nodes scrolled far off-screen can
    /// be virtualized, and reading the freed slot yields garbage that projected to streaking lines) or when
    /// the value is non-finite / implausibly large.</summary>
    public bool TryRelPos(nint el, out float x, out float y)
    {
        x = y = 0f;
        if (el == 0) return false;
        // Read liveness and position together to reduce Atlas panning memory calls and avoid mixing reads.
        Span<byte> bytes = stackalloc byte[Poe2.UiElement.RelativePos + 8];
        if (_reader.TryReadBytes(el, bytes) != bytes.Length || (nint)BitConverter.ToInt64(bytes[Poe2.UiElement.Self..]) != el) return false;
        var v = new System.Numerics.Vector2(BitConverter.ToSingle(bytes[Poe2.UiElement.RelativePos..]),
            BitConverter.ToSingle(bytes[(Poe2.UiElement.RelativePos + 4)..]));
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || MathF.Abs(v.X) > 200000f || MathF.Abs(v.Y) > 200000f) return false;
        x = v.X; y = v.Y; return true;
    }

    /// <summary>v1 = winW/2560, v2 = winH/1600; ScaleIndex picks which axis scale(s) apply (1→(v1,v1),
    /// 2→(v2,v2), 3→(v1,v2), else uniform mul). Mirrors GameHelper's ScaleValue / Poe2Runeforge.</summary>
    private static (float w, float h) UiScaleValue(byte idx, float mul, float winW, float winH)
    {
        if (mul == 0f) mul = 1f;
        var v1 = winW / (float)Poe2.UiElement.BaseResW;
        var v2 = winH / (float)Poe2.UiElement.BaseResH;
        float w = mul, h = mul;
        switch (idx)
        {
            case 1: w *= v1; h *= v1; break;
            case 2: w *= v2; h *= v2; break;
            case 3: w *= v1; h *= v2; break;
        }
        return (w, h);
    }

    /// <summary>Parent-chain accumulated UNSCALED position: relPos + parent position, plus this element's
    /// PositionModifier when its flag <c>0x0A</c> is set. SIMPLE add (no cross-scale rescale) — this is the
    /// form validated for loot tags by Research <c>--lootcursor</c>. (The runeforge panel's
    /// <see cref="Poe2Runeforge"/> keeps a rescale branch, but its rows share their parents' scale so it
    /// never fires; loot tags DO cross scale indices, where the rescale mis-positioned them.)</summary>
    private (float x, float y) UiUnscaledPos(nint el, int depth, float winW, float winH)
    {
        // RelativePos as ONE atomic 8-byte read (X,Y contiguous). Splitting it into two float reads tears
        // X from one frame and Y from the next while the game is repositioning a world-anchored loot label
        // as the player moves — which is exactly what made the chips jitter in motion. Same idiom as the
        // HP-bar Vector3 world read.
        _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.RelativePos, out var rel);
        var parent = Ptr(el + Poe2.UiElement.Parent);
        if (parent == 0 || depth >= 64) return (rel.X, rel.Y);

        var (ppx, ppy) = UiUnscaledPos(parent, depth + 1, winW, winH);

        if (_reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags)
            && (flags & (1u << Poe2.UiElement.FlagModifyPosBit)) != 0)
        {
            _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.PositionModifier, out var mod);
            ppx += mod.X; ppy += mod.Y;
        }
        return (ppx + rel.X, ppy + rel.Y);
    }

    /// <summary>One offered reward in the Ritual or Conquerors reward shop: the reward item's identity (for pricing —
    /// uniques key off <see cref="Art"/>, everything else off the base-type <see cref="Name"/>) and its tile's
    /// SCREEN rect (already scaled). Value lookup + drawing happen overlay-side.</summary>
    public readonly record struct RitualReward(Rarity Rarity, string? Art, string? Name, bool Identified, float X, float Y, float W, float H, int Stack = 1);

    /// <summary>Read Ritual, War Spoils and War Provisions offered rewards (full item entities) so the overlay can
    /// price each. The reward tiles are item-slot UiElements carrying their item Entity at
    /// <see cref="Poe2.Ritual.TileSlotItem"/>; ALL are present with no hover. Returns empty
    /// when the shop is closed — gated on a shop-signature text element, so it's cheap when not shopping.
    /// World thread (resolves item components via the per-area cache). See the ritual-rewards RE notes.</summary>
    public List<RitualReward> ReadRitualRewards(nint inGameState, float winW, float winH)
    {
        var result = new List<RitualReward>();
        var uiRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) return result;
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;

        // 1) Confirm the shop is open + find a signature text element. BFS the VISIBLE tree (invisible
        //    subtrees pruned → cheap); the signature only renders while the tribute shop is up.
        var signatures = new List<(nint Element, bool War)>();
        var queue = new Queue<nint>(); queue.Enqueue(uiRoot);
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < 20000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != uiRoot) continue;             // prune invisible subtree
            if (ChildSpan(el, out var f, out var nn))
                for (long k = 0; k < nn; k++) queue.Enqueue(Ptr(f + (nint)(k * 8)));
            var text = ReadStdWString(el + Poe2.UiElement.Text).Trim();
            if (signatures.Count < 8 && IsRewardWindowSignature(text)) signatures.Add((el, IsWarRewardSignature(text)));
        }
        if (signatures.Count == 0) return result;   // shop closed

        // 2) Walk UP from the signature element; at each ancestor look among its DIRECT children for the
        //    reward grid (a container of item-slot tiles). Grid + signature share the shop-window ancestor;
        //    the flask bar — the only other multi-slot item grid — is NOT under that window, so it's excluded.
        nint grid = 0;
        foreach (var (signature, _) in signatures)
        {
            var cur = signature;
            for (var up = 0; up < 8 && cur != 0 && cur != uiRoot && grid == 0; up++)
            {
                grid = FindRewardGrid(cur, minimumItems: 2);
                cur = Ptr(cur + Poe2.UiElement.Parent);
            }
            if (grid != 0) break;
        }
        // An exact War Spoils/Provisions title also permits a single reward, but only after the
        // multi-item search has failed. Preserve the stronger Ritual grid signature.
        if (grid == 0)
            foreach (var (signature, war) in signatures)
            {
                if (!war) continue;
                var cur = signature;
                for (var up = 0; up < 8 && cur != 0 && cur != uiRoot && grid == 0; up++)
                {
                    grid = FindRewardGrid(cur, minimumItems: 1);
                    cur = Ptr(cur + Poe2.UiElement.Parent);
                }
                if (grid != 0) break;
            }
        if (grid == 0 || !ChildSpan(grid, out var gf, out var gn)) return result;

        // 3) Read each tile's validated item entity → identity, and its live screen rect.
        for (long i = 0; i < gn; i++)
        {
            var tile = Ptr(gf + (nint)(i * 8));
            var item = TileItem(tile);
            if (item == 0) continue;
            var (rarity, art, identified, name) = ReadIdentityFromItem(item);
            if (!TryUiElementRect(tile, winW, winH, out var x, out var y, out var w, out var h)) continue;
            var stack = 1;
            var stackComponent = ResolveComponent(item, "Stack");
            if (stackComponent != 0 && _reader.TryReadStruct<int>(stackComponent + Poe2.StackComponent.Count, out var count) && count is > 1 and <= 1000000)
                stack = count;
            result.Add(new RitualReward(rarity, art, name, identified, x, y, w, h, stack));
        }
        return result;
    }

    // Ritual signatures cover English and the official zh-TW client strings (see RitualShopSignatures).
    private static bool IsRewardWindowSignature(string text) =>
        (text.Length >= 4 && ContainsAny(text, RitualShopSignatures)) ||
        IsWarRewardSignature(text);

    private static bool IsWarRewardSignature(string text) =>
        string.Equals(text, "War Spoils", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(text, "War Provisions", StringComparison.OrdinalIgnoreCase);

    /// <summary>A reward-grid container among <paramref name="parent"/>'s DIRECT children: the child whose
    /// own children are mostly item-slot tiles. Returns the best validated grid or 0.</summary>
    private nint FindRewardGrid(nint parent, int minimumItems)
    {
        if (!ChildSpan(parent, out var first, out var n)) return 0;
        nint best = 0; var bestItems = 0;
        void CheckCandidate(nint candidate)
        {
            if (!ChildSpan(candidate, out var cf, out var cn) || cn is < 1 or > 128 ||
                !_reader.TryReadStruct<uint>(candidate + Poe2.UiElement.Flags, out var flags) ||
                (flags & (1u << Poe2.UiElement.FlagVisibleBit)) == 0) return;
            var items = 0;
            for (long k = 0; k < cn; k++) if (TileItem(Ptr(cf + (nint)(k * 8))) != 0) items++;
            if (items >= minimumItems && items > bestItems && items * 2 >= cn) { best = candidate; bestItems = items; }
        }
        for (long i = 0; i < Math.Min(n, 256); i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            CheckCandidate(child);
        }
        if (best != 0) return best;
        for (long i = 0; i < Math.Min(n, 256); i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (!ChildSpan(child, out var children, out var childCount)) continue;
            for (long j = 0; j < Math.Min(childCount, 128); j++) CheckCandidate(Ptr(children + (nint)(j * 8)));
        }
        return best;
    }

    /// <summary>The item Entity held by an item-slot tile, or 0 when empty / not an item element
    /// (validated by requiring a RenderItem component).</summary>
    private nint TileItem(nint tile)
    {
        if (tile == 0) return 0;
        var item = Ptr(tile + Poe2.Ritual.TileSlotItem);
        if (item != 0 && ResolveComponent(item, "RenderItem") != 0) return item;
        item = Ptr(tile + Poe2.Ritual.AlternateTileSlotItem);
        return item != 0 && ResolveComponent(item, "RenderItem") != 0 ? item : 0;
    }

    private bool ChildSpan(nint el, out nint first, out long n)
    {
        first = Ptr(el + Poe2.UiElement.Children); n = 0;
        if (first == 0) return false;
        if (!_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        n = ((long)last - (long)first) / 8;
        return n is > 0 and <= 4000;
    }

    /// <summary>BFS the world-anchored ground-label layer (the <c>ItemsOnGroundLabelElement</c>, resolved by
    /// <see cref="ResolveGroundLabelContainer"/>) for VISIBLE, text-bearing elements and return each one's
    /// address + the FIRST LINE of its text. <b>Scoped to that container's subtree</b> — NOT the whole UI
    /// tree — so a value chip can only land on a real on-ground loot tag, never on an unrelated panel
    /// (stash/vendor/reward) whose text happens to match a priced item name. Invisible subtrees are PRUNED.
    /// The caller matches each first line to a priced item by NAME (a loot tag's text IS the item name, so no
    /// item-entity link is needed) and reads the live rect via <see cref="TryUiElementRect"/>. Empty when not
    /// in game or no items are on the ground. <c>Full</c> = the whole text (a rare's base is on line 2). Bounded by <paramref name="maxNodes"/>. Allocates a fresh
    /// list/queue/set per call → meant to run THROTTLED on the world thread, not per frame.</summary>
    public List<(nint El, string Text)> ScanLootLabels(nint inGameState, int maxNodes = 20000) =>
        ScanLootLabelsWithBase(inGameState, maxNodes).Select(label => (label.El, label.Text)).ToList();

    /// <summary>Loot tags with their first line (the item name), the second line (base type, when shown) and
    /// the whole text as the game writes it.</summary>
    public List<(nint El, string Text, string? BaseType, string Full)> ScanLootLabelsWithBase(nint inGameState, int maxNodes = 20000)
    {
        var result = new List<(nint, string, string?, string)>();
        var container = ResolveGroundLabelContainer(inGameState);
        if (container == 0) return result;
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;

        var queue = new Queue<nint>(); queue.Enqueue(container);
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != container) continue;   // prune the invisible subtree (container always descended)

            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last))
            {
                var n = ((long)last - (long)first) / 8;
                if (n is > 0 and <= 8192)
                    for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }

            var text = ReadStdWString(el + Poe2.UiElement.Text);
            if (text.Length < 2) continue;
            var nl = text.IndexOf('\n');
            var firstLine = (nl >= 0 ? text[..nl] : text).Trim();
            if (firstLine.Length < 2) continue;
            string? baseType = null;
            if (nl >= 0)
            {
                var remainder = text.AsSpan(nl + 1);
                var next = remainder.IndexOf('\n');
                var line = (next >= 0 ? remainder[..next] : remainder).Trim();
                if (line.Length >= 2) baseType = line.ToString();
            }
            result.Add((el, firstLine, baseType, text));
        }
        return result;
    }

    /// <summary>Identity + slot box for the item under the cursor in ANY item UI (inventory, stash, vendor).
    /// <see cref="Item"/> is the item entity; <see cref="Rarity"/>/<see cref="Art"/>/<see cref="Identified"/>/
    /// <see cref="Name"/> are its price identity (uniques key off Art, everything else off the base Name),
    /// <see cref="Stack"/> is the stack size (1 when not a stack). <see cref="BoxX"/>..<see cref="BoxH"/> are
    /// the hovered item SLOT's screen rect — the overlay anchors its price chip to the icon. (We anchor to the
    /// item, not the game tooltip: the tooltip is hosted behind invisible containers whose rect math we can't
    /// reproduce reliably, so it mislocated the chip. The slot rect is computed by the same projection as every
    /// other UI element and is dependable.)</summary>
    public readonly record struct HoveredItem(nint Item, Rarity Rarity, string? Art, bool Identified,
        string? Name, int Stack, float BoxX, float BoxY, float BoxW, float BoxH);

    /// <summary>Read the item currently under the cursor in an item UI (inventory/stash/vendor/reward): the
    /// innermost VISIBLE UiElement whose screen rect holds the cursor and that carries an item entity at
    /// <see cref="Poe2.Ritual.TileSlotItem"/>. Reads its
    /// identity (<see cref="ReadIdentityFromItem"/>) + stack count and returns the slot's screen rect for the
    /// overlay to anchor a price chip to. Returns null when nothing item-like is hovered. One pruned visible-
    /// tree walk (invisible subtrees skipped; per element just item-slot reads, rects only for item slots) —
    /// meant to run THROTTLED on the world thread. <paramref name="curX"/>/<paramref name="curY"/> are
    /// overlay-client pixels (TryUiElementRect space).</summary>
    public HoveredItem? ReadHoveredItem(nint inGameState, float winW, float winH, float curX, float curY, int maxNodes = 40000)
    {
        var uiRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) return null;
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;

        nint bestEl = 0, bestItem = 0; var bestArea = float.MaxValue;

        var queue = new Queue<nint>(); queue.Enqueue(uiRoot);
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != uiRoot) continue;   // prune invisible subtree
            if (ChildSpan(el, out var f, out var nn))
                for (long k = 0; k < nn; k++) queue.Enqueue(Ptr(f + (nint)(k * 8)));
            if (el == uiRoot) continue;

            // Item slot? (+0x4E0 → item entity, validated by a RenderItem component.) Keep the SMALLEST
            // cursor-containing slot (the innermost — grids nest the slot inside panel elements).
            var it = TileItem(el);
            if (it != 0
                && TryUiElementRect(el, winW, winH, out var rx, out var ry, out var rw, out var rh)
                && curX >= rx && curX <= rx + rw && curY >= ry && curY <= ry + rh)
            {
                var area = rw * rh;
                if (area < bestArea) { bestArea = area; bestEl = el; bestItem = it; }
            }
        }

        if (bestItem == 0) return null;
        var (rarity, art, identified, name) = ReadIdentityFromItem(bestItem);
        var stackComp = ResolveComponent(bestItem, "Stack");
        var stack = 0; if (stackComp != 0) _reader.TryReadStruct<int>(stackComp + Poe2.StackComponent.Count, out stack);

        TryUiElementRect(bestEl, winW, winH, out var bx, out var by, out var bw, out var bh);
        return new HoveredItem(bestItem, rarity, art, identified, name, stack, bx, by, bw, bh);
    }

    /// <summary>The world Entity currently under the cursor (monsters/NPCs/doodads/ground items included), or
    /// 0 when nothing — or only UI — is hovered. Resolves the community hover chain off InGameState (three
    /// pointer hops, see <see cref="Poe2Offsets.MouseOver"/>); validated live 2026-06-29. Cheap enough for the
    /// render loop. Pair with <see cref="ReadItemIdentity"/> / component reads to identify whatever's hovered.</summary>
    public nint MouseOverEntity(nint inGameState)
    {
        if (inGameState == 0) return 0;
        var host = Ptr(inGameState + Poe2.MouseOver.HostFromInGameState);
        if (host == 0) return 0;
        var sub = Ptr(host + Poe2.MouseOver.SubFromHost);
        if (sub == 0) return 0;
        return Ptr(sub + Poe2.MouseOver.EntityFromSub);
    }

    /// <summary>Resolve the world-anchored ground-label container (the <c>ItemsOnGroundLabelElement</c>) by a
    /// FLAGS-FINGERPRINT walk with backtracking from GameUi (<c>InGameState+0x300</c>), mirroring
    /// <see cref="Poe2Runeforge"/>'s panel resolution — child indices drift per patch, the Flags "role" bits
    /// don't, so each hop matches <c>(flags &amp; ~visibleBit) == fingerprint</c> and keeps whichever branch
    /// bottoms out at the labels container. The container persists per area but its children populate/empty
    /// as items drop/are looted, so a fresh walk every (throttled) scan self-heals. Returns 0 when the path
    /// can't be matched (not in game / layout changed). See <see cref="Poe2Offsets.GroundLabels"/>.</summary>
    public nint ResolveGroundLabelContainer(nint inGameState)
    {
        var gameUi = Ptr(inGameState + Poe2.InGameState.UiRoot);
        return gameUi == 0 ? 0 : WalkGroundLabels(gameUi, 0);
    }

    private nint WalkGroundLabels(nint parent, int step)
    {
        var fps = Poe2.GroundLabels.ContainerFlagFingerprints;
        const uint visibleMask = 1u << Poe2.UiElement.FlagVisibleBit;
        if (step == fps.Length) return parent;             // matched the full fingerprint path → container
        if (!ChildSpan(parent, out var first, out var n)) return 0;
        var target = fps[step] & ~visibleMask;
        for (long i = 0; i < n; i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (child == 0) continue;
            if (!_reader.TryReadStruct<uint>(child + Poe2.UiElement.Flags, out var flags)) continue;
            if ((flags & ~visibleMask) != target) continue;
            var deeper = WalkGroundLabels(child, step + 1);
            if (deeper != 0) return deeper;
        }
        return 0;
    }

    // ── internals ───────────────────────────────────────────────────────────

    /// <summary>RENDER-RATE live read of one already-known monster's world position + HP, reusing the
    /// component addresses cached by the last <see cref="Entities"/> walk (no component re-resolve, no map
    /// re-enumeration). This is what lets HP bars track a moving monster smoothly at the full frame rate
    /// while the expensive entity enumeration stays at world rate. Two tiny reads (12-byte position, 8-byte
    /// vital). Returns false if the entity isn't in the current area's cache or the position read fails.</summary>
    public bool TryLiveBar(nint entity, out Vector3 world, out int hpCur, out int hpMax)
    {
        world = default; hpCur = 0; hpMax = 0;
        if (!_renderAddr.TryGetValue(entity, out var render) || render == 0) return false;
        if (!_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out world)) return false;
        if (_lifeAddr.TryGetValue(entity, out var life) && life != 0
            && _reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) { hpCur = v.Current; hpMax = v.Max; }
        return true;
    }

    /// <summary>The Render + Life component addresses cached for <paramref name="entity"/> by the most
    /// recent <see cref="Entities"/> walk (0 when not resolved). Lets the world thread CAPTURE these into
    /// an HP-bar spec so the RENDER thread can read the bar's live pos/HP via <see cref="TryLiveBarAt"/>
    /// on its OWN reader stack — no shared per-entity cache between threads. Returns false if no Render.</summary>
    public bool TryBarComponents(nint entity, out nint render, out nint life)
    {
        render = _renderAddr.GetValueOrDefault(entity);
        life = _lifeAddr.GetValueOrDefault(entity);
        return render != 0;
    }

    /// <summary>RENDER-RATE bar read from EXPLICIT component addresses (captured off the world thread's
    /// <see cref="Entities"/> walk via <see cref="TryBarComponents"/>), using THIS instance's reader +
    /// resolved Health offset. Touches no per-entity cache, so a render-thread <see cref="Poe2Live"/> can
    /// drive HP bars without sharing state with the world-thread instance. <paramref name="render"/> must
    /// be non-zero. Returns false on a failed position read.</summary>
    public bool TryLiveBarAt(nint render, nint life, out Vector3 world, out int hpCur, out int hpMax)
    {
        world = default; hpCur = 0; hpMax = 0;
        if (render == 0 || !_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out world)) return false;
        if (life != 0 && _reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) { hpCur = v.Current; hpMax = v.Max; }
        return true;
    }

    private Vector3? EntityWorld(nint entity)
    {
        if (!_renderAddr.TryGetValue(entity, out var render))
        {
            render = ResolveComponent(entity, "Render");
            _renderAddr[entity] = render; // cache even if 0, to avoid re-walking
        }
        if (render == 0) return null;
        if (!_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out var w)) return null;
        return w;
    }

    private System.Numerics.Vector2? EntityGrid(nint entity)
        => EntityWorld(entity) is { } w ? new System.Numerics.Vector2(w.X / Poe2.WorldToGridRatio, w.Y / Poe2.WorldToGridRatio) : null;

    /// <summary>Chest opened state. The 2026-06-06 patch INVERTED this flag: Chest +0x168 is now 0
    /// while closed/openable and non-zero once opened/used (was the reverse). Validated live by diffing
    /// one rare chest closed-vs-opened — only +0x168 flipped (0→1; loot/interaction pointers nulled).
    /// A read failure returns not-opened (i.e. shows the chest): for chests, over-showing is far safer
    /// than silently hiding a real one — which is exactly the bug this flip caused.</summary>
    private bool ReadChestOpened(nint entity)
    {
        if (!_chestAddr.TryGetValue(entity, out var c)) { c = ResolveComponent(entity, "Chest"); _chestAddr[entity] = c; }
        if (c == 0) return false;
        return _reader.TryReadStruct<byte>(c + Poe2.ChestComponent.OpenState, out var b) && b != 0;
    }

    public byte? ReadShrineUsedState(nint entity)
    {
        if (!_shrineAddr.TryGetValue(entity, out var shrine))
            _shrineAddr[entity] = shrine = ResolveComponent(entity, "Shrine");
        // Only a verified consumed byte suppresses an objective; ambiguous or unreadable data stays visible.
        return shrine != 0 && _reader.TryReadStruct<byte>(shrine + Poe2.ShrineComponent.IsUsed, out var used) ? used : null;
    }

    /// <summary>WorldToScreen matrix (16 floats, row-major). Null if unavailable.</summary>
    public float[]? CameraMatrix(nint inGameState)
    {
        var cam = Ptr(inGameState + Poe2.InGameState.Camera);
        if (cam == 0) return null;
        // Reuse the buffers — this runs every render frame; the result is consumed synchronously.
        if (_reader.TryReadBytes(cam + Poe2.Camera.WorldToScreenMatrix, _camBytes) != 64) return null;
        System.Buffer.BlockCopy(_camBytes, 0, _camMatrix, 0, 64);
        return _camMatrix;
    }

    private EntityCategory Categorize(nint entity)
    {
        if (_category.TryGetValue(entity, out var c)) return c;
        var meta = ReadMetadata(entity);
        _meta[entity] = meta;
        c = CategoryForMetadata(meta);
        _category[entity] = c;
        return c;
    }

    private static EntityCategory CategoryForMetadata(string meta) => meta switch
        {
            // NPCs FIRST: friendly NPCs (Alva, vendors…) live under "Metadata/Monsters/NPC/…", so the
            // "/NPC/" check must precede "/Monsters/" or they'd be miscategorized as combat monsters
            // (and a Unique-rarity NPC would draw the enemy unique star). "/NPC/" is the NPC marker.
            _ when meta.Contains("/NPC/", StringComparison.Ordinal)         => EntityCategory.Npc,
            // Real combat monsters only — exclude on-death/aura effect carriers (MonsterMods),
            // player/ally summons, and invisible effect daemons. Those clutter the map and aren't
            // fight targets. (Friendly/hostile is applied at draw time via Positioned.Reaction.)
            _ when meta.Contains("/Monsters/", StringComparison.Ordinal) && IsNonCombat(meta) => EntityCategory.Other,
            _ when meta.Contains("/Monsters/", StringComparison.Ordinal)   => EntityCategory.Monster,
            _ when meta.Contains("/Characters/", StringComparison.Ordinal)  => EntityCategory.Player,
            // Real chests only — exclude breakable props (urns/vases/pots/etc.) under /Chests/.
            _ when meta.Contains("/Chests", StringComparison.Ordinal) && IsBreakableProp(meta) => EntityCategory.Other,
            _ when meta.Contains("/Chests", StringComparison.Ordinal)       => EntityCategory.Chest,
            _ when meta.Contains("Transition", StringComparison.Ordinal)    => EntityCategory.Transition,
            _ when meta.Contains("/Terrain/", StringComparison.Ordinal)     => EntityCategory.Object,
            _                                                              => EntityCategory.Other,
        };

    /// <summary>True for "/Chests/" entities that are destructible scenery (urns, vases, pots…) not loot chests.</summary>
    private static bool IsBreakableProp(string meta) =>
        meta.Contains("Urn", StringComparison.Ordinal) ||
        meta.Contains("Vase", StringComparison.Ordinal) ||
        meta.Contains("Pot", StringComparison.Ordinal) ||
        meta.Contains("Jar", StringComparison.Ordinal) ||
        meta.Contains("Sack", StringComparison.Ordinal) ||
        meta.Contains("Barrel", StringComparison.Ordinal) ||
        meta.Contains("Crate", StringComparison.Ordinal) ||
        meta.Contains("Debris", StringComparison.Ordinal) ||
        meta.Contains("Rubble", StringComparison.Ordinal) ||
        meta.Contains("Basket", StringComparison.Ordinal) ||
        meta.Contains("Coffin", StringComparison.Ordinal);

    /// <summary>True for "/Monsters/" entities that aren't real fight targets (effects / summons).</summary>
    private static bool IsNonCombat(string meta) =>
        meta.Contains("MonsterMods", StringComparison.Ordinal) ||
        meta.Contains("Summoned", StringComparison.Ordinal) ||
        meta.Contains("/Daemon/", StringComparison.Ordinal) ||
        meta.Contains("Invisible", StringComparison.Ordinal);

    /// <summary>Resolve a component address by name via EntityDetails → ComponentLookUp (StdBucket) → ComponentList.</summary>
    private nint ResolveComponent(nint entity, string name)
    {
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        if (details == 0) return 0;
        var lookup = Ptr(details + Poe2.EntityDetails.ComponentLookUpPtr);
        if (lookup == 0) return 0;
        if (!_reader.TryReadStruct<StdVector>(entity + Poe2.Entity.ComponentList, out var compList)) return 0;
        var compCount = ((long)compList.Last - (long)compList.First) / 8;
        if (compCount is <= 0 or > 256) return 0;

        var bFirst = Ptr(lookup + Poe2.ComponentLookUp.NameAndIndexBucket);
        if (!_reader.TryReadStruct<nint>(lookup + Poe2.ComponentLookUp.NameAndIndexBucket + 8, out var bLast)) return 0;
        var entries = ((long)bLast - (long)bFirst) / Poe2.ComponentLookUp.EntryStride;
        if (bFirst == 0 || entries is <= 0 or > 256) return 0;

        for (long i = 0; i < entries; i++)
        {
            var e = bFirst + (nint)(i * Poe2.ComponentLookUp.EntryStride);
            var namePtr = Ptr(e);
            if (!_reader.TryReadStruct<int>(e + 8, out var index)) continue;
            if (index < 0 || index >= compCount) continue;
            if (_reader.ReadStringUtf8(namePtr, 32) != name) continue;
            return Ptr(compList.First + (nint)(index * 8));
        }
        return 0;
    }

    /// <summary>Read an entity's metadata path: EntityDetails(+0x08) → name StdWString(+0x08).</summary>
    private string ReadMetadata(nint entity)
    {
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        if (details == 0) return string.Empty;
        return ReadStdWString(details + Poe2.EntityDetails.Name);
    }

    // Ritual reward-shop signature texts, English + the official zh-TW client strings (ClientStrings
    // RitualRewardWindowRemainingEncounters / TributeButtonText), so the shop is found on either client.
    // ("tribute to the king" is the historical substring; the full button text is "Offer Tribute to the King".)
    private static readonly System.Text.RegularExpressions.Regex[] RitualShopSignatures =
        GameLocale.UiTextPatterns("{0} Rituals Remaining")
            .Concat(GameLocale.UiTextPatterns("Offer Tribute to the King"))
            .Append(new System.Text.RegularExpressions.Regex("tribute to the king", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            // 1.0: the shop opens only after the last altar, and then the "Rituals Remaining" line is empty. Its
            // title and the tribute balance ("4,369 貢禮" / "4,369 Tribute") are still there.
            .Append(new System.Text.RegularExpressions.Regex(@"^\s*(恩賜之物|Favou?rs)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .Append(new System.Text.RegularExpressions.Regex(@"^\s*\d[\d,.]*\s*(貢禮|Tribute)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .ToArray();

    private static bool ContainsAny(string text, System.Text.RegularExpressions.Regex[] patterns)
    {
        foreach (var p in patterns) if (p.IsMatch(text)) return true;
        return false;
    }

    private string ReadStdWString(nint addr)
    {
        if (!_reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 1024) return string.Empty;
        if (len < 8) return _reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(addr);
        return ptr == 0 ? string.Empty : _reader.ReadStringUtf16(ptr, len);
    }

    /// <summary>Safe pointer read: 0 on failure or implausible (non-user-mode) value.</summary>
    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        var u = (ulong)p;
        return (u < 0x10000 || u > 0x7FFFFFFFFFFF) ? 0 : p;
    }
}
