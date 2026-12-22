using System.Linq;
using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;
using POE2Radar.Core;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Input;
using POE2Radar.Overlay.Items;
using POE2Radar.Overlay.Localization;
using POE2Radar.Overlay.Native;
using POE2Radar.Overlay.Navigation;
using POE2Radar.Overlay.Web;

namespace POE2Radar.Overlay;

/// <summary>
/// Drives the PoE2 radar: per-tick resolve chain → read player/entities/terrain/map → render.
/// Read-only. Render rate is configurable (RadarSettings.FpsCap, default 60 Hz; player blip tracks
/// live); the heavier entity/terrain walk runs at ~30 Hz. Projection scale/offset are tweakable live
/// via hotkeys for calibration.
/// </summary>
public sealed class RadarApp : IDisposable
{
    private const int WorldHz = 30;

    private readonly ProcessHandle _process;
    // Three INDEPENDENT reader stacks over the one shared ProcessHandle (ReadProcessMemory is itself
    // concurrency-safe; the per-instance buffers + caches in MemoryReader/Poe2Live are NOT). Each thread
    // owns its own so nothing mutable is shared: _live = world thread (entity/terrain/landmark walk),
    // _liveRender = render thread (player/vitals/camera/map + HP-bar live reads), _liveApi = HTTP thread
    // (tile-path scans). _atlas is internally locked, so it's shared across all three.
    private readonly MemoryReader _reader;        // world thread
    private readonly Poe2Live _live;              // world thread
    private readonly MemoryReader _readerRender;  // render thread
    private readonly Poe2Live _liveRender;        // render thread
    private readonly MemoryReader _readerApi;     // HTTP/API thread
    private readonly Poe2Live _liveApi;           // HTTP/API thread
    private readonly Poe2Atlas _atlas;
    private readonly Poe2Runeforge _runeforge;    // world thread (reads the rune-crafting reward panel)
    private readonly Pricing.BuildGuides _buildGuides;   // popular builds for the rare verdicts (dashboard button)
    private readonly Poe2CurrencyExchange _exchange; // world thread (reads the currency-exchange order book)
    private readonly Poe2Expedition _expedition;     // world thread (reads classic Expedition / Logbook encounters)
    private readonly ItemPanelScanner _itemPanels;
    private readonly AbyssMarkerMemory _abyssMarkers = new();
    private readonly OverlayWindow _window;
    private readonly OverlayRenderer _renderer;
    private readonly ApiServer _api;
    private readonly RadarSettings _settings;
    private readonly HiddenEntities _hidden;
    private readonly WatchedEntities _watched;
    private readonly LandmarkPatterns _landmarkPatterns;
    private readonly DisplayRules _displayRules;
    // Cached delegates for the per-frame RenderContext, so we don't allocate a method-group delegate +
    // closure every render frame. Bound once after _displayRules is constructed.
    private Func<Poe2Live.EntityDot, DisplayRule?>? _resolveEntity;
    private Func<string, DisplayRule?>? _resolveTileDraw;
    private readonly LandmarkStore _landmarkStore;
    private readonly ModCatalog _modCatalog;
    private readonly Pricing.PriceBook _priceBook;
    private int _landmarkGen;
    private int _displayRulesGen;
    private int _landmarkStoreGen;
    private int _appliedClusterGap;
    private string _appliedLeague = "";
    private nint _areaInstanceForApi;   // current AreaInstance, for the /api/tiles tile-path lookup
    private nint _inGameStateForApi;    // current InGameState, for the /api/atlas node read
    private volatile RadarState _state = RadarState.Empty;

    // ── Atlas overlay: live node highlights (takes precedence over the radar when the atlas is open). ──
    // The render-consumed outputs (open flag + marks + route) are published as ONE immutable record the
    // world thread swaps atomically and the render thread reads lock-free — same lock-free-snapshot idiom
    // as _world / _state below.
    // A route/marker point: the node's UiElement (so the render thread re-reads live RelativePos per frame →
    // smooth pan) PLUS the world-walk's baked position as a fallback when that read is rejected (stale/freed
    // element scrolled off-screen, or garbage) — without the fallback those bad reads streaked lines.
    private readonly record struct AtlasPoint(nint El, float Bx, float By);
    private sealed record AtlasAutoSpec(IReadOnlyList<AtlasPoint> Points, string? Color, int Hops);
    private sealed record AtlasRender(bool Open, IReadOnlyList<AtlasMark> Marks, AtlasPoint? Start, AtlasPoint? End, IReadOnlyList<AtlasPoint>? Route, AtlasPoint? Current, IReadOnlyList<AtlasAutoSpec> AutoRoutes)
    {
        public static readonly AtlasRender Closed = new(false, Array.Empty<AtlasMark>(), null, null, null, null, Array.Empty<AtlasAutoSpec>());
        public static readonly AtlasRender OpenWithoutNodes = Closed with { Open = true };
    }
    private int _atlasRulesVersion;
    private volatile AtlasRender _atlasRender = AtlasRender.Closed;
    private readonly List<AtlasMark> _atlasMarkFrame = new();   // render-thread scratch: marks with per-frame-fresh relPos
    private readonly Dictionary<nint, NumVec2?> _atlasPosCache = new();
    private long _atlasNextScan;
    private int _atlasLastRulesVersion;

    // ── Runeforge ("Runeshape Combinations") priced-reward labels: same lock-free published-record idiom.
    //    Built on the world thread (panel read + price lookup), read by the render thread. ──
    private sealed record RuneRender(bool Open, IReadOnlyList<RuneLabel> Labels)
    {
        public static readonly RuneRender Closed = new(false, Array.Empty<RuneLabel>());
    }
    private volatile RuneRender _runeRender = RuneRender.Closed;

    // ── Currency Exchange (Kalguur market) order-book depth: same lock-free published-record idiom as
    //    Runeforge. Built on the world thread (panel read + ladder aggregation), read by the render thread.
    //    ExchangeRow is defined in RenderContext.cs so the ctx can carry it directly. ──
    private sealed record ExchangeRender(bool Open, IReadOnlyList<ExchangeRow> Offered, IReadOnlyList<ExchangeRow> Wanted,
        string Summary, int HaveQty, string FillNote, float PanelX, float PanelY, bool Collapsed)
    {
        public static readonly ExchangeRender Closed = new(false, Array.Empty<ExchangeRow>(), Array.Empty<ExchangeRow>(), "", 0, "", 0f, 0f, false);
    }
    private volatile ExchangeRender _exchangeRender = ExchangeRender.Closed;
    private sealed record BattlefieldRender(uint AreaHash, BattlefieldAdvisor.Plan Plan);
    private volatile BattlefieldRender? _battlefieldRender;
    private long _nextBattlefieldRead;
    private uint _battlefieldArea;

    // ── Classic Expedition explosive path planner: lock-free snapshot + async genetic search runner. ──
    private readonly object _expLock = new();
    private volatile Poe2Expedition.Snapshot _expSnap = Poe2Expedition.Snapshot.None;
    private volatile ExpeditionPlanner.PlanResult? _expPlan;
    private CancellationTokenSource? _expCts;
    private volatile bool _expSearching;
    private volatile ExpeditionOverlayData? _expOverlay;
    private volatile uint _expAreaHash;
    private nint _expArea;
    private long _nextExpeditionRead;
    private Poe2Live.TerrainData? _expTerrain;
    private ExpeditionSettings? _expSettings;

    // ── Ritual tribute-shop priced-reward labels: same lock-free published-record idiom. Built on the world
    //    thread (read the 5 reward tiles' item entities + price each), drawn by the render thread on each tile.
    //    Tiles = every offered reward's rect, priced or not (hover test, see VisibleRitualLabels).
    private sealed record RitualRender(bool Open, IReadOnlyList<RitualLabel> Labels, IReadOnlyList<(float X, float Y, float W, float H)> Tiles)
    {
        public static readonly RitualRender Closed = new(false, Array.Empty<RitualLabel>(), Array.Empty<(float, float, float, float)>());
    }
    private volatile RitualRender _ritualRender = RitualRender.Closed;

    // ── Loot-tag value chips: the WORLD thread scans the visible UI tree for tag text, matches each to a
    //    priced item by name, and publishes a spec per match (the tag's UiElement address + value). The
    //    RENDER thread re-reads each element's LIVE screen rect (game-computed → smooth) and draws on it.
    //    Same lock-free published-record idiom as the runeforge/HP-bar pipelines. ──
    private readonly record struct LootTagSpec(nint El, string TagText, string Value, bool Highlight, uint Color = 0);
    private sealed record LootTagRender(IReadOnlyList<LootTagSpec> Specs)
    {
        public static readonly LootTagRender Empty = new(Array.Empty<LootTagSpec>());
    }
    private volatile LootTagRender _lootTags = LootTagRender.Empty;
    // Every loot tag on screen, priced or not, so our labels can keep clear of them (same idiom).
    private volatile IReadOnlyList<(nint El, string Text, string Full)> _groundTags = Array.Empty<(nint, string, string)>();
    private readonly List<GroundTag> _groundTagFrame = new();    // render-thread scratch (rebuilt per frame)
    private DateTime _nextLootScanUtc = DateTime.MinValue;        // world-thread scan throttle
    private const int LootScanThrottleMs = 200;                  // re-scan the UI tree ~5×/s (cheap, pruned)
    private readonly List<LootTagLabel> _lootTagFrame = new();   // render-thread scratch (rebuilt per frame)

    // ── Hover price: the item under the cursor in an item UI (inventory/stash/vendor). Scanned at world
    //    rate (cursor-in-rect walk → +0x4E0 item → price + the item SLOT rect), published as a spec the
    //    render thread draws as a value chip anchored to the item icon. Stacks get two lines: the stack
    //    TOTAL (Text) and the per-unit breakdown (Sub); Sub is empty for singles. ──
    private readonly record struct HoverPriceSpec(float BoxX, float BoxY, float BoxW, float BoxH,
        string Text, string Sub, bool Highlight, uint Color = 0);
    private sealed record HoverPriceRender(HoverPriceSpec Spec);  // reference wrapper (nullable struct can't be volatile)
    private readonly Pricing.PriceCheckHistory _priceChecks;     // rare prices learned from EE2 checks (world thread)
    private volatile HoverPriceRender? _hoverPrice;               // null = nothing priced under the cursor
    private DateTime _nextHoverScanUtc = DateTime.MinValue;
    // Stash value: fixed-price items of the stash tabs the game holds in memory (dashboard).
    private readonly Pricing.StashValuer _stash = new(Config.RadarSettings.ConfigDirectory);
    private Maps.MapRunTracker _mapRuns = null!;   // map bonuses, item rarity and drops per map (world thread)
    private long _mapRunsAt, _mapPanelAt;
    private const int HoverScanThrottleMs = 120;                 // ~8×/s (pruned visible-tree walk)
    private HoverPriceLabel? _hoverFrame;                        // render-thread scratch (this frame's bar, if any)

    // ── Runeshape monoliths (priced offered rewards, read off the in-world device — works area-wide,
    //    before the panel is opened). World-space markers; published per area-hash for the zone-load guard. ──
    private readonly RuneMonolithCatalog _monoCatalog = RuneMonolithCatalog.Instance;
    private sealed record MonolithRender(uint AreaHash, IReadOnlyList<MonolithMarker> Markers)
    {
        public static readonly MonolithRender Empty = new(0, Array.Empty<MonolithMarker>());
    }
    private volatile MonolithRender _monoRender = MonolithRender.Empty;

    private readonly object _atlasLock = new();
    private readonly HashSet<nint> _atlasSel = new();   // selected node element addresses (from the dashboard)
    private DateTime _nextInspectAt = DateTime.MinValue; // F10 hotkey debounce (render thread)
    private int _expHotkeyDown;
    // F10 route workflow (manual, no memory-marker dependency): 1st F10 sets START tile, 2nd sets END tile
    // (and routes between them through the connection graph), 3rd resets. Stored by GRID coord so they
    // survive pan/zoom and the tiles going off-screen. Written by F10 (render thread), read by UpdateAtlas
    // (world thread) — guarded by _atlasLock (nullable int-tuples aren't torn-read-safe).
    private (int X, int Y)? _atlasStartGrid;
    private (int X, int Y)? _atlasGoalGrid;
    private DateTime _atlasGoodAt = DateTime.MinValue; // last tick we read nodes — debounces transient misses (world)
    private long _lastAtlasSig;          // view+inputs signature — when unchanged, marks/route stay frozen (no arrow jitter)
    private bool _builtAtlasOnce;        // marks built at least once this atlas session (world)
    // Live atlas zoom (= canvas/node scale @ +0x130; 0.85 max-out … larger zoomed in). relPos is read
    // live (pan baked in) and the projection scales by this zoom, so rings track pan AND zoom.
    private volatile float _atlasZoom = 0.85f;
    private volatile UpdateChecker.Result? _update;   // GitHub version check (best-effort, set async at startup)
    // Atlas projection is derived live from the game window height (UIscale = winH/1600 × live zoom) in
    // AtlasProjection — resolution-correct, no calibration. (The 1080p reference: scale = (1080/1600)×0.85
    // ≈ 0.574 at max zoom-out, offset 0.)

    /// <summary>Directory holding the user config files (shared with <see cref="RadarSettings"/>).</summary>
    private static string ConfigDir => RadarSettings.ConfigDirectory;

    // ── World-thread working fields (written ONLY by the world tick; never read by the render thread —
    //    the render thread reads the published _world snapshot instead). ──
    private Thread? _worldThread;                           // the ~30 Hz background world loop (self-paced)
    private List<Poe2Live.EntityDot> _entities = new();     // world only
    // Monster HP-bar pipeline: the SPEC (style + which mobs get a bar + their component addresses) is
    // rebuilt at WORLD rate; _hpFrame (live position + HP) is rebuilt every RENDER frame from cheap per-mob
    // reads (via the spec's captured addresses) so bars track moving monsters smoothly without re-walking.
    private readonly record struct HpBarSpec(nint Entity, nint Render, nint Life, float Width, uint Fill, float BorderWidth, uint Border);
    private readonly List<HpBarTarget> _hpFrame = new();   // render-thread scratch (rebuilt per frame)
    // Ground-item label SPEC (world rate): the priced facts + the item's Render component address. Its
    // live world position is re-read every RENDER frame into _itemFrame so the label tracks smoothly
    // (dropped items bob, so a 30 Hz-sampled position aliases/jitters when projected at render rate —
    // same reason HP bars re-read per frame).
    private readonly record struct ItemLabelSpec(nint Render, string Name, string Value, bool Highlight, bool ShowName, uint Color = 0, string TagText = "");
    private readonly List<ItemLabel> _itemFrame = new();   // render-thread scratch (rebuilt per frame)
    private IReadOnlyList<Poe2Live.Landmark> _landmarks = Array.Empty<Poe2Live.Landmark>(); // world only
    private Poe2Live.TerrainData? _terrain;                 // world only
    private int _charLevel;                                 // world only (published in the snapshot)
    private nint _lastAreaInstance;                         // world only: terrain-cache invalidation + atlas anchor

    // ── Published lock-free snapshot: the world tick swaps this whole immutable record; the render thread
    //    reads it once per frame. Same idiom as _state / _atlasRender. ──
    private sealed record WorldSnapshot(
        bool InGame, uint AreaHash, int AreaLevel, string AreaCode, int CharLevel,
        IReadOnlyList<Poe2Live.EntityDot> Entities,
        IReadOnlyList<Poe2Live.Landmark> Landmarks,
        Poe2Live.TerrainData? Terrain,
        IReadOnlyList<HpBarSpec> HpSpecs,
        IReadOnlyList<ItemLabelSpec> ItemLabels,
        IReadOnlyList<SelectedPath> SelectedPaths,
        IReadOnlyList<LegendEntry> Legend,
        IReadOnlyList<string> SelectedSnapshot,
        CampaignMapMarkers? CampaignMarkers = null)
    {
        public static readonly WorldSnapshot Empty = new(
            false, 0, 0, "", 0, Array.Empty<Poe2Live.EntityDot>(), Array.Empty<Poe2Live.Landmark>(), null,
            Array.Empty<HpBarSpec>(), Array.Empty<ItemLabelSpec>(), Array.Empty<SelectedPath>(),
            Array.Empty<LegendEntry>(), Array.Empty<string>());
    }
    private volatile WorldSnapshot _world = WorldSnapshot.Empty;
    private NumVec2 _worldPlayer;          // the world tick's current player grid (for off-thread replans)
    private volatile float _worldMs, _renderMs;  // last world-pass / render-frame durations (ms) — /state timers
    private volatile float _fps;                  // measured render FPS (effective, over a rolling window) — /state
    private int _autoHz = 144;                     // detected refresh of the monitor the game is on (FpsCap=0 → auto; 144 = pre-detection fallback)
    private bool _autoHzLogged;                     // log the first successful detection (proves it read the monitor, not the fallback)
    private DateTime _nextHzCheckUtc = DateTime.MinValue;

    private uint _areaHash;        // render thread: live area hash (RadarState + zone-load draw gate)
    private nint _gameHwnd;
    private volatile bool _shutdown;

    // ── Auto-flask. Foreground + in-game gated; F8 master kill-switch.
    //    Flask keys are configurable in RadarSettings (LifeKey/ManaKey). ──
    private bool _autoFlask;                               // restored from settings in ctor; toggle with F8
    private readonly bool _inputEnabled;
    private DateTime _lifeFiredAt = DateTime.MinValue, _manaFiredAt = DateTime.MinValue;
    private DateTime _nextToggleAt = DateTime.MinValue;
    private DateTime _nextPathKeyAt = DateTime.MinValue;
    private DateTime _nextBrowserAt = DateTime.MinValue;
    private float _hpPct = 100f, _manaPct = 100f, _esPct = 100f;
    private string _flaskNote = "";
    private string _charName = "";   // render thread (RadarState.CharName); area code comes from the snapshot
    private nint _charNameFor;   // local-player ptr the cached _charName was read for (re-read only on change)
    private float[]? _cameraMatrix;

    // Render inputs rebuilt at world rate (30 Hz), not per render frame: they only change with the
    // selection / nav-target list. _overlayHadContent gates the present so we skip the (resolution-
    // proportional) UpdateLayeredWindow blit while PoE2 isn't foreground — but still push ONE blank
    // frame on focus-loss so a stale overlay never lingers over other apps.
    private List<string> _selectedSnapshot = new();
    private IReadOnlyList<LegendEntry> _legend = Array.Empty<LegendEntry>();
    private bool _overlayHadContent;

    // ── Phase 1: exploration fog + draw-only path guidance (all gated by RadarSettings flags). ──
    // Unified navigation targets: a single list built each world tick from BOTH terrain-tile
    // landmarks AND entity POIs (bosses, expedition, waypoints…), each addressed by a STABLE STRING
    // id ("t:<path>" / "e:<entityId>"). Multi-select: each selected target draws its OWN full A*
    // route in its OWN color (by selection-order slot). F6 adds the nearest not-yet-selected target;
    // F7 clears the whole selection; clicking a legend row toggles that target. Selection is capped
    // at the palette size so colors stay distinct (and per-tick planning stays bounded). On a zone
    // change the selection is cleared, then the persistent auto-nav patterns re-select matching
    // targets in the new zone.
    private const int AddNearestVk = 0x75; // F6
    private const int ClearPathsVk = 0x76; // F7
    private const int MaxSelectedTargets = 8; // == OverlayRenderer.PathPalette.Length
    // Background A* replanner (single reused PathPlanner on a worker thread) + one RouteTracker per
    // selected id. The tick thread does only CHEAP per-tick maintenance (cursor advance) and rebuilds
    // _selectedPaths from the trackers; the worker owns all A*. See BackgroundReplanner / RouteTracker.
    private readonly BackgroundReplanner _replanner = new();
    private long _routeRequestSequence;
    private readonly Dictionary<string, RouteTracker> _trackers = new(); // one per selected id; OWNED by the world thread
    // Built wholesale by the world tick; read by reference from the render thread (F6 add-nearest) and the
    // API thread (TargetLabel). volatile so those readers always see a fully-built list, never a torn one.
    private volatile List<NavTarget> _navTargets = new();                // unified targets, rebuilt each world tick
    // The ONLY state shared with the HTTP/API thread. Every read/iterate/mutate of _selectedIds is
    // done under _navLock (snapshot to a local, then work outside the lock). Trackers are reconciled
    // from this list on the tick thread only — mutators (in-game + API) just edit _selectedIds.
    private readonly object _navLock = new();
    private readonly List<string> _selectedIds = new();                  // selected target ids (order drives the color slot)
    private List<SelectedPath> _selectedPaths = new();                   // one route per selected target (from trackers)
    private bool _selectionCapWarned;                                    // log the "cap reached" notice once
    private nint _navTargetsArea = -1;                                   // AreaInstance the auto-nav was applied for
    // Per-instance nav memory: the nav selection for each AreaInstance hash, so returning to a zone
    // (e.g. after a town trip, which re-resolves a fresh AreaInstance) RESTORES what was selected
    // instead of clearing it. AreaHash is the stable per-instance id (same instance → same hash;
    // a re-rolled map → new hash → fresh auto-nav). In-session only and capped (LRU) so a long
    // session can't grow it unbounded. _selectionAreaHash is the hash _selectedIds belong to now.
    private readonly Dictionary<uint, (List<string> Ids, HashSet<string> TrackedSupplies, CampaignNavigationState Campaign)> _zoneSelections = new();
    private CampaignNavigationState _campaignNav = new();
    private readonly HashSet<string> _trackedSupplies = new();
    private readonly HashSet<NumVec2> _retiredSupplyEstimates = new();
    private readonly Dictionary<NumVec2, NumVec2> _supplyApproaches = new();
    private readonly List<uint> _zoneOrder = new();                      // insertion order, for LRU eviction
    private uint _selectionAreaHash;
    private const int MaxRememberedZones = 64;

    // ── Collapsible "POE2Radar" navigation menu widget state (drawn always-on; persisted corner). ──
    private bool _navMenuExpanded;                                       // dropdown open? (default collapsed)

    public void RequestShutdown() => _shutdown = true;

    public RadarApp(ProcessHandle process, MemoryReader reader, nint gameStateSlot, bool inputEnabled = true)
    {
        _process = process;
        _reader = reader;
        _settings = RadarSettings.Load();
        GameLocale.Language = _settings.Language;   // display language for game names + UI (before the tray/HUD exist)
        _inputEnabled = inputEnabled;
        _autoFlask = inputEnabled && _settings.AutoFlaskEnabled;
        Console.WriteLine($"Settings: {RadarSettings.FilePath}");
        Console.WriteLine($"Entity names: {EntityNameResolver.Shared.Count} mappings; zones: {ZoneGuide.Shared.Count}");
        _live = new Poe2Live(reader, gameStateSlot);
        // Independent reader stacks for the render + API threads (see the field declarations): each owns
        // its own MemoryReader/Poe2Live so the world walk, the render-frame reads, and the API tile scan
        // never share the non-thread-safe per-instance buffers/caches. All read the one shared handle.
        _readerRender = new MemoryReader(process);
        _liveRender = new Poe2Live(_readerRender, gameStateSlot);
        _readerApi = new MemoryReader(process);
        _liveApi = new Poe2Live(_readerApi, gameStateSlot);
        _atlas = new Poe2Atlas(reader);
        _runeforge = new Poe2Runeforge(reader);   // world-thread reader stack
        _exchange = new Poe2CurrencyExchange(reader); // world-thread reader stack (same as _runeforge)
        _expedition = new Poe2Expedition(reader);     // world-thread reader stack (classic Expedition / Logbooks)
        _itemPanels = new ItemPanelScanner(process, gameStateSlot);
        _window = OverlayWindow.Create();
        _renderer = new OverlayRenderer(_window);
        // Clicking a legend row toggles that landmark in the path selection. Purely local UI — the
        // click lands on our own overlay window (never forwarded to the game). See UpdateClickThrough.
        _window.OnClientClick = OnOverlayClick;
        _priceChecks = new Pricing.PriceCheckHistory(Path.Combine(ConfigDir, "price_checks.ndjson"),
            Pricing.PriceCheckHistory.DefaultEe2Path, name => _priceBook!.TryByName(name)?.Exalted);
        _buildGuides = new Pricing.BuildGuides(Path.Combine(ConfigDir, "build_guides.json"));
        _buildGuides.Changed += Pricing.RareItemScorer.UseGuides;
        _buildGuides.Load();
        _hidden = new HiddenEntities(Path.Combine(ConfigDir, "hidden_entities.json"));
        _watched = new WatchedEntities(Path.Combine(ConfigDir, "watched_entities.json"));
        _landmarkPatterns = new LandmarkPatterns(Path.Combine(ConfigDir, "landmark_patterns.json"));
        _live.CustomLandmarkMatch = TileLandmarkMatch; // surface tiles via landmark patterns + Tile rules
        _landmarkGen = _landmarkPatterns.Generation;
        _live.LandmarkClusterGap = _settings.LandmarkClusterGap;
        _appliedClusterGap = _settings.LandmarkClusterGap;
        // Unified display ruleset — single source of truth for the entity dot decision. On first run
        // (no display_rules.json) seed it from the legacy category styles + mechanics + watched rules
        // so behavior is identical; thereafter it's the authoritative, editable, ordered ruleset.
        _displayRules = new DisplayRules(Path.Combine(ConfigDir, "display_rules.json"));
        _resolveEntity = _displayRules.Resolve;
        _resolveTileDraw = p => _displayRules.ResolveTile(p, requireMatch: false);
        if (_displayRules.Count == 0)
        {
            _displayRules.Replace(DisplayRules.BuildDefault(
                _settings.Styles, _settings.ShowMonsters, _watched.All));
            Console.WriteLine($"Display rules: seeded {_displayRules.Count} from legacy config (first run).");
        }
        if (!_settings.SupplyEstimateRuleSeeded)
        {
            if (!_displayRules.All.Any(rule => rule.Match?.Contains(SupplyTerrain.Path, StringComparer.OrdinalIgnoreCase) == true))
                _displayRules.Add(DisplayRules.SupplyEstimateRule());
            _settings.SupplyEstimateRuleSeeded = true;
            _settings.Save();
        }
        if (!_settings.SupplyChestRuleSeeded)
        {
            var rules = _displayRules.All.ToList();
            var supply = DisplayRules.SupplyChestRule();
            if (!rules.Any(rule => string.Equals(rule.Name, supply.Name, StringComparison.OrdinalIgnoreCase) ||
                rule.Match?.Contains(Poe2Live.SupplyChestMetadata, StringComparer.OrdinalIgnoreCase) == true))
            {
                var fallback = rules.FindIndex(rule => !rule.Hide && rule.Match is not { Count: > 0 } &&
                    (rule.Categories is not { Count: > 0 } ||
                     rule.Categories.Contains("Chest", StringComparer.OrdinalIgnoreCase) ||
                     string.Equals(rule.Poi, "Yes", StringComparison.OrdinalIgnoreCase)));
                rules.Insert(fallback >= 0 ? fallback : rules.Count, supply);
                _displayRules.Replace(rules);
            }
            _settings.SupplyChestRuleSeeded = true;
            _settings.Save();
        }
        if (!_settings.SupplyChestPathMigrated)
        {
            var rules = _displayRules.All;
            var previousDefault = rules.FirstOrDefault(rule =>
                string.Equals(rule.Name, Poe2Live.SupplyChestName, StringComparison.OrdinalIgnoreCase) &&
                rule.Match is [var path] &&
                string.Equals(path, Poe2Live.SupplyChestMetadata, StringComparison.OrdinalIgnoreCase));
            if (previousDefault is not null)
            {
                previousDefault.Match = DisplayRules.SupplyChestRule().Match;
                _displayRules.Replace(rules);
            }
            _settings.SupplyChestPathMigrated = true;
            _settings.Save();
        }
        // One-time: fold any user landmark-tile patterns into Tile display rules (the unified system),
        // then clear the old config so it's retired and won't double-apply or re-migrate.
        if (_landmarkPatterns.All.Count > 0)
        {
            var rules = _displayRules.All.ToList();
            var seen = new HashSet<string>(
                rules.Where(r => r.Categories.Contains("Tile")).SelectMany(r => r.Match), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var lp in _landmarkPatterns.All)
            {
                if (!seen.Add(lp.Pattern)) continue;
                rules.Add(new DisplayRule
                {
                    Enabled = lp.Enabled, Name = string.IsNullOrWhiteSpace(lp.Label) ? lp.Pattern : lp.Label,
                    Categories = new() { "Tile" }, Match = new() { lp.Pattern },
                    Shape = "Diamond", Color = "#F259F2", Opacity = 1f, Size = 5f, Navigable = true,
                    Label = string.IsNullOrWhiteSpace(lp.Label) ? null : lp.Label,
                });
                added++;
            }
            if (added > 0) _displayRules.Replace(rules);
            foreach (var lp in _landmarkPatterns.All.ToList()) _landmarkPatterns.Remove(lp.Pattern);
            Console.WriteLine($"Migrated {added} landmark-tile pattern(s) into Tile display rules.");
        }
        // One-time: fold the old AutoNavPatterns list onto matching rules' Auto-path flag (a rule auto-
        // paths when one of its match terms overlaps a pattern), then retire the list. Preserves the
        // "auto-path to the expedition encounter on zone entry" default.
        if (_settings.AutoNavPatterns.Count > 0)
        {
            var rules = _displayRules.All.ToList();
            var pats = _settings.AutoNavPatterns;
            var changed = false;
            foreach (var r in rules)
            {
                if (r.Navigable) continue;
                if (r.Match.Any(m => pats.Any(p =>
                        m.Contains(p, StringComparison.OrdinalIgnoreCase) || p.Contains(m, StringComparison.OrdinalIgnoreCase))))
                { r.Navigable = true; changed = true; }
            }
            if (changed) _displayRules.Replace(rules);
            _settings.AutoNavPatterns = new(); _settings.Save();
            Console.WriteLine("Migrated auto-path patterns onto display rules' Auto-path flag.");
        }
        // One-time: seed a default rule that flags Abyss "Lightless" (Amanamu void) monsters — the
        // dangerous void-cloud mobs. Same idea as the community AmanamuVoidAlert plugin's PRIMARY detector:
        // match the monster's affix-mod ids (we read ObjectMagicProperties+Mods). Placed before the generic
        // "Monster · <rarity>" rules so it wins. Guarded by a seed flag so deleting it from the dashboard
        // sticks. NOTE: this matches on the affix-mod ids we read (+0x168); if the abyss faction mod proves
        // to live in the ModNames vector (+0x150) we don't currently read, this won't fire and we extend the
        // read — verify live via the dashboard Entities view on an Abyss monster.
        if (!_settings.AbyssRuleSeeded)
        {
            const string abyssRuleName = "Abyss Lightless (Void)";
            var rules = _displayRules.All.ToList();
            if (!rules.Any(r => string.Equals(r.Name, abyssRuleName, StringComparison.Ordinal)))
            {
                var idx = rules.FindIndex(r => r.Name.StartsWith("Monster ·", StringComparison.Ordinal));
                var abyssRule = new DisplayRule
                {
                    Name = abyssRuleName,
                    Categories = new() { "Monster" },
                    Mods = new() { "AbyssLightless", "LightlessWell", "Lightless" }, // affix-mod id terms (ANY-of)
                    Shape = "Exclamation", Color = "#B450FF", Opacity = 1f, Size = 6f, Label = "VOID",
                };
                if (idx >= 0) rules.Insert(idx, abyssRule); else rules.Add(abyssRule);
                _displayRules.Replace(rules);
                Console.WriteLine("Display rules: seeded default Abyss Lightless (Void) monster rule.");
            }
            _settings.AbyssRuleSeeded = true; _settings.Save();
        }
        // One-time: show abyss locations — a small dot per unopened crack segment, a labelled marker per open
        // pit (finished ones are dropped by "Hide completed encounters"). Lifts the old default that hid the
        // cracks, and renames the stock "Abyss Crack" rule, which really marks the "Jump In" entrance.
        if (!_settings.AbyssLocationsSeeded)
        {
            _hidden.Remove("AbyssCrack");
            var rules = _displayRules.All.ToList();
            foreach (var r in rules)
                if (r.Name == "Abyss Crack" && r.Match.Contains("AbyssJumpInteractable"))
                {
                    r.Name = "Abyss Entrance";
                    if (r.Label == "Abyss Crack") r.Label = "Abyss Entrance";
                }
            // After the state hides, before anything that could claim them (e.g. "Point of Interest").
            var at = rules.FindLastIndex(r => r.Hide) + 1;
            void Seed(DisplayRule rule) { if (!rules.Any(r => r.Name == rule.Name)) rules.Insert(at++, rule); }
            Seed(new DisplayRule { Name = "Abyss Pit", Match = new() { "Abyss/AbyssFinalNodeBase" }, Encounter = "Active", Shape = "Diamond", Color = "#5CFF8A", Size = 6f, Label = "Abyss Pit" });
            Seed(new DisplayRule { Name = "Abyss Crack", Match = new() { "Abyss/AbyssCrack" }, Encounter = "Active", Shape = "Circle", Color = "#5CFF8A", Opacity = 0.8f, Size = 2.2f });
            _displayRules.Replace(rules);
            _settings.AbyssLocationsSeeded = true; _settings.Save();
            Console.WriteLine("Display rules: seeded abyss crack/pit locations.");
        }
        // One-time: the way down to the Abyssal Depths is an AbyssSubAreaTransition, which the stock rule missed.
        if (!_settings.AbyssEntranceSeeded)
        {
            const string entrance = "AbyssSubAreaTransition";
            var rules = _displayRules.All.ToList();
            var rule = rules.Find(r => r.Name == "Abyss Entrance");
            if (rule == null)
                rules.Insert(rules.FindLastIndex(r => r.Hide) + 1, new DisplayRule { Name = "Abyss Entrance", Match = new() { entrance }, Shape = "Exclamation", Color = "#33CCCC", Size = 7f, Label = "Abyss Entrance" });
            else if (!rule.Match.Contains(entrance)) rule.Match.Add(entrance);
            _displayRules.Replace(rules);
            _settings.AbyssEntranceSeeded = true; _settings.Save();
        }
        // One-time: fold the built-in tracked-tile rules (WaygateDevice waygate, …) into existing configs.
        // Fresh configs already get these via DisplayRules.BuildDefault; this covers configs that predate them.
        // Additive + name-guarded so it never duplicates a rule and a user's deletion of one sticks.
        if (!_settings.BuiltInTileRulesSeeded)
        {
            var rules = _displayRules.All.ToList();
            var added = 0;
            foreach (var tile in DisplayRules.BuiltInTileRules())
            {
                if (rules.Any(r => string.Equals(r.Name, tile.Name, StringComparison.Ordinal))) continue;
                rules.Add(tile); added++;
            }
            if (added > 0)
            {
                _displayRules.Replace(rules);
                Console.WriteLine($"Display rules: seeded {added} built-in tracked-tile rule(s).");
            }
            _settings.BuiltInTileRulesSeeded = true; _settings.Save();
        }
        // Add disabled rarity styles and remove the legacy forced route on the untouched stock waygate.
        if (!_settings.CampaignRulesV1)
        {
            var rules = _displayRules.All.ToList();
            var changed = false;
            var index = rules.FindLastIndex(r => r.Categories?.Contains("Chest", StringComparer.OrdinalIgnoreCase) == true);
            if (index < 0) index = rules.Count - 1;
            foreach (var rarity in DisplayRules.ChestRarityRules(_settings.Styles))
            {
                if (rules.Any(r => string.Equals(r.Name, rarity.Name, StringComparison.OrdinalIgnoreCase) ||
                    (r.Categories?.Count == 1 && r.Categories.Contains("Chest", StringComparer.OrdinalIgnoreCase) && r.Rarity == rarity.Rarity))) continue;
                rules.Insert(++index, rarity);
                changed = true;
            }
            var waygate = rules.FirstOrDefault(r => r.Name == "WaygateDevice" && r.Navigable && r.Categories?.SequenceEqual(["Tile"]) == true &&
                r.Match?.SequenceEqual(["WaygateDevice"]) == true && r.Shape == "Eye" && string.Equals(r.Color, "#F2E55A", StringComparison.OrdinalIgnoreCase) &&
                r.Label == "WaygateDevice" && r.Size == 5f && r.Opacity == 1f);
            if (waygate != null) { waygate.Navigable = false; changed = true; }
            if (changed) _displayRules.Replace(rules);
            _settings.CampaignRulesV1 = true;
            _settings.Save();
        }
        // One-time (v2): apply the curated icon glyphs to the STOCK display rules. Names are matched
        // SEPARATOR-INSENSITIVELY (normalized to lowercase alphanumerics) because the stock names contain a
        // "·" whose code point didn't match a literal key in the v1 pass — silently skipping Monster·Unique
        // and the chests. Each entry only retouches a rule still on its OLD default shape, so user
        // customizations are preserved; idempotent (already-applied rules no longer match their old shape).
        if (!_settings.IconDefaultsApplied2)
        {
            static string Norm(string s)
            {
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }
            var iconMap = new Dictionary<string, (string from, string to)>(StringComparer.Ordinal)
            {
                ["monsterunique"]      = ("Star", "Skull"),
                ["monstermagic"]       = ("Diamond", "Fang"),
                ["monsterrare"]        = ("Triangle", "Claw"),
                ["player"]             = ("Circle", "Person"),
                ["npc"]                = ("Plus", "Chat"),
                ["chestrare"]          = ("Square", "Chest"),
                ["chestunique"]        = ("Square", "Crown"),
                ["transition"]         = ("Diamond", "Stairs"),
                ["pointofinterest"]    = ("Circle", "MapPin"),
                ["breach"]             = ("Diamond", "Portal"),
                ["essence"]            = ("Triangle", "Flask"),
                ["expedition"]         = ("Plus", "Flag"),
                ["strongbox"]          = ("Square", "Chest"),
                ["abysslightlessvoid"] = ("Diamond", "Exclamation"),
            };
            var rules = _displayRules.All.ToList();
            var changed = 0;
            foreach (var r in rules)
                if (iconMap.TryGetValue(Norm(r.Name), out var m) && string.Equals(r.Shape, m.from, StringComparison.OrdinalIgnoreCase))
                { r.Shape = m.to; changed++; }
            if (changed > 0) _displayRules.Replace(rules);
            _settings.IconDefaultsApplied = true; _settings.IconDefaultsApplied2 = true; _settings.Save();
            Console.WriteLine($"Display rules: applied curated icon glyphs to {changed} stock rule(s).");
        }
        // One-time cleanup: the legacy "watched" defaults were seeded as Diamond, (any)-category rules placed
        // BEFORE the mechanic rules, so they shadowed them (everything drew as a diamond) — and the bare
        // "Ritual"/"Breach"/"Essence" mechanic matches with no category gate tagged the leagues' MONSTERS.
        if (!_settings.RuleCleanupV1)
        {
            static bool AnyCat(DisplayRule r) => r.Categories is null or { Count: 0 };
            var rules = _displayRules.All.ToList();
            var before = rules.Count;
            // a) Drop the stale Diamond duplicates that shadow a mechanic rule (matched by their target path).
            var dupMatches = new[] { "LeagueRitual", "Expedition2/Expedition2Encounter", "StrongBoxes", "Metadata/Shrines/" };
            rules.RemoveAll(r => string.Equals(r.Shape, "Diamond", StringComparison.OrdinalIgnoreCase)
                && AnyCat(r) && r.Match is { Count: > 0 } && r.Match.Any(m => dupMatches.Contains(m)));
            // b) Gate the broad mechanic rules to the marker (Object/Other) so they never tag monsters.
            foreach (var r in rules)
                if (AnyCat(r) && (string.Equals(r.Name, "Ritual", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(r.Name, "Breach", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(r.Name, "Essence", StringComparison.OrdinalIgnoreCase)))
                    r.Categories = new List<string> { "Object", "Other" };
            // c) Reskin the remaining navigation-POI diamonds to sensible glyphs (only if still Diamond).
            var poiIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Waypoint"] = "MapPin", ["Checkpoint"] = "Flag", ["Entrance"] = "Stairs", ["Stash"] = "Chest",
                ["Portal"] = "Portal", ["Town Portal"] = "Portal", ["Quest Chest"] = "Chest", ["Quest Object"] = "Exclamation",
                ["Quest Marker"] = "Exclamation", ["Reforging Bench"] = "Coin", ["Crafting Bench"] = "Coin", ["Abyss Crack"] = "Exclamation", ["Abyss Entrance"] = "Exclamation",
            };
            foreach (var r in rules)
                if (string.Equals(r.Shape, "Diamond", StringComparison.OrdinalIgnoreCase) && poiIcons.TryGetValue(r.Name, out var ic))
                    r.Shape = ic;
            _displayRules.Replace(rules);
            _settings.RuleCleanupV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: cleanup removed {before - rules.Count} stale duplicate(s), gated mechanic rules, reskinned POIs.");
        }
        // One-time: give the non-monster mechanic/special rules a default in-game LABEL where they had none,
        // so their marker shows text (Expedition/Ritual/Breach already had labels from the legacy watched set;
        // Strongbox/Essence/Shrine/Transition/chests did not). Only fills an empty label (never overwrites).
        if (!_settings.MechanicLabelsV1)
        {
            static string Norm(string s)
            {
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }
            var labelMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["strongbox"] = "Strongbox", ["essence"] = "Essence", ["shrine"] = "Shrine",
                ["transition"] = "Transition", ["chestunique"] = "Unique Chest", ["chestrare"] = "Rare Chest",
            };
            var rules = _displayRules.All.ToList();
            var n = 0;
            foreach (var r in rules)
                if (string.IsNullOrEmpty(r.Label) && labelMap.TryGetValue(Norm(r.Name), out var lbl)) { r.Label = lbl; n++; }
            if (n > 0) _displayRules.Replace(rules);
            _settings.MechanicLabelsV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: added default labels to {n} non-monster rule(s).");
        }
        // One-time: broaden the ground-item categories from the old 4 to the full high-value set (now that
        // non-uniques actually price + draw). Only replaces the EXACT old default, so a custom set is kept.
        if (!_settings.GroundDefaultsV2)
        {
            var cur = _settings.GroundItems.Categories ?? new();
            var old = new HashSet<string>(new[] { "Uniques", "Runes", "Essences", "Currency" }, StringComparer.OrdinalIgnoreCase);
            if (cur.Count == old.Count && cur.All(old.Contains))
            {
                _settings.GroundItems.Categories = new GroundItemSettings().Categories; // the new broad default
                Console.WriteLine("Ground items: broadened category set to the full high-value default.");
            }
            _settings.GroundDefaultsV2 = true; _settings.Save();
        }
        if (!_settings.GroundForgemarksSeeded)
        {
            var categories = _settings.GroundItems.Categories;
            if (categories != null && categories.Contains("Currency", StringComparer.OrdinalIgnoreCase) &&
                !categories.Contains("Forgemarks", StringComparer.OrdinalIgnoreCase)) categories.Add("Forgemarks");
            _settings.GroundForgemarksSeeded = true;
            _settings.Save();
        }
        // One-time: bump monster Magic/Rare/Unique rule sizes — the Fang/Claw/Skull glyphs are far less
        // legible than the old flat shapes at the same radar size. Only retouches a rule still on its OLD
        // default size (within a small epsilon), so a size you've customized is preserved.
        if (!_settings.IconSizesV1)
        {
            static string Norm(string s)
            {
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }
            var sizeMap = new Dictionary<string, (float from, float to)>(StringComparer.Ordinal)
            {
                ["monstermagic"]  = (3.4f, 5.5f),
                ["monsterrare"]   = (5.5f, 7.5f),
                ["monsterunique"] = (6.5f, 8.0f),
            };
            var rules = _displayRules.All.ToList();
            var n = 0;
            foreach (var r in rules)
                if (sizeMap.TryGetValue(Norm(r.Name), out var m) && Math.Abs(r.Size - m.from) < 0.05f)
                { r.Size = m.to; n++; }
            if (n > 0) _displayRules.Replace(rules);
            _settings.IconSizesV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: bumped {n} monster icon size(s) for glyph legibility.");
        }
        _displayRulesGen = _displayRules.Generation;
        // User-editable overlay on the baked curated landmark table (the "Landmarks" tab). Inject its
        // lookup so the landmark scan honors user edits on top of the shipped community data.
        _landmarkStore = new LandmarkStore(Path.Combine(ConfigDir, "landmarks.json"));
        _live.CuratedLookup = _landmarkStore.Lookup;
        _live.LandmarkOverrideLookup = _landmarkStore.LookupOverride;
        _landmarkStoreGen = _landmarkStore.Generation;
        _modCatalog = new ModCatalog(Path.Combine(ConfigDir, "known_mods.json"));
        _priceBook = new Pricing.PriceBook(Path.Combine(ConfigDir, "price_cache.json"), _settings.GroundItems.League);
        _mapRuns = new Maps.MapRunTracker(ConfigDir, n => _priceBook.TryByName(n) is { } p
            ? new Maps.MapRunTracker.Priced(p.Name, p.Exalted, CategoryGroup(p.Category)) : null);
        Console.WriteLine($"Hidden entities: {_hidden.Count} pattern(s); display rules: {_displayRules.Count}; known mods: {_modCatalog.Count}");
        _api = new ApiServer(() => _state, _settings, GetNavSelection, ToggleNavTarget, ClearNavSelection,
                             _hidden, _displayRules, _landmarkStore, CurrentTilePaths, () => _modCatalog.All, PricesJson, AtlasJson, SetAtlasSelection,
                             SetAtlasHighlight, VersionJson, _settings.ApiPort, ExpeditionJson, HandleExpeditionAction, _buildGuides, LearnedPricesJson,
                             () => _stash.Summary(_priceBook, g => UiText.T(StashGroupLabel(CategoryGroup(g)))), StashAction,
                             days => _stash.History(days,
                                 n => _priceBook.TryByName(n) is { } p ? UiText.T(StashGroupLabel(CategoryGroup(p.Category))) : null,
                                 n => _priceBook.TryByName(n) is { } p ? GameLocale.ItemName(p.Name) : n),
                             MapStatsJson, id => _mapRuns.Delete(id),
                             () => _itemPanels.CurrentValues);
        try { _api.Start(); Console.WriteLine($"API on http://localhost:{_settings.ApiPort} (dashboard at /)"); }
        catch (Exception ex) { Console.Error.WriteLine($"API server disabled: {ex.Message}"); }
        Console.WriteLine("Hotkeys: F6=add nearest path target  F7=clear path targets  "
                          + "F8=auto-flask  F9=quit  F12=open dashboard");
        Console.WriteLine("         F10 (Atlas open) = inspect hovered tile (dumps map name + code + content"
                          + " to console for web-UI filters) and set route START->END (3rd press resets)");
        // Best-effort version check against GitHub (non-blocking; never fails startup).
        _ = Task.Run(async () =>
        {
            var u = await UpdateChecker.CheckAsync();
            _update = u;
            if (u.UpdateAvailable)
                Console.WriteLine($"\n*** UPDATE AVAILABLE: {u.Latest} — you have v{u.Current}. Download: {u.Url} ***\n");
            else
                Console.WriteLine($"POE2Radar v{u.Current}" + (u.Latest != null ? " (up to date)." : " (update check unavailable)."));
        });
    }

    /// <summary>API (/api/version): this build's version + the latest known on GitHub + a download URL.
    /// Lets the dashboard show an "update available" banner. Null-ish until the async check completes.</summary>
    /// <summary>PriceBook status for the dashboard ground-item panel.</summary>
    private object PricesJson() => new
    {
        loaded = _priceBook.IsLoaded,
        league = _priceBook.League,
        count = _priceBook.ItemCount,
        exPerDivine = _priceBook.ExPerDivine,
        exPerChaos = _priceBook.ExPerChaos,
        lastFetchUtc = _priceBook.LastFetchUtc,
        status = _priceBook.Status,
    };

    /// <summary>API (/api/maps): every recorded map and how each bonus goes together with the chosen figure.</summary>
    private object MapStatsJson(string metric, bool onlyComplete)
    {
        var (done, current) = _mapRuns.Runs;
        return Maps.MapStats.View(onlyComplete ? done.Where(r => r.Complete).ToArray() : done, current, metric,
            GameLocale.ItemName, c => GameLocale.AreaName(c) ?? c);
    }

    /// <summary>Feed the map recorder ten times a second (the panel and the rarity once).</summary>
    private void UpdateMapRuns(nint inGameState, nint areaInstance, nint localPlayer, string areaCode, int areaLevel)
    {
        var now = Environment.TickCount64;
        if (now < _mapRunsAt) return;
        _mapRunsAt = now + 100;
        var inMap = Maps.MapRunTracker.IsMap(areaCode);
        var slow = inMap && now >= _mapPanelAt;
        if (slow) _mapPanelAt = now + 1000;
        _mapRuns.Update(DateTime.UtcNow, areaInstance, areaCode, areaLevel, _priceBook.League ?? "", _priceBook.ExPerDivine,
            slow ? _live.ReadMapPanel(inGameState) : null,
            slow ? _mapRarity = _live.PlayerItemRarity(areaInstance, localPlayer) : _mapRarity,
            // Currency and the like have no rarity of their own; gear, waystones and tablets do and are left out.
            _entities.Where(e => e.ItemName is { Length: > 0 } && e.Rarity == Poe2Live.Rarity.NonMonster)
                .Select(e => new Maps.MapRunTracker.Drop(e.Id, e.ItemName!, e.ItemArt?.StartsWith("CoinPile", StringComparison.Ordinal) == true, e.Grid, () => _live.DroppedStack(e.Address))),
            _entities.Where(e => e.Category == Poe2Live.EntityCategory.Monster && e.HasLife && !e.IsFriendly)
                .Select(e => new Maps.MapRunTracker.Monster(e.Id, (int)e.Rarity, e.IsAlive)));
    }

    private int? _mapRarity;

    private void StashAction(string action)
    {
        if (action == "clear") _stash.Clear();
    }

    /// <summary>Dashboard label for a ground-item group key (English; UiText translates it).</summary>
    private static string StashGroupLabel(string group) => group switch
    {
        "Currency" => "Currency", "Runes" => "Runes", "SoulCores" => "Soul Cores", "Essences" => "Essences",
        "Fragments" => "Fragments", "UncutGems" => "Uncut Gems", "Delirium" => "Delirium", "Breach" => "Breach",
        "Ritual" => "Omens", "Abyss" => "Abyss", "Expedition" => "Expedition", "Verisium" => "Verisium",
        "Idols" => "Idols", "Gems" => "Lineage Gems", _ => "Other",
    };

    /// <summary>API (/api/learned): the most valuable mod combinations found in the user's own price checks.</summary>
    private object LearnedPricesJson() => new
    {
        items = _priceChecks.LiveItems,
        slots = _priceChecks.Combos.GroupBy(c => c.Slot).Select(g => new
        {
            slot = g.Key,
            combos = g.Select(c => new
            {
                mods = string.Join(" + ", c.Mods.Select(Pricing.RareItemScorer.FamilyText)), tiers = c.Band == 1 ? "T1–T2" : "T1–T4",
                price = _priceBook.Format(c.Ex), low = _priceBook.Format(c.Low), high = _priceBook.Format(c.High), count = c.Count,
                confidence = c.Confidence >= 0.6 ? "high confidence" : c.Confidence >= 0.3 ? "medium confidence" : "low confidence",
            }),
        }),
    };

    private object VersionJson()
    {
        var u = _update;
        return new
        {
            current = u?.Current ?? UpdateChecker.Current,
            latest = u?.Latest,
            updateAvailable = u?.UpdateAvailable ?? false,
            url = u?.Url ?? UpdateChecker.ReleasesPage,
        };
    }

    public void Run()
    {
        _gameHwnd = OverlayNative.FindWindowForProcess(_process.ProcessId);
        // The heavy world-rate walk runs on its OWN thread (Phase 3); the render loop below only does
        // fast per-frame reads + draw, so a slow world pass (big pack, zone load) never hitches frames.
        _worldThread = new Thread(WorldLoop) { IsBackground = true, Name = "POE2Radar.World" };
        _worldThread.Start();
        timeBeginPeriod(1);   // 1 ms timer resolution → the frame pacer below can actually hit FpsCap
        try
        {
            var frameSw = System.Diagnostics.Stopwatch.StartNew();
            var fpsSw = System.Diagnostics.Stopwatch.StartNew();
            var fpsFrames = 0;
            while (!_shutdown)
            {
                frameSw.Restart();
                if (_gameHwnd == 0) _gameHwnd = OverlayNative.FindWindowForProcess(_process.ProcessId);
                if (_gameHwnd != 0) _window.TrackGameWindow(_gameHwnd);
                if (!_window.PumpMessages()) break;
                Tick();

                // Effective render FPS over a rolling ~500 ms window (actual loop iterations/sec, after
                // pacing) — exposed via /state so we can verify we're truly hitting FpsCap, not just asking.
                if (++fpsFrames >= 1 && fpsSw.ElapsedMilliseconds >= 500)
                {
                    _fps = (float)(fpsFrames * 1000.0 / fpsSw.Elapsed.TotalMilliseconds);
                    fpsFrames = 0; fpsSw.Restart();
                }
                // Pace to the configured cap against ELAPSED time (incl. the Tick render cost), not a fixed
                // sleep on top of it — otherwise effective fps = 1000/(budget+renderMs), always below the cap.
                // FpsCap <= 0 means "auto-match the monitor the game is on" (re-detected ~1/s; logged on change).
                // Read live so dashboard edits apply immediately.
                int hz;
                if (_settings.FpsCap > 0) hz = Math.Clamp(_settings.FpsCap, 15, 360);
                else
                {
                    var nowHz = DateTime.UtcNow;
                    if (nowHz >= _nextHzCheckUtc)
                    {
                        _nextHzCheckUtc = nowHz.AddSeconds(1);
                        var det = DetectGameMonitorHz(_gameHwnd);
                        if (det > 0)
                        {
                            var clamped = Math.Clamp(det, 30, 360);
                            if (clamped != _autoHz || !_autoHzLogged)
                            {
                                _autoHz = clamped; _autoHzLogged = true;
                                Console.WriteLine($"Auto FPS cap: {_autoHz} Hz (game monitor refresh).");
                            }
                        }
                    }
                    hz = _autoHz;
                }
                var budgetMs = 1000.0 / hz;
                var remaining = budgetMs - frameSw.Elapsed.TotalMilliseconds;
                // Coarse-sleep most of the remainder (1 ms accurate now), then spin the last ~1.5 ms for a
                // tight, low-jitter frame interval — what high-refresh tracking needs.
                if (remaining > 2.0) Thread.Sleep((int)(remaining - 1.5));
                while (frameSw.Elapsed.TotalMilliseconds < budgetMs) Thread.SpinWait(64);
            }
        }
        finally { timeEndPeriod(1); }
    }

    /// <summary>The background world loop (~<see cref="WorldHz"/> Hz, adaptive): resolve the chain on its
    /// own reader stack and run <see cref="WorldTick"/>, then sleep the remainder of the frame budget. All
    /// heavy reads live here so the render thread is never blocked. Never throws out (a read failure mid
    /// zone-load just publishes nothing this pass).</summary>
    private void WorldLoop()
    {
        var sw = new System.Diagnostics.Stopwatch();
        var budgetMs = 1000 / WorldHz;
        while (!_shutdown)
        {
            sw.Restart();
            try
            {
                if (_live.TryResolve(out var inGameState, out var areaInstance, out var localPlayer))
                    WorldTick(inGameState, areaInstance, localPlayer);
                else
                    PublishEmptyWorld();
            }
            catch (Exception ex) { Console.Error.WriteLine($"World tick error: {ex.Message}"); }
            _worldMs = (float)sw.Elapsed.TotalMilliseconds;
            Thread.Sleep(Math.Max(1, budgetMs - (int)sw.ElapsedMilliseconds));
        }
    }

    /// <summary>Not in game: publish an empty world snapshot + closed atlas so the render thread draws no
    /// stale entities/route (the selection itself is left intact so a loading screen keeps it).</summary>
    private void PublishEmptyWorld()
    {
        if (!ReferenceEquals(_world, WorldSnapshot.Empty)) _world = WorldSnapshot.Empty;
        if (!ReferenceEquals(_atlasRender, AtlasRender.Closed))
        {
            _atlasRender = AtlasRender.Closed;
            _builtAtlasOnce = false; _lastAtlasSig = 0;
        }
        if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
        if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
        _battlefieldRender = null;
        _nextBattlefieldRead = 0;
        ResetExpedition();
        _abyssMarkers.Reset();
        if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
    }

    /// <summary>Read the open "Runeshape Combinations" panel (cheap when closed) and publish a priced label
    /// per visible reward (stack-total = unit × count, in Exalted, colored by value tier) for the renderer
    /// to draw on each row. Screen rects are scaled for the current game-window size. World thread.</summary>
    private void UpdateRuneforge(nint inGameState)
    {
        var cfg = _settings.GroundItems;   // shares the ground-item pricing toggle + league
        if (!cfg.Enabled || !_priceBook.IsLoaded)
        {
            if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
            return;
        }
        var rewards = _runeforge.ReadRewards(inGameState, _window.Width, _window.Height);
        if (!_settings.Monoliths.Enabled || !_runeforge.PanelOpen || rewards.Count == 0)
        {
            if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
            return;
        }
        var labels = new List<RuneLabel>(rewards.Count);
        foreach (var r in rewards)
        {
            if (_priceBook.TryByName(r.Name) is not { } pr) continue;     // unknown reward → no label
            var count = Math.Max(1, r.Count);
            var totalEx = pr.Exalted * count;
            // Show ONLY the value of the offer itself (full-stack value) — no "N×" count prefix, which
            // read confusingly next to the price (e.g. "2× greater chaos orbs" → just its value).
            var thin = pr.LowConfidence(cfg.MinSupply);
            var text = _priceBook.Format(totalEx) + (thin ? " ?" : "");
            // Value tier (absolute Exalted): ≥5 ex green, <0.5 ex dim red, else amber.
            var color = thin ? 0xFF9A9488u : totalEx >= 5.0 ? 0xFF66E066u : totalEx < 0.5 ? 0xFFE06666u : 0xFFE6C84Du;
            labels.Add(new RuneLabel(r.X, r.Y, r.W, r.H, text, ValueTierColor(totalEx, thin, color)));
        }
        _runeRender = new RuneRender(labels.Count > 0, labels);
    }

    /// <summary>Publish available stock and a whole-lot estimate using the game's I Want / I Have order.</summary>
    private void UpdateCurrencyExchange(nint inGameState)
    {
        var cfg = _settings.CurrencyExchange;
        if (!cfg.Enabled)
        {
            if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
            return;
        }
        var book = _exchange.Read(inGameState);
        if (!book.Open)
        {
            if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
            return;
        }

        // Learn the game's own market ratio for this pair: it overrides poe.ninja's (lagging) value in every
        // price label (ground, hover, monolith rewards) for the next 12 h.
        if (book.WantName is { } wantName && book.HaveName is { } haveName && book.MarketWant > 0 && book.MarketHave > 0
            && _priceBook.IsLoaded)
            _priceBook.ObserveMarket(wantName, haveName, book.MarketWant, book.MarketHave);

        var offered = ExchangeGuide.Ladder(book.Offered, reverse: false, 64);
        var wanted = ExchangeGuide.Ladder(book.Wanted, reverse: true, cfg.MaxRows);
        var summary = ExchangeGuide.Summary(offered, wanted);
        var haveQty = book.HaveQty;
        var fillNote = ExchangeGuide.Fill(offered, haveQty);
        // Limit only the visible rows. The user's display setting must not change fill estimates.
        var visibleRows = Math.Clamp(cfg.MaxRows, 1, 64);
        if (offered.Count > visibleRows) offered.RemoveRange(visibleRows, offered.Count - visibleRows);
        // Pin anchor: the exchange panel's screen rect (read live on its own element) so the renderer can
        // place the card at the panel's top-left. Falls back to (0,0) → renderer uses its default corner.
        float panelX = 0f, panelY = 0f;
        if (book.PanelAddr != 0 && _live.TryUiElementRect(book.PanelAddr, _window.Width, _window.Height, out var px, out var py, out _, out _))
        { panelX = px; panelY = py; }

        _exchangeRender = new ExchangeRender(true, offered, wanted, summary, haveQty, fillNote,
            panelX, panelY, _settings.CurrencyExchange.Collapsed);
    }

    /// <summary>Read the open ritual tribute shop (cheap when closed — gated on a shop-signature text element)
    /// and publish a priced value label per offered reward for the renderer to draw on each tile. Uniques
    /// price by 2D-art basename, everything else by base-type name (same rule as ground items). Shares the
    /// ground-item pricing toggle + league; has its own value floor. World thread.</summary>
    private void UpdateRitualRewards(nint inGameState)
    {
        var cfg = _settings.GroundItems;   // shares the ground-item pricing toggle + league + thresholds
        if (!cfg.Enabled || !_priceBook.IsLoaded)
        {
            if (!ReferenceEquals(_ritualRender, RitualRender.Closed)) _ritualRender = RitualRender.Closed;
            return;
        }
        var rewards = _live.ReadRitualRewards(inGameState, _window.Width, _window.Height);
        if (rewards.Count == 0)
        {
            if (!ReferenceEquals(_ritualRender, RitualRender.Closed)) _ritualRender = RitualRender.Closed;
            return;
        }
        var labels = new List<RitualLabel>(rewards.Count);
        foreach (var r in rewards)
        {
            // Uniques key off art (each has its own icon; an unID unique's name is hidden); everything else
            // keys off the base-type name (currency/omen tiers share one art). Same logic as BuildItemLabels.
            var pr = r.Rarity == Poe2Live.Rarity.Unique
                ? _priceBook.TryByArt(r.Art, r.Name)
                : (r.Name is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
            if (pr is not { } p) continue;                       // unknown reward → no label
            var total = p.Exalted * Math.Max(1, r.Stack);
            if (total < cfg.RitualMinEx) continue;               // below the user's altar floor
            var thin = p.LowConfidence(cfg.MinSupply);
            var text = _priceBook.Format(total) + (thin ? " ?" : "");
            // Value tier (absolute Exalted): ≥5 ex green, <0.5 ex dim red, else amber (same palette as runeforge).
            var color = thin ? 0xFF9A9488u : total >= 5.0 ? 0xFF66E066u : total < 0.5 ? 0xFFE06666u : 0xFFE6C84Du;
            // At or above the divine threshold: pulsing tile frame + large filled chip (cyan unless the tier palette
            // already gives it a jackpot colour).
            var jackpot = !thin && cfg.RitualJackpotMinDiv > 0 && _priceBook.ExPerDivine > 1
                && total >= cfg.RitualJackpotMinDiv * _priceBook.ExPerDivine;
            var tier = ValueTierColor(total, thin, color);
            if (jackpot && !cfg.UseCurrencyPriceTiers) tier = 0xFF00F0FFu;
            labels.Add(new RitualLabel(r.X, r.Y, r.W, r.H, jackpot ? "★ " + text : text, tier, total >= cfg.HighlightMinEx && !thin, jackpot));
        }
        _ritualRender = new RitualRender(labels.Count > 0, labels, rewards.ConvertAll(r => (r.X, r.Y, r.W, r.H)));
    }

    /// <summary>The altar labels to draw this frame. While a reward is hovered the game opens its tooltip over the
    /// neighbouring tiles (its tribute cost sits right next to the tile), and the tooltip's own rect can't be read
    /// reliably, so only the hovered tile keeps its label. Render thread, so it follows the cursor at once.</summary>
    private bool RitualLabelUnderCursor(RitualRender rit)
    {
        if (!rit.Open || !OverlayNative.GetCursorPos(out var pt)) return false;
        var (cx, cy) = ScreenToClientPoint(pt);
        foreach (var l in rit.Labels)
            if (cx >= l.X && cx < l.X + l.W && cy >= l.Y && cy < l.Y + l.H) return true;
        return false;
    }

    private IReadOnlyList<RitualLabel>? VisibleRitualLabels(RitualRender rit)
    {
        if (!rit.Open) return null;
        if (!OverlayNative.GetCursorPos(out var pt)) return rit.Labels;
        var (cx, cy) = ScreenToClientPoint(pt);
        foreach (var t in rit.Tiles)
            if (cx >= t.X && cx < t.X + t.W && cy >= t.Y && cy < t.Y + t.H)
                return rit.Labels.Where(l => l.X == t.X && l.Y == t.Y).ToList();
        return rit.Labels;
    }

    /// <summary>Scan the visible UI tree for loot-tag text (world thread, THROTTLED + invisible-subtree
    /// pruned, so it's cheap) and match each tag's first line to a priced item by NAME — the tag's text IS
    /// the item name, so no item-entity link is needed. Publishes a spec per match (the tag's UiElement
    /// address + formatted value + highlight); the render thread reads each element's LIVE screen rect
    /// (<see cref="Poe2Live.TryUiElementRect"/> → game-computed, smooth, perfectly aligned) and draws a value
    /// chip on it. Covers everything the game already names — currency, runes, essences, fragments, IDENTIFIED
    /// uniques — leaving only UNIDENTIFIED uniques (name hidden by the game) to the world-projected reveal in
    /// <see cref="BuildItemLabels"/>. Cheap no-op when disabled or between throttle windows.</summary>
    private void UpdateLootTags(nint inGameState)
    {
        var cfg = _settings.GroundItems;
        var enabled = cfg.Categories is { Count: > 0 }
            ? new HashSet<string>(cfg.Categories, StringComparer.OrdinalIgnoreCase) : null;
        var priced = cfg.AnchorValuesToTags && _priceBook.IsLoaded && enabled is not null;
        if (!cfg.Enabled)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            if (_groundTags.Count > 0) _groundTags = Array.Empty<(nint, string, string)>();
            return;
        }

        // ScanLootLabels grabs EVERY visible UI text element, including the open "Runeshape Combinations"
        // (monolith) reward panel rows ("3x Glassblower's Bauble"). Those would be priced at the UNIT value
        // (StripCount drops the "3x") and chipped on top of the runeforge stack-total chip — two overlapping
        // labels. While that panel is open you're interacting with it, not the ground, so suppress ground
        // tags (UpdateRuneforge ran earlier this tick, so PanelOpen is current).
        if (_runeforge.PanelOpen)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        var now = DateTime.UtcNow;
        if (now < _nextLootScanUtc) return;   // between scans: keep the last published specs (render re-reads rects live)
        _nextLootScanUtc = now.AddMilliseconds(LootScanThrottleMs);

        var tags = _live.ScanLootLabelsWithBase(inGameState);
        _groundTags = tags.Select(t => (t.El, t.Text, t.Full)).ToList();
        if (tags.Count == 0 || !priced)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        var specs = new List<LootTagSpec>();
        var seen = new HashSet<nint>();
        foreach (var (el, text, baseType, _) in tags)
        {
            if (!seen.Add(el)) continue;
            // The tag's text is the item name; stacks may read "5x Chaos Orb" — try the raw line, then the
            // count-stripped name. Uniques are indexed by name too, so identified-unique tags resolve here.
            var pr = _priceBook.TryByName(text, baseType) ?? _priceBook.TryByName(StripCount(text), baseType);
            if (pr is not { } p) continue;
            var group = CategoryGroup(p.Category);
            if (!enabled!.Contains(group)) continue;          // category group toggled off
            if (p.Exalted < GroundFloor(group)) continue;    // below this bucket's value floor
            var value = _priceBook.Format(p.Exalted);
            var thin = p.LowConfidence(cfg.MinSupply);
            if (thin) value += " ?";
            specs.Add(new LootTagSpec(el, text, value, p.Exalted >= cfg.HighlightMinEx && !thin, ValueTierColor(p.Exalted, thin)));
        }
        _lootTags = specs.Count > 0 ? new LootTagRender(specs) : LootTagRender.Empty;
    }

    /// <summary>Hover price: resolve the item under the cursor in any item UI (inventory/stash/vendor),
    /// price it (uniques by art — works on unidentified ones — everything else by base name), and publish a
    /// <see cref="HoverPriceSpec"/> the render thread anchors beside the game tooltip. Ignores the ground
    /// value floors/toggles (hovering is explicit intent). Stacks carry per-unit + total. Throttled + gated
    /// to PoE2 foreground; publishes null when nothing priceable is hovered. World thread.</summary>
    private void UpdateHoverPrice(nint inGameState)
    {
        var cfg = _settings.HoverPrice;
        var priceEnabled = cfg.Enabled && _priceBook.IsLoaded;
        if (!priceEnabled && !cfg.ShowItemInspection && !_settings.GroundItems.Rares.Enabled)
        {
            if (_hoverPrice != null) _hoverPrice = null;
            return;
        }
        var now = DateTime.UtcNow;
        if (now < _nextHoverScanUtc) return;
        _nextHoverScanUtc = now.AddMilliseconds(HoverScanThrottleMs);

        // Cursor in overlay-client pixels (same space as TryUiElementRect); only while PoE2 is foreground.
        if (GetForegroundWindow() != _gameHwnd || !OverlayNative.GetCursorPos(out var pt)) { _hoverPrice = null; return; }
        var (cx, cy) = ScreenToClientPoint(pt);
        var hov = _live.ReadHoveredItem(inGameState, _window.Width, _window.Height, cx, cy);
        if (hov is not { } h) { _hoverPrice = null; return; }

        // Identified magic/rare: no market price, so show the keep/sell verdict from mod tiers instead.
        var rares = _settings.GroundItems.Rares;
        if (rares.Enabled && h.Identified && h.Rarity is Poe2Live.Rarity.Magic or Poe2Live.Rarity.Rare)
        {
            var aff = _live.ReadItemAffixesOf(h.Item);
            if (aff.BaseMeta is { } hb && aff.Mods is { Length: > 0 } hm)
            {
                if (rares.LearnPrices) _priceChecks.NoteHover(hb, aff.ItemLevel, hm, h.Name);
                // Jewels and tablets aren't scored (no tier data): the player's own price checks are all we have.
                var scored = Pricing.RareItemScorer.Score(hb, hm, rares);
                var known = scored != null || !rares.LearnPrices ? null : _priceChecks.Lookup(hb, aff.ItemLevel, hm);
                var ninja = scored == null && h.Name is { Length: > 0 } tn ? _priceBook.TryByName(tn) : null;
                if (scored == null && known == null && ninja == null && rares.LearnPrices && hb.Contains("/Jewels/", StringComparison.Ordinal))
                {
                    _hoverPrice = new HoverPriceRender(new HoverPriceSpec(h.BoxX, h.BoxY, h.BoxW, h.BoxH,
                        UiText.T("No price yet"), UiText.T("Check it once in EE2"), false));
                    return;
                }
                // Neither (a tablet nobody checked): fall through to poe.ninja's price for its kind.
                if (scored != null || known != null)
                {
                    var verdict = scored ?? new Pricing.RareItemScorer.Verdict(known!.Value.Ex >= KeepBarEx(), 0, [], []);
                    var (worth, reason) = JudgeRare(hb, aff.ItemLevel, hm, verdict);
                    var head = UiText.T(worth ? "Worth keeping" : "Ordinary") + (reason.Length > 0 ? " · " + reason : "");
                    var hits = ninja is { } np ? string.Format(System.Globalization.CultureInfo.InvariantCulture, UiText.T("this kind {0}"), _priceBook.Format(np.Exalted))
                        : string.Join(" · ", verdict.Hits.Take(Math.Max(1, rares.MaxShownMods)));
                    _hoverPrice = new HoverPriceRender(new HoverPriceSpec(
                        h.BoxX, h.BoxY, h.BoxW, h.BoxH, head, hits, worth));
                    return;
                }
            }
        }

        // White base worth something at its item level (community sheet; poe.ninja doesn't price bases).
        if (h.Rarity == Poe2Live.Rarity.Normal && rares.ValuableBases)
        {
            var ilvl = _live.ReadItemAffixesOf(h.Item).ItemLevel;
            if (Pricing.BaseValueTable.Chaos(h.Name, ilvl) is { } hc)
            {
                _hoverPrice = new HoverPriceRender(new HoverPriceSpec(h.BoxX, h.BoxY, h.BoxW, h.BoxH,
                    BaseValueText(hc, ilvl), string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        UiText.T("price sheet {0}"), Pricing.BaseValueTable.AsOf), hc >= 15));
                return;
            }
        }

        // Uniques key off art (each has its own icon, and an unID unique's name is hidden); the rest off name.
        var isUnique = h.Rarity == Poe2Live.Rarity.Unique;
        var pr = !priceEnabled ? null : isUnique ? _priceBook.TryByArt(h.Art, h.Name)
                          : (h.Name is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
        var details = new List<string>(3);
        if (cfg.ShowItemInspection && h.Stack <= 1 && _live.InspectItem(h.Item, h.Identified) is { } inspection)
        {
            if (inspection.ItemLevel is { } level) details.Add($"ilvl {level}");
            if (inspection.SocketCount is { } sockets) details.Add($"{sockets} socket{(sockets == 1 ? "" : "s")}");
            var explicitCount = inspection.Affixes.Count(a => a.Kind == Poe2Live.AffixKind.Explicit);
            if (explicitCount > 0) details.Add($"{explicitCount} explicit mods");
        }
        if (pr is not { } p)
        {
            _hoverPrice = details.Count == 0 ? null : new HoverPriceRender(new HoverPriceSpec(
                h.BoxX, h.BoxY, h.BoxW, h.BoxH, h.Name ?? "Item", string.Join(" · ", details), false));
            return;
        }

        // Anchored to the item icon (small slot), so keep it to two short lines: the headline stack TOTAL,
        // and a per-unit breakdown beneath it for stacks (empty for singles). Both stay narrow so they line up.
        var stack = h.Stack > 1 ? h.Stack : 1;
        var text = _priceBook.Format(p.Exalted * stack);
        var sub = stack > 1 ? $"{stack} × {_priceBook.Format(p.Exalted)}" : string.Join(" · ", details);
        // Same low-listing "?" confidence flag as the ground overlay (shared MinQuantity threshold).
        var thin = p.LowConfidence(_settings.GroundItems.MinSupply);
        if (thin) text += " ?";
        if (thin)
        {
            var why = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                UiText.T(p.Category.StartsWith("Unique", StringComparison.Ordinal) ? "only {0} for sale" : "only {0} traded"), p.Supply);
            if (p.Supply >= 0) sub = sub.Length > 0 ? sub + " · " + why : why;
        }
        var highlight = p.Exalted * stack >= cfg.HighlightMinEx && !thin;

        // A rolled tablet's own price depends on its mods: say that this is only the price of its kind.
        if (p.Category == "PrecursorTablets" && h.Rarity is Poe2Live.Rarity.Magic or Poe2Live.Rarity.Rare)
        {
            text = string.Format(System.Globalization.CultureInfo.InvariantCulture, UiText.T("this kind {0}"), text);
            if (rares.LearnPrices && h.Identified) sub = UiText.T("Check it once in EE2");
        }

        _hoverPrice = new HoverPriceRender(new HoverPriceSpec(
            h.BoxX, h.BoxY, h.BoxW, h.BoxH, text, sub, highlight, ValueTierColor(p.Exalted * stack, thin)));
    }

    /// <summary>Final keep/sell call for a scored rare: the user's own price checks decide when this item was
    /// checked or ≥3 similar ones were; until then the build fit decides. Reason = price and/or builds.</summary>
    /// <summary>The "worth keeping" bar in Exalted: the Chaos bar when one is set, so it follows the Exalted price.</summary>
    private double KeepBarEx()
    {
        var rares = _settings.GroundItems.Rares;
        return rares.MinKeepChaos > 0 && _priceBook.ExPerChaos > 0 ? rares.MinKeepChaos * _priceBook.ExPerChaos : rares.MinKeepEx;
    }

    private (bool Worth, string Reason) JudgeRare(string baseMeta, int itemLevel, ItemModRoll[] mods, Pricing.RareItemScorer.Verdict v)
    {
        var rares = _settings.GroundItems.Rares;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var worth = v.Worth;
        var parts = new List<string>(2);
        if (rares.LearnPrices && _priceChecks.Lookup(baseMeta, itemLevel, mods) is { } est)
        {
            var bar = KeepBarEx();
            var trust = est.Trust;
            var high = Pricing.PriceCheckHistory.Level.High;
            string P(double ex) => _priceBook.Format(ex);
            if (est.Exact)
            {
                // A real market price decides. A loose search is only a floor, and high asks from the few closest
                // matches mean "look before you sell": neither can talk the item down. Nor can an old check.
                var keeps = est.Floor || trust == Pricing.PriceCheckHistory.Level.Low;
                // A price nobody has paid for days, or a single seller's, is a wish: it counts for a third.
                var ask = est.AskUnsold || est.AskCount < 2 ? est.AskEx / 3 : est.AskEx;
                if (est.Ex > 0) worth = (est.Unsold ? est.Ex / 3 : est.Ex) >= bar || ((keeps || est.Ex >= bar) && worth);
                worth |= ask >= bar;
                if (est.Ex > 0) parts.Add(string.Format(inv, UiText.T(est.Floor ? "at least {0}" : "checked {0}"), P(est.Ex)));
                // A far cheaper ask was left out, or the asks are too fresh to tell: show the lowest as well.
                if (est.Ex > 0 && est.LowestAsk > 0 && est.LowestAsk <= est.Ex / 2) parts.Add(string.Format(inv, UiText.T("cheapest {0}"), P(est.LowestAsk)));
                if (est.AskEx > 0) parts.Add(string.Format(inv, UiText.T("closest {1} ask {0}"), P(est.AskEx), est.AskCount));
                var (waits, asks) = est.Ex > 0 ? (est.ListedDays, est.Unsold) : (est.AskListedDays, est.AskUnsold);
                if (asks) parts.Add(string.Format(inv, UiText.T("unsold for {0}d"), (int)waits));
                else if (est.Ex > 0 && est.Listings < 10) parts.Add(string.Format(inv, UiText.T("only {0} for sale"), est.Listings));
                if (est.AgeDays >= 1) parts.Add(string.Format(inv, UiText.T("{0}d ago"), (int)est.AgeDays));
            }
            else
            {
                // Well supported prices settle it unless they disagree about the bar; weaker ones can only speak for
                // keeping the item, and a low-confidence guess is shown without changing the call.
                if (trust == high && est.Basis != Pricing.PriceCheckHistory.Basis.Combo) worth = est.Low >= bar || (est.High >= bar && (worth || est.Ex >= bar));
                else if (trust != Pricing.PriceCheckHistory.Level.Low) worth |= est.Ex >= bar;
                var range = est.Basis is not (Pricing.PriceCheckHistory.Basis.Combo or Pricing.PriceCheckHistory.Basis.Score) && est.High >= est.Low * 2;
                parts.Add(est.Basis switch
                {
                    Pricing.PriceCheckHistory.Basis.Same => range ? string.Format(inv, UiText.T("same tiers {0} to {1} ({2})"), P(est.Low), P(est.High), est.Count)
                        : string.Format(inv, UiText.T("same tiers ~{0} ({1})"), P(est.Ex), est.Count),
                    Pricing.PriceCheckHistory.Basis.Similar => range ? string.Format(inv, UiText.T("similar {0} to {1} ({2})"), P(est.Low), P(est.High), est.Count)
                        : string.Format(inv, UiText.T("similar ~{0} ({1})"), P(est.Ex), est.Count),
                    // Only the build fit speaks for it: a wide range, and a nudge to check it.
                    Pricing.PriceCheckHistory.Basis.Score => string.Format(inv, UiText.T("estimate {0} to {1} by builds · check it"), P(est.Low), P(est.High)),
                    _ => string.Format(inv, UiText.T("guess ~{0} ({1})"), P(est.Ex), est.Count),
                });
                // Even its best case is under the bar: whatever the build fit says, it isn't worth the space.
                if (est.High > 0 && est.High < bar) worth = false;
            }
            if (est.Basis != Pricing.PriceCheckHistory.Basis.Score)
                parts.Add(UiText.T(trust switch
                {
                    Pricing.PriceCheckHistory.Level.High => "high confidence", Pricing.PriceCheckHistory.Level.Medium => "medium confidence", _ => "low confidence",
                }));
        }
        if (worth && v.Builds.Count > 0) parts.Add(string.Join("/", v.Builds.Take(2).Select(b => UiText.T(b))));
        return (worth, string.Join(" · ", parts));
    }

    /// <summary>Strip a leading "&lt;count&gt;x " from a stack tag ("5x Chaos Orb" → "Chaos Orb") so the name
    /// matches the PriceBook key; returns the input trimmed when there's no count prefix.</summary>
    private static string StripCount(string raw)
    {
        var name = raw?.Trim() ?? "";
        var i = 0;
        while (i < name.Length && char.IsDigit(name[i])) i++;
        return i > 0 && i < name.Length && (name[i] == 'x' || name[i] == 'X')
            ? name[(i + 1)..].TrimStart() : name;
    }

    /// <summary>Resolve every runeshape-monolith device in the area (the persistent Expedition2Encounter
    /// POI entities, already in <see cref="_entities"/>), read its hole count + anchor rune off the device→
    /// station chain, compute the rewards it will offer (<see cref="RuneMonolithCatalog"/>, level-gated),
    /// price each via the PriceBook, and publish a value-coloured <see cref="MonolithRender"/> bundle. Works
    /// area-wide and BEFORE the panel is opened (the station persists out of the network bubble).</summary>
    private void UpdateMonoliths(nint areaInstance, int areaLevel, uint areaHash)
    {
        var cfg = _settings.Monoliths;
        if (!cfg.Enabled || !_priceBook.IsLoaded || !_monoCatalog.IsLoaded)
        {
            if (_monoRender.Markers.Count > 0) _monoRender = MonolithRender.Empty;
            return;
        }

        var markers = new List<MonolithMarker>();
        foreach (var e in _entities)
        {
            if (e.Metadata.IndexOf("Expedition2Encounter", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var m = _live.ReadMonolith(e.Address);
            if (!m.Resolved) continue;
            if (cfg.HideCollected && m.Collected) continue;

            var offers = _monoCatalog.Offers(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel);
            var rewards = new List<MonolithReward>(offers.Count);
            double best = 0; var bestName = "";
            foreach (var o in offers)
            {
                var ex = o.Name.Length > 0 && _priceBook.TryByName(o.Name) is { } pr ? pr.Exalted * Math.Max(1, o.Count) : 0;
                // Priced by the English name; displayed in the selected language.
                rewards.Add(new MonolithReward(o.Name.Length > 0 ? GameLocale.ItemName(o.Name) : o.Description, o.Count, ex, o.Size, o.Runes, ValueTierColor(ex)));
                if (ex > best) { best = ex; bestName = GameLocale.ItemName(o.Name); }
            }
            // Whole-structure value gate: below the floor, surface nothing (no icon/panel) — and, because
            // BuildNavTargets keys auto-pathing off a surviving marker, no auto-route either.
            if (cfg.MinValueEx > 0 && best < cfg.MinValueEx) continue;
            rewards.Sort((a, b) => b.Ex.CompareTo(a.Ex));

            var anchor = m.IsUnique ? UiText.T("Unique") : m.AnchorIdx >= 0 ? GameLocale.ItemName(_monoCatalog.RuneName(m.AnchorIdx)) : "?";
            markers.Add(new MonolithMarker(
                e.Grid, m.HoleCount, m.IsUnique, m.Collected, anchor, best, bestName,
                ValueTierColor(best, fallback: MonolithColor(best, cfg.HighlightMinEx)), rewards));
        }
        _monoRender = new MonolithRender(areaHash, markers);
    }

    /// <summary>Value tier for a monolith's best reward (packed 0xAARRGGBB): green at/above the threshold,
    /// yellow from 0.6×, neutral white below (or when nothing priced). Mirrors the ground-item tiers.</summary>
    private static uint MonolithColor(double bestEx, double threshold)
    {
        if (bestEx <= 0 || threshold <= 0) return 0xFFFFFFFFu;
        if (bestEx >= threshold) return 0xFF66E066u;          // green
        if (bestEx >= 0.6 * threshold) return 0xFFE6C84Du;    // amber
        return 0xFFFFFFFFu;                                   // neutral
    }

    private uint ValueTierColor(double ex, bool thin = false, uint fallback = 0)
    {
        if (!_settings.GroundItems.UseCurrencyPriceTiers) return fallback;
        var color = Pricing.PriceTierColors.Color(ex, _priceBook.ExPerChaos, _priceBook.ExPerDivine, thin);
        return color != 0 ? color : fallback;
    }

    /// <summary>One RENDER frame (render thread): fast per-frame reads on the render reader stack
    /// (player/vitals/camera/map + auto-flask + HP-bar live pos), then draw from the lock-free world
    /// snapshot. The heavy walk is on <see cref="WorldLoop"/>.</summary>
    private void Tick()
    {
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();   // no per-frame Stopwatch allocation
        HandleHotkeys();

        var inGame = _liveRender.TryResolve(out var inGameState, out var areaInstance, out var localPlayer);
        var player = NumVec2.Zero;
        POE2Radar.Core.Game.Vector3? playerWorld = null;   // live player feet (incl. Z) for the world-ground route anchor
        var map = default(Poe2Live.MapUi);
        // Atlas routes/markers re-read per frame (positions from node elements) so they track pan at full FPS.
        NumVec2? atlasStart = null, atlasEnd = null, atlasCurrent = null;
        List<NumVec2>? atlasRoute = null;
        List<AtlasRouteInfo>? atlasAutoRoutes = null;

        // One lock-free read each of the two published snapshots — everything drawn this frame comes from
        // these two + the live render-rate reads below.
        var snap = _world;
        var ar = _atlasRender;
        var rr = _runeRender;
        var ex = _exchangeRender;
        var rit = _ritualRender;
        var mr = _monoRender;
        var lt = _lootTags;

        if (inGame)
        {
            _areaInstanceForApi = areaInstance; // for /api/tiles (read by _liveApi on the HTTP thread)
            _inGameStateForApi = inGameState;   // for /api/atlas + F10 route pick
            _areaHash = _liveRender.AreaHash(areaInstance);
            _liveRender.SyncEntityCaches(areaInstance); // this reader never walks entities, so reset its caches on zone change

            player = _liveRender.PlayerGrid(localPlayer) ?? NumVec2.Zero;
            playerWorld = _liveRender.PlayerWorld(localPlayer);   // same Render read PlayerGrid uses; live each frame
            map = _liveRender.ReadMap(inGameState, areaInstance);
            // Player name reads a StdWString (allocates a string) — read it only when the local-player
            // pointer changes (i.e. once per session), not every render frame.
            if (localPlayer != _charNameFor) { _charNameFor = localPlayer; _charName = _liveRender.PlayerName(localPlayer); }
            _cameraMatrix = _liveRender.CameraMatrix(inGameState);
            TickAutoFlask(localPlayer);

            // Refresh each HP-bar mob's live position + HP from the world tick's spec (which captured the
            // mob's Render/Life component addresses) using the RENDER reader — so bars track moving mobs
            // smoothly with no shared cache. Cheap: two tiny reads per bar, only the ~dozens of bar mobs.
            _hpFrame.Clear();
            foreach (var spec in snap.HpSpecs)
            {
                if (!_liveRender.TryLiveBarAt(spec.Render, spec.Life, out var w, out var cur, out var max) || max <= 0 || cur <= 0) continue;
                _hpFrame.Add(new HpBarTarget(w, Math.Clamp((float)cur / max, 0f, 1f), spec.Width, spec.Fill, spec.BorderWidth, spec.Border));
            }

            // Ground-item labels: re-read each priced item's live world position THIS frame (dropped items
            // bob), so the renderer projects a current position — the same per-frame reposition that keeps
            // HP bars smooth. life arg 0 → world-pos only.
            _itemFrame.Clear();
            foreach (var s in snap.ItemLabels)
            {
                if (!_liveRender.TryLiveBarAt(s.Render, 0, out var w, out _, out _)) continue;
                _itemFrame.Add(new ItemLabel(w, s.Name, s.Value, s.Highlight, s.ShowName, s.Color, s.TagText));
            }

            // Loot-tag chips: re-read each matched tag's LIVE screen rect this frame on the render reader.
            // TryUiElementRect returns false for a tag that's gone invisible (panel/map open) or whose
            // element is stale after a zone change → it simply drops out. No projection → no jitter.
            _lootTagFrame.Clear();
            foreach (var s in lt.Specs)
            {
                if (!_liveRender.TryUiElementRect(s.El, _window.Width, _window.Height, out var rx, out var ry, out var rw, out var rh, requireFirstLine: s.TagText)) continue;
                _lootTagFrame.Add(new LootTagLabel(rx, ry, rw, rh, s.Value, s.Highlight, s.Color));
            }

            // All the other tags too, but only when there is something of ours to keep clear of them.
            _groundTagFrame.Clear();
            if (_itemFrame.Count > 0 || _lootTagFrame.Count > 0)
                foreach (var (el, first, full) in _groundTags)
                    if (_liveRender.TryUiElementRect(el, _window.Width, _window.Height, out var gx, out var gy, out var gw, out var gh, requireFirstLine: first))
                        _groundTagFrame.Add(new GroundTag(gx, gy, gw, gh, full));

            // Hover price bar: the world scan resolved the tooltip's content box (aligned + placed by the
            // renderer). Box positions are static while a tooltip is up, so no per-frame re-read is needed.
            _hoverFrame = _hoverPrice is { Spec: var hs }
                ? new HoverPriceLabel(hs.BoxX, hs.BoxY, hs.BoxW, hs.BoxH, hs.Text, hs.Sub, hs.Highlight, hs.Color)
                : null;

            // Atlas marks/routes: re-read each node's live RelativePos this frame so the rings + route lines
            // track the atlas pan at full FPS (the world walk only refreshes baked positions ~30 Hz). Cheap —
            // only the handful of DRAWN marks + route points, one atomic 8-byte read each; a stale/closed node
            // falls back to its baked position (marks) or drops out (routes).
            _atlasMarkFrame.Clear();
            if (ar.Open)
            {
                _atlasPosCache.Clear();
                NumVec2? LivePosition(nint element)
                {
                    if (element == 0) return null;
                    if (_atlasPosCache.TryGetValue(element, out var cached)) return cached;
                    NumVec2? position = _liveRender.TryRelPos(element, out var x, out var y) ? new NumVec2(x, y) : null;
                    _atlasPosCache[element] = position;
                    return position;
                }
                foreach (var m in ar.Marks)
                    _atlasMarkFrame.Add(LivePosition(m.Element) is { } pos ? m with { X = pos.X, Y = pos.Y } : m);

                // Fresh live pos when the read validates, else the world-walk's baked pos — never a garbage
                // coordinate (which would streak route lines off-screen). Points stay contiguous (no dropping).
                NumVec2 Pt(AtlasPoint p) => LivePosition(p.El) ?? new NumVec2(p.Bx, p.By);
                atlasStart = ar.Start is { } sp ? Pt(sp) : (NumVec2?)null;
                atlasEnd = ar.End is { } ep ? Pt(ep) : (NumVec2?)null;
                atlasCurrent = ar.Current is { } cp ? Pt(cp) : (NumVec2?)null;
                if (ar.Route is { Count: >= 2 })
                {
                    var rl = new List<NumVec2>(ar.Route.Count);
                    foreach (var p in ar.Route) rl.Add(Pt(p));
                    atlasRoute = rl;
                }
                if (ar.AutoRoutes is { Count: > 0 })
                {
                    atlasAutoRoutes = new List<AtlasRouteInfo>(ar.AutoRoutes.Count);
                    foreach (var spec in ar.AutoRoutes)
                    {
                        var pl = new List<NumVec2>(spec.Points.Count);
                        foreach (var p in spec.Points) pl.Add(Pt(p));
                        if (pl.Count >= 2) atlasAutoRoutes.Add(new AtlasRouteInfo(pl, spec.Color, spec.Hops));
                    }
                }
            }
        }
        else { if (_hpFrame.Count > 0) _hpFrame.Clear(); if (_itemFrame.Count > 0) _itemFrame.Clear(); if (_lootTagFrame.Count > 0) _lootTagFrame.Clear(); if (_groundTagFrame.Count > 0) _groundTagFrame.Clear(); if (_atlasMarkFrame.Count > 0) _atlasMarkFrame.Clear(); _hoverFrame = null; }

        // Zone-load guard: the world snapshot lags the live chain by up to one world pass, so right after a
        // zone change its entities/terrain/route still belong to the PREVIOUS area. Only draw them once the
        // snapshot's area hash matches the live one; otherwise draw none this frame (player blip + map still
        // draw). The API still serves the latest snapshot regardless (no visual artifact there).
        var worldFresh = inGame && snap.InGame && snap.AreaHash == _areaHash;
        var entities = worldFresh ? snap.Entities : Array.Empty<Poe2Live.EntityDot>();
        var landmarks = worldFresh ? snap.Landmarks : Array.Empty<Poe2Live.Landmark>();
        var terrain = worldFresh ? snap.Terrain : null;
        var expOverlay = worldFresh && _expAreaHash == _areaHash && _settings.Expedition.Enabled ? _expOverlay : null;
        var suppressNavPaths = worldFresh && _settings.Expedition.Enabled && _settings.Expedition.HideNavPathsInExpedition
            && (snap.AreaCode.StartsWith("ExpeditionLogBook_", StringComparison.OrdinalIgnoreCase)
                || expOverlay is { PlannedSteps.Count: > 0 });
        var selectedPaths = worldFresh && !suppressNavPaths ? snap.SelectedPaths : Array.Empty<SelectedPath>();
        var legend = worldFresh ? snap.Legend : (IReadOnlyList<LegendEntry>)Array.Empty<LegendEntry>();
        var hpTargets = worldFresh ? (IReadOnlyList<HpBarTarget>)_hpFrame : Array.Empty<HpBarTarget>();
        var itemLabels = worldFresh ? (IReadOnlyList<ItemLabel>)_itemFrame : Array.Empty<ItemLabel>();
        // Monoliths are world-space (grid) → gate on the same zone-load guard, and only when the bundle's
        // own area hash matches the live area (the bundle is published independently of the world snapshot).
        var monoliths = worldFresh && mr.AreaHash == _areaHash
            ? mr.Markers : (IReadOnlyList<MonolithMarker>)Array.Empty<MonolithMarker>();

        _state = new RadarState(inGame, snap.AreaHash, snap.AreaLevel, map.IsVisible, map.Zoom, player,
            snap.Entities, snap.Landmarks, _hpPct, _manaPct, _esPct, _autoFlask, _flaskNote,
            snap.AreaCode, _charName, snap.CharLevel, _worldMs, _renderMs, mr.Markers, _fps,
            ex.Open, ex.Summary, ex.Offered, ex.Wanted, ex.HaveQty, ex.FillNote);

        var realActive = _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd;
        // "Always show" draws the overlay even when PoE2 isn't focused (for dashboard calibration).
        var drawActive = realActive || _settings.AlwaysShowOverlay;
        var atlasProj = AtlasProjection(); // resolution-correct (auto from window height) or manual calib
        var ctx = new RenderContext(
            InGame: inGame,
            Active: drawActive,
            WindowWidth: _window.Width,
            WindowHeight: _window.Height,
            PlayerGrid: player,
            PlayerWorld: playerWorld,
            Map: map,
            Entities: entities,
            Landmarks: landmarks,
            AreaHash: _areaHash,
            Terrain: terrain,
            ScaleMul: _settings.ScaleMul,
            OffsetX: _settings.OffX,
            OffsetY: _settings.OffY,
            HpPct: _hpPct,
            ManaPct: _manaPct,
            EsPct: _esPct,
            FlaskNote: _flaskNote,
            AreaCode: snap.AreaCode,
            CharLevel: snap.CharLevel,
            CameraMatrix: _cameraMatrix,
            HideJunk: _settings.HideJunk,
            ShowPath: _settings.ShowPath,
            UseCuratedLandmarks: _settings.UseCuratedLandmarks,
            ShowMonsters: _settings.ShowMonsters,
            ShowTerrain: _settings.ShowTerrain,
            ShowPlayerBlip: _settings.ShowPlayerBlip,
            HpBarNormal: _settings.HpBarNormal,
            HpBarMagic: _settings.HpBarMagic,
            HpBarRare: _settings.HpBarRare,
            HpBarUnique: _settings.HpBarUnique,
            SelectedPaths: selectedPaths,
            Legend: legend,
            NavMenuExpanded: _navMenuExpanded,
            NavMenuCorner: _settings.NavMenuCorner,
            Styles: _settings.Styles,
            HpBars: _settings.HpBars,
            HpBarTargets: hpTargets,
            TerrainStyle: _settings.Terrain,
            ItemLabels: itemLabels,
            Resolve: _resolveEntity,
            ResolveTile: _resolveTileDraw,
            AtlasOpen: ar.Open,
            AtlasNodes: _atlasMarkFrame,   // marks with per-frame-fresh relPos (smooth pan), not the baked world-walk positions
            // Projection: derived live from the window height (UIscale = winH/1600) × live zoom. relPos is
            // read live so pan is already handled; the zoom term is folded into the scale. atlasProj is the
            // 8-coeff homography layout {h0..h7}. This is what makes non-1080p resolutions line up.
            AtlasScale: (float)atlasProj[0],
            AtlasScaleY: (float)atlasProj[4],
            AtlasOffX: (float)atlasProj[2],
            AtlasOffY: (float)atlasProj[5],
            AtlasShearX: (float)atlasProj[1],
            AtlasShearY: (float)atlasProj[3],
            AtlasPersX: (float)atlasProj[6],
            AtlasPersY: (float)atlasProj[7],
            // F10 route: START/END markers + the graph path between them (from the atlas render bundle).
            AtlasStart: (ar.Open && _settings.AtlasShowRoute) ? atlasStart : null,
            AtlasEnd: (ar.Open && _settings.AtlasShowRoute) ? atlasEnd : null,
            AtlasRoute: (ar.Open && _settings.AtlasShowRoute) ? atlasRoute : null,
            // Auto-route from the current node to tracked tiles + the "you are here" marker (improvement 1).
            AtlasCurrent: (ar.Open && _settings.AtlasShowRoute) ? atlasCurrent : null,
            AtlasAutoRoutes: (ar.Open && _settings.AtlasShowRoute && _settings.AtlasAutoRoute) ? atlasAutoRoutes : null,
            AtlasBiomeBorder: _settings.AtlasShowBiomeBorder,
            AtlasContentIcons: _settings.AtlasShowContentIcons,
            AtlasContentIconSize: _settings.AtlasContentIconSize,
            AtlasRouteArrowSpacing: _settings.AtlasRouteArrowSpacing,
            AtlasDrawAll: _settings.AtlasDrawAll,
            // Rune-crafting reward prices (screen-space; only when the panel is open).
            RuneLabels: rr.Open ? rr.Labels : null,
            // Ritual tribute-shop reward prices (screen-space; only when the shop is open).
            RitualRewards: VisibleRitualLabels(rit),
            // Loot-tag value chips (screen-space; rects re-read live each frame, so no zone-load gate needed —
            // a stale element just fails the rect read and drops out).
            LootTags: _lootTagFrame.Count > 0 ? _lootTagFrame : null,
            GroundTags: _groundTagFrame.Count > 0 ? _groundTagFrame : null,
            // The altar already labels the hovered reward, so drop the hover chip there (no double price).
            HoverPrice: RitualLabelUnderCursor(rit) ? null : _hoverFrame,
            // Runeshape monoliths: value-coloured map markers + nearby reward panel (world-space).
            Monoliths: monoliths,
            ShowMonolithPanel: _settings.Monoliths.ShowPanel,
            MonolithPanelCollapsed: _settings.Monoliths.PanelCollapsed,
            // Currency Exchange order-book depth panel (screen-space; only when the exchange panel is open).
            // RenderContext can't reference the private ExchangeRender record, so pass its pieces.
            ExchangeOpen: ex.Open,
            ExchangeOffered: ex.Open ? ex.Offered : null,
            ExchangeWanted: ex.Open ? ex.Wanted : null,
            ExchangeSummary: ex.Open ? ex.Summary : null,
            ExchangeHaveQty: ex.Open ? ex.HaveQty : 0,
            ExchangeFillNote: ex.Open ? ex.FillNote : null,
            ExchangePanelX: ex.Open ? ex.PanelX : 0f,
            ExchangePanelY: ex.Open ? ex.PanelY : 0f,
            ExchangeCollapsed: ex.Open && ex.Collapsed,
            BattlefieldPlan: worldFresh && _battlefieldRender is { } battlefield && battlefield.AreaHash == _areaHash
                && _settings.BattlefieldAdvisorEnabled ? battlefield.Plan : null,
            Expedition: expOverlay,
            ItemHighlights: worldFresh && !ar.Open ? _itemPanels.Visible(_liveRender, areaInstance, _window.Width, _window.Height, _settings.ItemHighlight) : null,
            StashValue: _itemPanels.VisibleValues(_liveRender, worldFresh && !ar.Open ? areaInstance : 0,
                _window.Width, _window.Height, _settings.StashValue), StashValueConfig: _settings.StashValue,
            AutoRadar: _settings.AutoRadar,
            CampaignMarkers: worldFresh ? snap.CampaignMarkers : null);
        // The overlay is only visible while PoE2 is foreground (Render draws nothing otherwise). Skip
        // the whole draw + UpdateLayeredWindow blit when unfocused — but render once on the focus-loss
        // transition so the last visible frame is cleared rather than left frozen on screen.
        if (ctx.Active || _overlayHadContent)
        {
            _renderer.Render(ctx);
            _overlayHadContent = ctx.Active;
        }

        // Make the overlay grab clicks only while the cursor is over a clickable legend row;
        // otherwise stay click-through so the game receives the clicks. Runs after Render so
        // LegendRowRects reflects the frame just drawn. Gate on REAL focus (never grab clicks when
        // PoE2 isn't foreground, even if "always show overlay" is keeping it drawn).
        UpdateClickThrough(realActive);
        _renderMs = (float)System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>
    /// The world-rate pass (~30 Hz), run on the dedicated <see cref="WorldLoop"/> thread: the heavy
    /// entity/terrain/landmark walk + mod catalog + HP-bar specs + item labels + atlas update +
    /// nav-target/route maintenance, on the world reader stack (<see cref="_live"/>). Publishes an
    /// immutable <see cref="WorldSnapshot"/> at the end for the render thread to consume lock-free.
    /// </summary>
    private void WorldTick(nint inGameState, nint areaInstance, nint localPlayer)
    {
        // AreaInstance is a fresh object per area — use its address to invalidate per-area caches.
        if (areaInstance != _lastAreaInstance)
        {
            _terrain = null;
            _lastAreaInstance = areaInstance;
            _retiredSupplyEstimates.Clear();
            _supplyApproaches.Clear();
        }
        var areaHash = _live.AreaHash(areaInstance);
        var areaLevel = _live.AreaLevel(areaInstance);
        var areaCode = _live.AreaCode(areaInstance);
        // Hideout WorldAreas codes start with "Hideout" (live 2026-12-20: "HideoutShrine").
        _inHideout = areaCode.StartsWith("Hideout", StringComparison.Ordinal);
        var player = _live.PlayerGrid(localPlayer) ?? NumVec2.Zero;
        _worldPlayer = player;   // for off-thread replans (EnqueueReplan)

        // Tick the player's vitals on THIS (world) reader too — not for the flask (that's on the render
        // thread's _liveRender), but for the side effect: it self-heals _live's Health-offset (drift) which
        // backs the monster HP reads in Entities()/ReadHp. Pre-split the one _live instance did both, so the
        // heal benefited monster bars; with split readers, _live must heal independently. Result discarded.
        _ = _live.PlayerVitals(localPlayer);
        _charLevel = _live.PlayerLevel(localPlayer);   // changes ~never; 30 Hz is plenty
        _terrain ??= _live.Terrain(areaInstance);
        _entities = _live.Entities(areaInstance, localPlayer);
        try { UpdateMapRuns(inGameState, areaInstance, localPlayer, areaCode, areaLevel); }   // before hidden entities are dropped
        catch (Exception ex) { Console.Error.WriteLine($"Map statistics failed: {ex.Message}"); }
        _itemPanels.Update(areaInstance, _window.Width, _window.Height, _settings.ItemHighlight,
            _settings.StashValue, _priceBook, _settings.GroundItems.MinSupply);
        // Read encounter observations before display filtering, so hidden markers remain usable by the planner.
        // Pricing published by the previous world tick is sufficient for its optional monolith targets.
        try { UpdateExpedition(inGameState, areaInstance, areaCode, areaHash); }
        catch (Exception ex)
        {
            ResetExpedition();
            Console.Error.WriteLine($"Expedition read failed: {ex.Message}");
        }
        _live.AppendDistantEntities(_entities, areaInstance, areaHash, _terrain, _settings.ShowDistantEntities);
        _abyssMarkers.Update(_entities, areaInstance, areaHash, _settings.RememberAbyssMarkers);
        _live.AddSupplyChestPins(_entities, inGameState, areaInstance, player);
        // A confirmed or opened chest retires its terrain estimate even if the chest is filtered out.
        foreach (var entity in _entities)
            if (Poe2Live.IsSupplyChest(entity.Metadata)) _retiredSupplyEstimates.Add(entity.Grid);
        // Drop the local player's own entity — it lives in the AwakeEntities map like any
        // other Player, but the dedicated center blip already represents "you" (gated by
        // ShowPlayerBlip). Without this, a Player-category dot renders at map-center even with
        // the blip off. Filtering here (not the renderer) keeps the nav builder and HTTP API
        // consistent, and still leaves party members visible as Player dots.
        // Drop user-hidden entities + the local player's own entity in ONE in-place pass (the list is a
        // fresh List from Entities() and isn't published yet) — so the renderer, nav-target builder, and the
        // published RadarState (HTTP API) all see the same filtered list, without copying it twice.
        var culling = _hidden.Count > 0;
        if (localPlayer != 0 || culling)
            _entities.RemoveAll(e => e.Address == localPlayer || (culling && _hidden.IsHidden(e.Metadata)));
        // Accumulate any newly-seen monster mod ids into the persistent catalog (debounced write)
        // so the dashboard rule editor can offer them and they survive restarts / new content.
        _modCatalog.Observe(_entities);
        // If the user edited the custom landmark patterns, drop the cached per-area scan so it
        // rebuilds with the new patterns this tick (otherwise it only refreshes on zone change).
        if (_landmarkPatterns.Generation != _landmarkGen)
        {
            _landmarkGen = _landmarkPatterns.Generation;
            _live.InvalidateLandmarks();
        }
        // A changed display ruleset can add/remove "Tile" rules that surface tiles — rebuild.
        if (_displayRules.Generation != _displayRulesGen)
        {
            _displayRulesGen = _displayRules.Generation;
            _live.InvalidateLandmarks();
        }
        // Curated-landmark edits (Landmarks tab) change what surfaces + the labels — rebuild.
        if (_landmarkStore.Generation != _landmarkStoreGen)
        {
            _landmarkStoreGen = _landmarkStore.Generation;
            _live.InvalidateLandmarks();
        }
        // Live-apply a changed cluster radius (dashboard/config edit) the same way.
        if (_settings.LandmarkClusterGap != _appliedClusterGap)
        {
            _appliedClusterGap = _settings.LandmarkClusterGap;
            _live.LandmarkClusterGap = _appliedClusterGap;
            _live.InvalidateLandmarks();
        }
        // Live-apply a changed price league (dashboard/config edit) → re-fetch for that league.
        if (_settings.GroundItems.League != _appliedLeague)
        {
            _appliedLeague = _settings.GroundItems.League;
            _priceBook.SetLeagueOverride(_appliedLeague);
        }
        // Auto-detect the league from game memory (HC vs SC) so prices match the character's actual
        // league when no manual override is set. Cached per area in Poe2Live; SetDetectedLeague no-ops
        // unless it changed (and triggers a re-fetch only while auto-detecting).
        _priceBook.SetDetectedLeague(_live.LeagueName(areaInstance));
        var autoRadar = _settings.AutoRadar;
        _landmarks = ActiveLandmarks(_live.Landmarks(areaInstance, _terrain, _settings.ShowRoomLandmarks || autoRadar.Enabled,
            _settings.ShowCommunityLandmarks || autoRadar.Enabled), player);

        // Decide which mobs get an HP bar + their style ONCE here (rule resolve + colour parse) —
        // the per-render-frame path then only re-reads position/HP for this small set. Returns a fresh
        // immutable list so the render thread can read it lock-free off the published snapshot.
        var hpSpecs = BuildHpSpecs();

        // Resolve + price unique ground drops (art basename → name + ex value) for the loot overlay.
        _priceBook.RefreshIfDue();
        var itemLabels = BuildItemLabels();

        // Atlas F10 route — ReadNodes is cheap when the atlas is closed (it gates on the atlas
        // panel's visible bit before any whole-tree scan), so this is safe each world tick. Publishes
        // its own _atlasRender bundle.
        UpdateAtlas(inGameState);

        // Rune-crafting reward prices — cheap when the panel is closed (the fingerprint walk bails at the
        // visible-gate step). Publishes its own _runeRender bundle.
        UpdateRuneforge(inGameState);
        UpdateRitualRewards(inGameState);
        UpdateBattlefield(inGameState, areaHash);

        // Currency Exchange (Kalguur market) order book — cheap when the panel is closed (the reader returns
        // Book.Closed without resolving). Publishes its own _exchangeRender bundle.
        UpdateCurrencyExchange(inGameState);

        // Loot-tag value chips — throttled, invisible-subtree-pruned UI scan; matches tag text → price.
        // Publishes its own _lootTags bundle (render thread re-reads each tag's live rect).
        UpdateLootTags(inGameState);

        // Hover price — the item under the cursor in an item UI (inventory/stash/vendor), priced + published
        // as a spec the render thread anchors beside the game tooltip (its rect re-read live).
        UpdateHoverPrice(inGameState);
        if (_stash.Due())
        {
            var stashInvs = _live.ReadStashInventories(areaInstance);
            _stash.Observe(stashInvs, _live.ReadStashTabView(inGameState, stashInvs.Select(i => i.Ptr).ToHashSet()));
            _stash.Persist(_priceBook);
        }
        if (_settings.GroundItems.Rares.LearnPrices)
        {
            _priceChecks.TtlDays = _settings.GroundItems.Rares.PriceTtlDays;
            _priceChecks.Poll();
            _priceChecks.RebuildIfDue();
        }

        // Runeshape monolith rewards — resolve each in-world monolith device + price its offered rewards
        // (area-wide, before the panel is opened). Publishes its own _monoRender bundle.
        UpdateMonoliths(areaInstance, areaLevel, areaHash);


        // Rebuild the unified navigation-target list (tiles + entity POIs) for this tick.
        var candidates = BuildNavTargets(player, areaCode, autoRadar);

        // On a zone change: drop the (now-stale) selection, then apply the persistent
        // auto-nav patterns against the new zone's targets. Keyed off the AreaInstance
        // address (a fresh object per area), same signal the per-area caches use.
        var firstVisit = false;
        if (areaInstance != _navTargetsArea || areaHash != _selectionAreaHash)
        {
            _navTargetsArea = areaInstance;
            firstVisit = OnAreaChanged(areaHash);
        }

        var campaignMarkers = UpdateCampaignNavigation(candidates, player, areaCode, autoRadar, firstVisit);
        SelectDiscoveredSupplyChests(autoRadar);

        // Per-tick route maintenance (draw-only, NO A* on this thread). For each selected
        // target: cheaply advance its cursor; fire a BACKGROUND replan only on a real trigger.
        // Then drain finished routes and rebuild _selectedPaths from the trackers' cursors.
        MaintainRoutes(player);

        // Selection snapshot + legend are render inputs that change only with the selection /
        // nav-target list — rebuild them here (30 Hz) rather than every render frame.
        _selectedSnapshot = SnapshotSelection();
        _legend = BuildLegend(_selectedSnapshot);

        // Publish the whole immutable world snapshot atomically for the render thread.
        _world = new WorldSnapshot(true, areaHash, areaLevel, areaCode, _charLevel,
            _entities, _landmarks, _terrain, hpSpecs, itemLabels, _selectedPaths, _legend, _selectedSnapshot, campaignMarkers);
    }

    /// <summary>
    /// Per-frame click-through toggle. The overlay captures clicks (click-through OFF) only while the
    /// overlay is active (PoE2 foreground) AND the cursor is currently over a legend row. In every
    /// other case — overlay hidden, PoE2 not foreground, or the map closed (legend empty) — it stays
    /// click-through so we never eat the user's game clicks. Reads only the cursor; sends nothing.
    /// </summary>
    private void UpdateClickThrough(bool active)
    {
        var overWidget = active
                         && _renderer.LegendRowRects.Count > 0
                         && OverlayNative.GetCursorPos(out var pt)
                         && HitTestWidget(ScreenToClientPoint(pt)) is not null;
        _window.SetClickThrough(!overWidget);
    }

    /// <summary>Convert a screen-space cursor point to the overlay window's client coords.</summary>
    private (int X, int Y) ScreenToClientPoint(OverlayNative.POINT screen)
    {
        var p = screen;
        OverlayNative.ScreenToClient(_window.Handle, ref p);
        return (p.X, p.Y);
    }

    /// <summary>
    /// Hit-test a client-space point against the renderer's navigation-menu rects. Returns the
    /// matched Action string (e.g. "menu-toggle", "corner:TopRight", "target:e:123") or null if the
    /// point is over no widget rect. LegendRowRects are in overlay client pixels (D2D renders at
    /// 96 DPI into a DIB sized to the game window's physical client rect, so 1 DIP == 1 device
    /// pixel == 1 client pixel), the same space ScreenToClient yields.
    /// </summary>
    private string? HitTestWidget((int X, int Y) p)
    {
        foreach (var (rect, action) in _renderer.LegendRowRects)
            if (p.X >= rect.Left && p.X < rect.Right && p.Y >= rect.Top && p.Y < rect.Bottom)
                return action;
        return null;
    }

    /// <summary>
    /// WM_LBUTTONDOWN handler (wired to <see cref="OverlayWindow.OnClientClick"/>): dispatch the
    /// click on the navigation-menu widget. "menu-toggle" flips the dropdown; "corner:X" pins the
    /// widget to that screen corner (persisted); "target:&lt;id&gt;" toggles that nav target's selection;
    /// "mono-collapse" collapses/expands the nearby-monolith reward panel (persisted).
    /// Client coords arrive directly from the window, in the same space as LegendRowRects. Purely
    /// local UI — nothing is ever sent to the game.
    /// </summary>
    private void OnOverlayClick(int clientX, int clientY)
    {
        var action = HitTestWidget((clientX, clientY));
        if (action is null) return;

        if (action == "menu-toggle")
        {
            _navMenuExpanded = !_navMenuExpanded;
        }
        else if (action.StartsWith("corner:", StringComparison.Ordinal))
        {
            _settings.NavMenuCorner = action.Substring("corner:".Length);
            _settings.Save();
        }
        else if (action.StartsWith("target:", StringComparison.Ordinal))
        {
            TogglePathTarget(action.Substring("target:".Length));
        }
        else if (action.StartsWith("autoradar:", StringComparison.Ordinal))
        {
            var key = action["autoradar:".Length..];
            _settings.EditAutoRadar(a => key switch
            {
                "enabled" => a with { Enabled = !a.Enabled },
                "transitions" => a with { Transitions = !a.Transitions },
                "bosses" => a with { Bosses = !a.Bosses },
                "waypoints" => a with { Waypoints = !a.Waypoints },
                "checkpoints" => a with { Checkpoints = !a.Checkpoints },
                "rewards" => a with { Rewards = !a.Rewards },
                "mechanics" => a with { Mechanics = !a.Mechanics },
                _ => a,
            });
            _settings.Save();
        }
        else if (action == "mono-collapse")
        {
            _settings.Monoliths.PanelCollapsed = !_settings.Monoliths.PanelCollapsed;
            _settings.Save();   // persist so the panel stays as the user left it across restarts
        }
        else if (action == "stash-collapse" || action == "inventory-value-collapse")
        {
            var cfg = _settings.StashValue;
            _settings.StashValue = action == "stash-collapse" ? cfg with { PanelCollapsed = !cfg.PanelCollapsed } :
                cfg with { InventoryPanelCollapsed = !cfg.InventoryPanelCollapsed };
            _settings.Save();
        }
        else if (action == "exchange-collapse")
        {
            // X on the card collapses it to a small "expand" tab pinned to the exchange window; clicking the
            // tab expands it again. Persisted so it stays as the user left it.
            _settings.CurrencyExchange.Collapsed = !_settings.CurrencyExchange.Collapsed;
            _settings.Save();
        }
    }

    /// <summary>Decide which monsters get an HP bar and precompute each bar's style (width + packed
    /// fill/border colours) at WORLD rate. This is the work that used to run per entity per render frame in
    /// the renderer (rarity gate + rule resolve + colour parse); doing it once per world tick — only for
    /// mobs with a live HP pool — leaves the render-frame path to just re-read position/HP and draw, which
    /// is what keeps 50–100 bars smooth without re-resolving thousands of entities every frame.</summary>
    private List<HpBarSpec> BuildHpSpecs()
    {
        var specs = new List<HpBarSpec>();
        var hb = _settings.HpBars;
        foreach (var e in _entities)
        {
            if (e.Address == 0 || !e.IsAlive || e.HpMax <= 0) continue; // needs a live HP pool
            var on = e.Rarity switch                                   // per-rarity master toggle (Settings)
            {
                Poe2Live.Rarity.Normal => _settings.HpBarNormal,
                Poe2Live.Rarity.Magic  => _settings.HpBarMagic,
                Poe2Live.Rarity.Rare   => _settings.HpBarRare,
                Poe2Live.Rarity.Unique => _settings.HpBarUnique,
                _                      => false,
            };
            if (!on) continue;
            var rule = _displayRules.Resolve(e);
            if (rule is null || rule.Hide) continue;                   // no bars over hidden mobs
            var (bw, fillHex, borderW, borderHex) = e.Rarity switch    // geometry per rarity; fill = dot colour
            {
                Poe2Live.Rarity.Normal => (hb.WidthNormal, rule.Color, hb.BorderNormal, hb.BorderColorNormal),
                Poe2Live.Rarity.Magic  => (hb.WidthMagic,  rule.Color, hb.BorderMagic,  hb.BorderColorMagic),
                Poe2Live.Rarity.Rare   => (hb.WidthRare,   rule.Color, hb.BorderRare,   hb.BorderColorRare),
                Poe2Live.Rarity.Unique => (hb.WidthUnique, rule.Color, hb.BorderUnique, hb.BorderColorUnique),
                _                      => (0f, "#FFFFFF", 0f, "#FFFFFF"),
            };
            if (bw <= 0f) continue;
            // Capture the mob's Render/Life component addresses (resolved by the Entities() walk just now,
            // on THIS world reader) so the render thread can read live pos/HP off its own reader stack.
            if (!_live.TryBarComponents(e.Address, out var render, out var life)) continue;
            specs.Add(new HpBarSpec(e.Address, render, life, bw, PackColor(fillHex), borderW, PackColor(borderHex)));
        }
        return specs;
    }

    private void UpdateBattlefield(nint inGameState, uint areaHash)
    {
        if (!_settings.BattlefieldAdvisorEnabled)
        {
            _battlefieldRender = null;
            _nextBattlefieldRead = 0;
            return;
        }
        if (_battlefieldArea != areaHash)
        {
            _battlefieldArea = areaHash;
            _battlefieldRender = null;
            _nextBattlefieldRead = 0;
        }
        var now = Environment.TickCount64;
        if (now < _nextBattlefieldRead) return;
        _nextBattlefieldRead = now + 250;
        var snapshot = _live.ReadBattlefield(inGameState, _window.Width, _window.Height);
        _battlefieldRender = snapshot.Open
            ? new BattlefieldRender(areaHash, BattlefieldAdvisor.Solve(snapshot, snapshot.SiegeAvailable || _settings.BattlefieldReserveSiege))
            : null;
    }

    private void UpdateExpedition(nint inGameState, nint areaInstance, string areaCode, uint areaHash)
    {
        var cfg = _settings.Expedition;
        if (!cfg.Enabled)
        {
            ResetExpedition();
            return;
        }

        if (areaInstance != _expArea || areaHash != _expAreaHash)
        {
            ResetExpedition();
            _expArea = areaInstance;
            _expAreaHash = areaHash;
        }
        var now = Environment.TickCount64;
        if (now < _nextExpeditionRead && ReferenceEquals(cfg, _expSettings)) return;
        _nextExpeditionRead = now + 250;

        var mr = _monoRender;
        IReadOnlyList<Poe2Expedition.MonolithInput>? monoInputs = mr.AreaHash == areaHash && mr.Markers.Count > 0
            ? mr.Markers.Select(m => new Poe2Expedition.MonolithInput(m.Grid, m.BestEx, m.BestName, m.Collected)).ToArray()
            : null;

        var snap = _expedition.Read(_live, inGameState, areaInstance, areaCode, _entities, monoInputs);
        ExpeditionPlanner.PlanResult? plan;
        lock (_expLock)
        {
            if (!ReferenceEquals(cfg, _expSettings) || !snap.HasEncounter || snap.Detonated)
                ClearExpeditionSearchLocked();
            else if (_expSearching)
            {
                // Freeze a published route when the player starts following it. A newly discovered
                // dangerous remnant requires a new search from the current encounter observations.
                if (snap.PlacedExplosives.Count > _expSnap.PlacedExplosives.Count ||
                    (snap.CounterVerified && _expSnap.CounterVerified && snap.RemainingExplosives < _expSnap.RemainingExplosives))
                {
                    _expCts?.Cancel();
                    _expSearching = false;
                    if (_expPlan is { } running) _expPlan = running with { Running = false };
                }
                else
                {
                    var warnKeys = new HashSet<string>(cfg.WarnKeys ?? new(), StringComparer.OrdinalIgnoreCase);
                    var oldWarnings = ExpeditionPlanner.FindWarningRemnants(_expSnap.Remnants, warnKeys)
                        .Select(w => (w.Id, w.Grid, w.Reason)).ToHashSet();
                    if (ExpeditionPlanner.FindWarningRemnants(snap.Remnants, warnKeys)
                        .Any(w => !oldWarnings.Contains((w.Id, w.Grid, w.Reason)))) ClearExpeditionSearchLocked();
                }
            }
            _expSnap = snap;
            _expTerrain = _terrain;
            _expSettings = cfg;
            plan = _expPlan;
            // A newly observed danger, or changed blast geometry, invalidates older advice.
            if (plan is { Steps.Count: > 0 })
            {
                var radius = cfg.RadiusOverrideGrid > 1f ? cfg.RadiusOverrideGrid : snap.AutoRadiusGrid;
                var warnings = ExpeditionPlanner.FindWarningRemnants(snap.Remnants,
                    new HashSet<string>(cfg.WarnKeys ?? new(), StringComparer.OrdinalIgnoreCase));
                if (warnings.Any(w => plan.Steps.Any(s => NumVec2.Distance(s.Grid, w.Grid) <= radius + 1.5f)))
                {
                    ClearExpeditionSearchLocked();
                    plan = null;
                }
            }
            RebuildExpeditionOverlay(snap, plan);
        }
    }

    // World-thread only: discard the old area's read cache and cancel its asynchronous suggestions.
    private void ResetExpedition()
    {
        if (_expArea == 0 && _expSnap == Poe2Expedition.Snapshot.None) return;
        lock (_expLock)
        {
            ClearExpeditionSearchLocked();
            _expSnap = Poe2Expedition.Snapshot.None;
            _expTerrain = null;
            _expSettings = null;
        }
        _expedition.Reset();
        _expArea = 0;
        _expAreaHash = 0;
        _nextExpeditionRead = 0;
    }

    private void RebuildExpeditionOverlay(Poe2Expedition.Snapshot snap, ExpeditionPlanner.PlanResult? plan)
    {
        var cfg = _settings.Expedition;
        if (!cfg.Enabled || !snap.HasEncounter || snap.Detonated) { _expOverlay = null; return; }

        var radiusGrid = cfg.RadiusOverrideGrid > 1f ? cfg.RadiusOverrideGrid : snap.AutoRadiusGrid;
        var radiusWorld = radiusGrid * Poe2.WorldToGridRatio;
        var warnSet = new HashSet<string>(cfg.WarnKeys ?? new(), StringComparer.OrdinalIgnoreCase);
        var warnings = ExpeditionPlanner.FindWarningRemnants(snap.Remnants, warnSet)
            .Select(w => new ExpeditionWarningMark(w.Grid, w.World, w.Reason))
            .ToArray();

        var steps = plan is { Steps.Count: > 0 }
            ? plan.Steps.Select(s =>
            {
                bool matched = snap.PlacedExplosives.Any(pe =>
                {
                    float dx = pe.X / Poe2.WorldToGridRatio - s.Grid.X;
                    float dy = pe.Y / Poe2.WorldToGridRatio - s.Grid.Y;
                    return dx * dx + dy * dy <= 25f;
                });
                return new ExpeditionStepMark(s.Index, s.Grid, s.World, matched);
            }).ToArray()
            : Array.Empty<ExpeditionStepMark>();

        if (steps.Length == 0 && snap.PlacedExplosives.Count == 0 && (!cfg.ShowWarningRemnants || warnings.Length == 0))
        {
            _expOverlay = null;
            return;
        }

        _expOverlay = new ExpeditionOverlayData(
            snap.DetonatorGrid,
            snap.DetonatorWorld,
            radiusGrid,
            radiusWorld,
            steps,
            snap.PlacedExplosives,
            warnings,
            cfg.ShowPlannedCircles,
            cfg.ShowPlacedCircles,
            cfg.MergeOverlappingCircles,
            cfg.ShowPathInWorld,
            cfg.ShowPathOnMap,
            cfg.ShowWarningRemnants,
            cfg.PlannedCircleColor,
            cfg.PlacedCircleColor,
            cfg.WorldPathColor,
            cfg.MapPathColor);
    }

    private object HandleExpeditionAction(string action)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "start": return StartExpeditionSearch();
            case "stop":  StopExpeditionSearch();  return new { ok = true, state = "stopped" };
            case "clear": ClearExpeditionSearch(); return new { ok = true, state = "empty" };
            default: return new { ok = false, error = "unknown action" };
        }
    }

    // Caller holds _expLock. A new route begins at the detonator before explosive placement.
    private string? ExpeditionStartBlock()
    {
        var cfg = _settings.Expedition;
        if (_shutdown || !cfg.Enabled) return "Enable the Expedition planner first.";
        if (!ReferenceEquals(cfg, _expSettings) || !_expSnap.HasEncounter || _expSnap.Detonated)
            return "Waiting for an active Expedition encounter.";
        if (_expTerrain == null) return "Waiting for terrain data.";
        if (_expSnap.PlacedExplosives.Count > 0 || (_expSnap.CounterVerified && _expSnap.RemainingExplosives < _expSnap.TotalExplosives))
            return "Start the search before placing explosives.";
        if (!_expSnap.CounterVerified && cfg.ExplosivesOverride <= 0)
            return "Waiting for the explosive counter, or enter an explosives override.";
        if (_expSnap.CounterVerified && _expSnap.RemainingExplosives <= 0) return "No explosives remaining.";
        if (_expCts != null) return _expSearching ? "A search is running." : "Waiting for the previous search to stop.";
        return null;
    }

    private object StartExpeditionSearch()
    {
        Poe2Expedition.Snapshot snap;
        ExpeditionSettings cfg;
        Poe2Live.TerrainData? terrain;
        ExpeditionPlanner.Config plannerCfg;
        CancellationTokenSource cts;
        lock (_expLock)
        {
            if (ExpeditionStartBlock() is { } error) return new { ok = false, error };
            snap = _expSnap;
            cfg = _settings.Expedition;
            terrain = _expTerrain;
            plannerCfg = cfg.ToPlannerConfig();
            cts = new CancellationTokenSource();
            _expCts = cts;
            _expPlan = null;
            _expOverlay = null;
            _expSearching = true;
        }
        // Capture a single immutable read snapshot. Workers never access any live-memory reader or UI.
        var token = cts.Token;
        var explosives = cfg.ExplosivesOverride > 0 && snap.CounterVerified
            ? Math.Min(cfg.ExplosivesOverride, snap.RemainingExplosives) : cfg.ExplosivesOverride;

        _ = Task.Run(async () =>
        {
            try
            {
                var final = await ExpeditionPlanner.SolveAsync(
                    snap, terrain, plannerCfg,
                    explosivesOverride: explosives,
                    radiusOverride: cfg.RadiusOverrideGrid,
                    rangeOverride: cfg.RangeOverrideGrid,
                    onBest: plan =>
                    {
                        lock (_expLock)
                            if (!token.IsCancellationRequested && ReferenceEquals(_expCts, cts) &&
                                ReferenceEquals(_settings.Expedition, cfg) &&
                                (_expPlan == null || plan.TotalScore >= _expPlan.TotalScore)) _expPlan = plan;
                    },
                    ct: token).ConfigureAwait(false);
                lock (_expLock)
                    if (!token.IsCancellationRequested && ReferenceEquals(_expCts, cts) &&
                        ReferenceEquals(_settings.Expedition, cfg)) _expPlan = final;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Console.Error.WriteLine($"Expedition search failed: {ex.Message}"); }
            finally
            {
                lock (_expLock)
                {
                    if (ReferenceEquals(_expCts, cts)) { _expSearching = false; _expCts = null; }
                    cts.Dispose();
                }
            }
        });
        return new { ok = true, state = "searching" };
    }

    private void StopExpeditionSearch()
    {
        lock (_expLock)
        {
            _expCts?.Cancel();
            _expSearching = false;
            if (_expPlan is { } p) _expPlan = p with { Running = false };
        }
    }

    private void ClearExpeditionSearch()
    {
        lock (_expLock) ClearExpeditionSearchLocked();
    }

    private void ClearExpeditionSearchLocked()
    {
        _expCts?.Cancel();
        _expSearching = false;
        _expPlan = null;
        _expOverlay = null;
    }

    private object ExpeditionJson()
    {
        var snap = _expSnap;
        var plan = _expPlan;
        var cfg = _settings.Expedition;
        string? startBlockedReason;
        lock (_expLock) startBlockedReason = ExpeditionStartBlock();
        var warnSet = new HashSet<string>(cfg.WarnKeys ?? new(), StringComparer.OrdinalIgnoreCase);

        var presentDangerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in snap.Remnants)
            foreach (var d in ExpeditionPlanner.DangerCatalog)
                if (r.Mods.Any(m => d.ModSubstrings.Any(sub => m.Contains(sub, StringComparison.OrdinalIgnoreCase))))
                    presentDangerKeys.Add(d.Key);

        return new
        {
            hasEncounter = snap.HasEncounter,
            startBlockedReason,
            counterVerified = snap.CounterVerified,
            detonated = snap.Detonated,
            isLogbook = snap.IsLogbook,
            searchState = _expSearching ? "searching" : (plan is { Steps.Count: > 0 } ? "stopped" : "empty"),
            detonator = new { x = (int)MathF.Round(snap.DetonatorGrid.X), y = (int)MathF.Round(snap.DetonatorGrid.Y) },
            totalExplosives = cfg.ExplosivesOverride > 0 ? cfg.ExplosivesOverride : snap.TotalExplosives,
            autoExplosives = snap.TotalExplosives,
            remainingExplosives = snap.RemainingExplosives,
            placedExplosives = snap.PlacedExplosives.Count,
            radiusBonusPct = snap.RadiusBonusPct,
            rangeBonusPct = snap.RangeBonusPct,
            radiusGrid = cfg.RadiusOverrideGrid > 1f ? cfg.RadiusOverrideGrid : snap.AutoRadiusGrid,
            rangeGrid = cfg.RangeOverrideGrid > 1f ? cfg.RangeOverrideGrid : snap.AutoRangeGrid,
            remnantCount = snap.Remnants.Count,
            runicCount = snap.Targets.Count(t => t.Kind == Poe2Expedition.TargetKind.RunicMonster),
            chestCount = snap.Targets.Count(t => t.Kind is >= Poe2Expedition.TargetKind.ChestCurrency and <= Poe2Expedition.TargetKind.ChestOther),
            caveCount = snap.Targets.Count(t => t.Kind == Poe2Expedition.TargetKind.Cave),
            bossCount = snap.Targets.Count(t => t.Kind == Poe2Expedition.TargetKind.Boss),
            monolithCount = snap.Targets.Count(t => t.Kind == Poe2Expedition.TargetKind.Monolith),
            monolithTotalEx = Math.Round(snap.Targets.Where(t => t.Kind == Poe2Expedition.TargetKind.Monolith).Sum(t => t.ValueEx), 1),
            warningCount = ExpeditionPlanner.FindWarningRemnants(snap.Remnants, warnSet).Count,
            presentDangerKeys = presentDangerKeys.ToArray(),
            remnants = snap.Remnants.Select(r => new
            {
                id = r.Id,
                x = (int)MathF.Round(r.Grid.X),
                y = (int)MathF.Round(r.Grid.Y),
                warning = ExpeditionPlanner.MatchWarningReason(r.Mods, warnSet),
                mods = r.Mods.Select(m => m.Replace("ExpeditionRelicUpside", "+").Replace("ExpeditionRelicDownside", "-")).ToArray(),
            }),
            plan = plan == null ? null : new
            {
                totalScore = Math.Round(plan.TotalScore, 2),
                totalMonolithEx = Math.Round(plan.TotalMonolithEx, 1),
                warningsHit = plan.TotalWarningsHit,
                iterations = plan.Iterations,
                elapsedMs = Math.Round(plan.ElapsedMs, 0),
                running = _expSearching,
                steps = plan.Steps.Select(s => new
                {
                    index = s.Index,
                    x = (int)MathF.Round(s.Grid.X),
                    y = (int)MathF.Round(s.Grid.Y),
                    scoreDiff = Math.Round(s.ScoreDiff, 2),
                    runningScore = Math.Round(s.RunningScore, 2),
                    newRemnants = s.NewRemnants,
                    newLoot = s.NewLoot,
                    warnings = s.WarningHits,
                    monolithEx = Math.Round(s.MonolithEx, 1),
                    note = s.Note,
                }),
            },
            dangerCatalog = ExpeditionPlanner.DangerCatalog.Select(d => new { key = d.Key, label = d.Label }),
            upsideCatalog = ExpeditionPlanner.UpsideCatalog.Select(u => new { key = u.Key, label = u.Label, defMult = u.DefaultMult, defInc = u.DefaultInc }),
            settings = cfg,
        };
    }

    /// <summary>
    /// Build the priced ground-item label set (world rate): for each dropped UNIQUE (its art basename
    /// read by Poe2Live), look up the name + Exalted value in the PriceBook and emit a label at the item's
    /// world position. The label shows the resolved unique name (so UNIDENTIFIED uniques reveal what they
    /// are) + value, and flags Highlight when the value clears the configured threshold (→ border). Gated
    /// by the GroundItems setting; cheap (a dictionary lookup per drop, no memory reads here).
    /// </summary>
    private List<ItemLabelSpec> BuildItemLabels()
    {
        var labels = new List<ItemLabelSpec>();
        var cfg = _settings.GroundItems;
        if (!cfg.Enabled) return labels;
        // User-enabled value categories (group keys). Empty ⇒ no priced labels (rare scoring still runs).
        var enabled = cfg.Categories is { Count: > 0 }
            ? new HashSet<string>(cfg.Categories, StringComparer.OrdinalIgnoreCase) : null;
        foreach (var e in _entities)
        {
            // Magic/rare drops: no market price per drop. Identified → "worth picking up" from the mods'
            // tiers (RareItemScorer); unidentified rare → flag a top base at high item level. Drawn
            // world-projected, like the unID-unique reveal.
            if (e.ItemBase is { } itemBase && e.Rarity is Poe2Live.Rarity.Magic or Poe2Live.Rarity.Rare)
            {
                if (!cfg.Rares.Enabled) continue;
                if (e.ItemMods is { Count: > 0 } itemMods)
                {
                    if (Pricing.RareItemScorer.Score(itemBase, itemMods, cfg.Rares) is { } verdict
                        && JudgeRare(itemBase, e.ItemLevel, itemMods.ToArray(), verdict).Worth
                        && _live.TryBarComponents(e.Address, out var rareRender, out _))
                    {
                        var hits = string.Join(" · ", verdict.Hits.Take(Math.Max(1, cfg.Rares.MaxShownMods)));
                        labels.Add(new ItemLabelSpec(rareRender, UiText.T("Worth picking up"), hits, Highlight: true, ShowName: true, TagText: e.ItemName ?? ""));
                    }
                }
                else if (!e.ItemIdentified && e.Rarity == Poe2Live.Rarity.Rare && cfg.Rares.UnidTopBases
                    && e.ItemLevel >= cfg.Rares.UnidMinItemLevel && ItemTierTable.Shared.IsTopBase(itemBase)
                    && _live.TryBarComponents(e.Address, out var baseRender, out _))
                {
                    var title = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        UiText.T("ilvl {0} top base"), e.ItemLevel);
                    labels.Add(new ItemLabelSpec(baseRender, title, e.ItemName is { Length: > 0 } bn ? GameLocale.ItemName(bn) : "",
                        Highlight: false, ShowName: true, TagText: e.ItemName ?? ""));
                }
                continue;
            }
            // White bases at a high item level: poe.ninja has no price for them, a community sheet does.
            if (e.Rarity == Poe2Live.Rarity.Normal && cfg.Rares.ValuableBases
                && Pricing.BaseValueTable.Chaos(e.ItemName, e.ItemLevel) is { } baseChaos
                && _live.TryBarComponents(e.Address, out var whiteRender, out _))
            {
                labels.Add(new ItemLabelSpec(whiteRender, BaseValueText(baseChaos, e.ItemLevel),
                    e.ItemName is { Length: > 0 } wn ? GameLocale.ItemName(wn) : "",
                    Highlight: baseChaos >= 15, ShowName: true, TagText: e.ItemName ?? ""));
                continue;
            }
            if (enabled is null || !_priceBook.IsLoaded) continue;
            // Needs at least an art (uniques) or a rendered name (everything else) to resolve.
            if (e.ItemArt is not { Length: > 0 } && e.ItemName is not { Length: > 0 }) continue;

            // RESOLVE by the rendered base NAME for everything EXCEPT uniques. Currency/runes/essences share
            // one .dds art across tiers, so art mis-prices them (a plain Exalted read as Perfect's 678ex);
            // the exact name does not. UNIQUES use art — each unique has its own icon (no collision) AND an
            // unidentified unique's name is hidden by the game, so art is the only key that works for them.
            var isUnique = e.Rarity == Poe2Live.Rarity.Unique;
            // When values are anchored to the game's loot tags, the world-projected label is reserved for
            // UNIDENTIFIED uniques only — the game hides their name, so there's no tag text to match. Every
            // other priced drop (currency/runes/essences/identified uniques) is drawn on its loot tag in
            // UpdateLootTags instead, so skip it here to avoid a double label.
            if (cfg.AnchorValuesToTags && !(isUnique && !e.ItemIdentified)) continue;
            var lookup = isUnique
                ? _priceBook.TryByArt(e.ItemArt, e.ItemName)
                : (e.ItemName is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
            if (lookup is not { } pr) continue;
            var group = CategoryGroup(pr.Category);
            if (!enabled.Contains(group)) continue;                 // category group toggled off
            if (pr.Exalted < GroundFloor(group)) continue;          // below this bucket's value floor (Unique/Currency/Other)
            if (!_live.TryBarComponents(e.Address, out var render, out _)) continue;
            // Reveal the NAME only for an UNIDENTIFIED unique (the game's tag hides it). Everything else —
            // identified uniques, currency, runes, essences, … — draws a value-only chip over the drop.
            var showName = isUnique && !e.ItemIdentified;
            var value = _priceBook.Format(pr.Exalted);
            var thin = pr.LowConfidence(cfg.MinSupply);
            if (thin) value += " ?";
            labels.Add(new ItemLabelSpec(render, GameLocale.ItemName(pr.Name), value, pr.Exalted >= cfg.HighlightMinEx && !thin, ShowName: showName,
                Color: ValueTierColor(pr.Exalted, thin), TagText: e.ItemName ?? ""));
        }
        return labels;
    }

    /// <summary>"ilvl 84 · 20 c": a white base's sheet price, in the usual units.</summary>
    private string BaseValueText(double chaos, int itemLevel) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, UiText.T("ilvl {0} base {1}"), itemLevel,
            _priceBook.ExPerChaos > 1 ? _priceBook.Format(chaos * _priceBook.ExPerChaos) : $"{chaos:0} c");

    /// <summary>Map a PriceBook category (the poe.ninja overview TYPE string — "Currency", "UniqueWeapons",
    /// "SoulCores", …) to the user-facing ground-item GROUP key (<see cref="GroundItemSettings.Categories"/>).
    /// The unique sub-types collapse to "Uniques"; the rest pass through. (Earlier this switched on poe2scout's
    /// lowercase names and so returned "Other" for every poe.ninja type — the bug that hid all non-uniques.)</summary>
    private static string CategoryGroup(string category)
    {
        if (category.StartsWith("Unique", StringComparison.OrdinalIgnoreCase)) return "Uniques";
        return category switch
        {
            "PrecursorTablets" => "Tablets",
            "Currency"   => "Currency",
            "Forgemarks" => "Forgemarks",
            "Runes"      => "Runes",
            "SoulCores"  => "SoulCores",
            "Essences"   => "Essences",
            "Fragments"  => "Fragments",
            "UncutGems"  => "UncutGems",
            "Delirium"   => "Delirium",
            "Breach"     => "Breach",
            "Ritual"     => "Ritual",
            "Abyss"      => "Abyss",
            "Expedition" => "Expedition",
            "Verisium"   => "Verisium",
            "Idols"      => "Idols",
            "LineageSupportGems" => "Gems",
            _ => "Other",
        };
    }

    /// <summary>The Exalted value FLOOR for a group, from its threshold bucket (Uniques / Currency / Other).</summary>
    private double GroundFloor(string group) => group switch
    {
        "Uniques"  => _settings.GroundItems.UniqueMinEx,
        "Currency" => _settings.GroundItems.CurrencyMinEx,
        _          => _settings.GroundItems.OtherMinEx,
    };

    /// <summary>Too few for sale or recently traded for the price to mean much (the shared
    /// <see cref="GroundItemSettings.MinSupply"/> threshold): shown with a "?" and never highlighted.</summary>
    private bool Thin(Pricing.PriceResult p) => p.LowConfidence(_settings.GroundItems.MinSupply);

    /// <summary>Parse a "#RRGGBB" hex colour to packed 0xFFRRGGBB once (opacity = 1, matching the old
    /// per-frame ParseColor(hex, 1f) for HP bars). Falls back to opaque white on a malformed string.</summary>
    private static uint PackColor(string hex)
    {
        if (hex is { Length: >= 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        return 0xFFFFFFFFu;
    }

    /// <summary>
    /// Auto-flask: press the life/mana flask key when the corresponding pool drops below its
    /// threshold. Hard-gated: enabled + PoE2 is the foreground window + per-flask cooldown.
    /// The life flask's trigger pool is selectable (LifeFlaskMode): Health%, Energy Shield%, or
    /// Either — ES is ignored on builds with no ES pool, so "Either" is safe for a pure-life build.
    /// </summary>
    // Set on the world thread, read by the render thread's auto-flask: nothing to drink for in a hideout.
    private volatile bool _inHideout;

    private void TickAutoFlask(nint localPlayer)
    {
        // No plausible vitals read (Life component missing, or vital offsets drifted past the auto-
        // relocation's reach): DON'T fire — firing on unknown HP would either spam or never trigger.
        // Surface it so a post-patch break is visible instead of silently "armed but never fires".
        if (_liveRender.PlayerVitals(localPlayer) is not { } v)
        {
            _flaskNote = "paused (vitals unreadable — offsets may have drifted)";
            return;
        }
        _hpPct = v.HpPct; _manaPct = v.ManaPct; _esPct = v.EsPct;

        if (!_autoFlask) { _flaskNote = _inputEnabled ? "OFF (F8)" : "OFF (research mode)"; return; }
        if (v.HpCur <= 0) { _flaskNote = "paused (character dead)"; return; }
        if (GetForegroundWindow() != _gameHwnd) { _flaskNote = "paused (PoE2 not focused)"; return; }
        if (_inHideout) { _flaskNote = "paused (hideout)"; return; }
        _flaskNote = "armed";

        // Which pool(s) the single life-flask key watches. ES only participates when a real ES pool is
        // present (HasEs) — a build with no shield never trips the ES branch even in "Either" mode.
        var hpLow = v.HpPct < _settings.LifeThresholdPct;
        var esLow = v.HasEs && v.EsPct < _settings.EsThresholdPct;
        var (lifeTrigger, lifeReason) = _settings.LifeFlaskMode switch
        {
            "EnergyShield" => (esLow, $"es@{v.EsPct:F0}%"),
            "Either"       => (hpLow || esLow, hpLow ? $"life@{v.HpPct:F0}%" : $"es@{v.EsPct:F0}%"),
            _              => (hpLow, $"life@{v.HpPct:F0}%"), // "Health" (default)
        };

        var now = DateTime.UtcNow;
        if (lifeTrigger && now - _lifeFiredAt >= TimeSpan.FromMilliseconds(_settings.LifeCooldownMs))
        {
            _flaskNote = SendInputNative.TryTap((ushort)_settings.LifeKey) ? lifeReason : "life input failed";
            _lifeFiredAt = now;
        }
        if (v.ManaPct < _settings.ManaThresholdPct &&
            now - _manaFiredAt >= TimeSpan.FromMilliseconds(_settings.ManaCooldownMs))
        {
            _flaskNote = SendInputNative.TryTap((ushort)_settings.ManaKey) ? $"mana@{v.ManaPct:F0}%" : "mana input failed";
            _manaFiredAt = now;
        }
    }

    /// <summary>Poll overlay hotkeys: F8 auto-flask toggle, F9 quit, F12 dashboard, F6/F7 path targets.
    /// Map calibration is web-config-only (no in-game keys, to avoid accidental presses).</summary>
    private void HandleHotkeys()
    {
        // F8 master kill-switch for auto-flask (debounced).
        if (_inputEnabled && Down(0x77) && DateTime.UtcNow >= _nextToggleAt)
        {
            _autoFlask = !_autoFlask;
            _nextToggleAt = DateTime.UtcNow.AddMilliseconds(300);
            _settings.AutoFlaskEnabled = _autoFlask;   // persist so the choice survives a restart
            _settings.Save();
            Console.WriteLine($"\nAuto-flask: {(_autoFlask ? "ON" : "OFF")}");
        }
        // F9 quits the overlay (besides the tray-icon Exit).
        if (Down(0x78)) { Console.WriteLine("\nF9 — exiting."); RequestShutdown(); }

        // F12 opens the web dashboard in the default browser — only while PoE2 is the foreground
        // window (debounced). Purely launches a browser; sends nothing to the game.
        if (Down(0x7B) && DateTime.UtcNow >= _nextBrowserAt
            && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd)
        {
            _nextBrowserAt = DateTime.UtcNow.AddMilliseconds(800);
            OpenDashboard();
        }

        var expKey = ExpeditionSettings.CalculateHotkeyVk(_settings.Expedition.CalculateHotkey);
        var pressed = expKey != 0 && Down(expKey);
        if (pressed && _expHotkeyDown != expKey && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd &&
            _settings.Expedition.Enabled && _expSnap.HasEncounter && !_expSnap.Detonated)
            _ = StartExpeditionSearch();
        _expHotkeyDown = pressed ? expKey : 0;

        // F6 adds the nearest not-yet-selected landmark to the path selection; F7 clears it.
        // Both debounced.
        if (DateTime.UtcNow >= _nextPathKeyAt)
        {
            if (Down(AddNearestVk))
            {
                AddNearestPathTarget();
                _nextPathKeyAt = DateTime.UtcNow.AddMilliseconds(300);
            }
            else if (Down(ClearPathsVk))
            {
                ClearPathTargets();
                _nextPathKeyAt = DateTime.UtcNow.AddMilliseconds(300);
            }
        }

        // Atlas tile inspector: F10 = dump the tile under the cursor (map/content/biome/flags) as an
        // on-atlas tooltip so you can see what to set as a web-UI filter.
        if (Down(0x79) && DateTime.UtcNow >= _nextInspectAt) // F10
        {
            _nextInspectAt = DateTime.UtcNow.AddMilliseconds(250);
            AtlasRoutePick();
        }
    }

    /// <summary>F10: pick the atlas tile under the cursor and advance the route workflow (START → END → reset).
    /// Inverts the same projection the renderer draws with (relPos = screen / scale) to map the cursor into
    /// canvas space, then picks the tile whose box CONTAINS it (fallback: nearest centre). Stores the pick by
    /// GRID coord so the route survives pan/zoom and tiles going off-screen. (No on-screen tile-details
    /// tooltip — that interfered with the point-to-point selection; the pick is just echoed to the console.)</summary>
    private void AtlasRoutePick()
    {
        if (_inGameStateForApi == 0 || !GetCursorPos(out var pt)) { Console.WriteLine("\n[atlas route] not in game."); return; }
        // Invert the shared projection: for screen = relPos × scale (offset/shear/persp = 0), relPos = screen/scale.
        var proj = AtlasProjection();
        double scaleX = Math.Abs(proj[0]) > 1e-6 ? proj[0] : 1, scaleY = Math.Abs(proj[4]) > 1e-6 ? proj[4] : 1;
        double curX = pt.X / scaleX, curY = pt.Y / scaleY; // cursor in canvas/relPos units

        Poe2Atlas.AtlasNodeLive? bestIn = null, bestAny = null; double bdIn = 1e18, bdAny = 1e18;
        foreach (var n in _atlas.ReadNodes(_inGameStateForApi))
        {
            // Consider EVERY node (not just the local-Visible ones): the game leaves the visible bit OFF for
            // undiscovered / fog-of-war tiles even though it draws them at a valid relPos, so filtering it made
            // F10 skip fogged tiles and snap to the nearest visible neighbour. Routing must reach those tiles.
            if (!float.IsFinite(n.X) || !float.IsFinite(n.Y)) continue;
            double dx = curX - n.X, dy = curY - n.Y, d = dx * dx + dy * dy;
            if (d < bdAny) { bdAny = d; bestAny = n; }     // nearest centre (fallback)
            double hw = (n.W > 1 ? n.W : 40) * 0.5, hh = (n.H > 1 ? n.H : 40) * 0.5; // tile half-extents (canvas units)
            if (Math.Abs(dx) <= hw && Math.Abs(dy) <= hh && d < bdIn) { bdIn = d; bestIn = n; } // cursor inside the tile box
        }
        if ((bestIn ?? bestAny) is not { } b) { Console.WriteLine("\n[atlas route] no tile under cursor (is the Atlas open?)."); return; }

        // Dump the hovered tile's full identity so the user can set web-UI filters even when the display
        // name is unusual: the REAL map name (WorldAreas +0x08), the raw internal code (never localized,
        // always a safe match key), the rolled content tags, biome and grid coord.
        var content = b.Tags.Count > 0 ? string.Join(", ", b.Tags) : "(none)";
        Console.WriteLine($"\n[atlas tile] \"{b.MapName}\"  code={b.MapCode}  kind={b.Kind}  grid={b.Grid}  biome={b.Biome}");
        // Status cross-validation (improvement 1): deeper-model accessible/completed vs the element flag bits.
        Console.WriteLine($"            accessible={b.Accessible} completed={b.Completed}  (elem flags=0x{b.Flags:X2}: unlocked={b.Unlocked} visited={b.Visited})");
        Console.WriteLine($"             content: {content}");
        Console.WriteLine($"             web-UI filters -> Map: \"{b.MapName}\"" + (b.Tags.Count > 0 ? $"   Content: {content}" : ""));

        // 1st press → set START · 2nd press → set END (route computed each tick) · 3rd → reset. The grids
        // are read by the world thread (UpdateAtlas/BuildAtlasRoute), so mutate them under _atlasLock —
        // a nullable int-tuple isn't a torn-read-safe field.
        string stage;
        lock (_atlasLock)
        {
            if (_atlasStartGrid is null) { _atlasStartGrid = b.Grid; _atlasGoalGrid = null; stage = $"START = {b.Grid} '{b.MapName}'  (F10 another tile to set END)"; }
            else if (_atlasGoalGrid is null) { _atlasGoalGrid = b.Grid; stage = $"END = {b.Grid} '{b.MapName}'  (routing from {_atlasStartGrid}; F10 again to reset)"; }
            else { _atlasStartGrid = null; _atlasGoalGrid = null; stage = "route RESET (F10 a tile to set a new START)"; }
        }
        Console.WriteLine($"\n[atlas route] {stage}");
    }

    /// <summary>The atlas projection, derived LIVE from the game window height and live atlas zoom:
    /// screen = relPos × (UIscale×zoom), UIscale = winH/1600. Pure uniform scale, NO offset — relPos
    /// already has pan baked in and the canvas origin sits at screen (0,0) (the long-proven 1080p default
    /// was scale≈0.572 / offset 0). This is what lines up at any resolution with no hand-calibration.
    /// The node position is the upper-left of a standard 40×40 icon. Center the overlay on that icon.</summary>
    private double[] AtlasProjection()
    {
        float uiScale = _window.Height > 0 ? _window.Height / 1600f : 1080f / 1600f;
        float scale = uiScale * (_atlasZoom > 0.01f ? _atlasZoom : 0.85f);
        float center = 20f * scale;
        return new double[] { scale, 0, center, 0, scale, center, 0, 0 };
    }

    // ── Unified navigation-target selection (draw-only guidance, multi-select). ──────────────
    // Model: _navTargets is one list built each world tick from BOTH tile landmarks AND entity POIs,
    // each addressed by a STABLE STRING id ("t:<path>" / "e:<entityId>"). _selectedIds is the ordered
    // set of selected ids; an id's position in that list is its color SLOT (0..7), so each selected
    // target draws its own A* route + legend swatch in its own color. F6 adds the nearest not-yet-
    // selected target; F7 clears all; clicking a legend row toggles that target. The selection is
    // capped at MaxSelectedTargets (palette size) so colors stay distinct and per-tick planning is
    // bounded. On a zone change the selection is cleared and the persistent auto-nav patterns re-
    // select matching targets.

    /// <summary>
    /// Build the unified navigation-target list for this world tick: every tile landmark first, then
    /// qualifying entity POIs nearest-first. An entity qualifies (is selectable) when it's alive AND
    /// (game-flagged POI, OR a unique monster, OR its display rule has the Auto-path flag). Each target
    /// carries <see cref="NavTarget.AutoPath"/> — true when its display rule opts into auto-pathing —
    /// which drives the zone-entry auto-selection (replacing the old AutoNavPatterns list). Deduped by id.
    /// </summary>
    /// <summary>Whether an Expedition2 monolith entity clears the configured whole-structure value gate
    /// for auto-pathing. A monolith passes iff <see cref="UpdateMonoliths"/> published a surviving marker
    /// for it this tick (markers below <c>MinValueEx</c> are dropped there). Non-monolith entities — and a
    /// 0 gate (the default) — always pass, so existing behavior is unchanged unless the user opts in.</summary>
    private bool MonolithNavAllowed(in Poe2Live.EntityDot e)
    {
        if (!_settings.Monoliths.Enabled || _settings.Monoliths.MinValueEx <= 0) return true;
        if (e.Metadata.IndexOf("Expedition2Encounter", StringComparison.OrdinalIgnoreCase) < 0) return true;
        foreach (var mk in _monoRender.Markers)
            if (NumVec2.DistanceSquared(mk.Grid, e.Grid) < 1f) return true;  // same-tick grid → exact match
        return false;
    }

    private IReadOnlyList<Poe2Live.Landmark> ActiveLandmarks(IReadOnlyList<Poe2Live.Landmark> landmarks, NumVec2 player)
    {
        List<Poe2Live.Landmark>? filtered = null;
        for (var i = 0; i < landmarks.Count; i++)
        {
            var landmark = landmarks[i];
            if (landmark.Path == SupplyTerrain.Path)
            {
                var center = landmark.Center;
                // Also retire a false lead once the player has checked the center of the block.
                if (NumVec2.DistanceSquared(player, center) <= 25 * 25)
                    _retiredSupplyEstimates.Add(center);
                if (_retiredSupplyEstimates.Any(point => SupplyTerrain.Contains(center, point)))
                {
                    filtered ??= landmarks.Take(i).ToList();
                    continue;
                }
                if (_terrain != null && !_supplyApproaches.ContainsKey(center))
                    _supplyApproaches[center] = SupplyTerrain.Approach(_terrain, center);
            }
            filtered?.Add(landmark);
        }
        return filtered ?? landmarks;
    }

    private List<NavTarget> BuildNavTargets(NumVec2 player, string areaCode, AutoRadarSettings autoRadar)
    {
        var targets = new List<NavTarget>(_landmarks.Count + 16);
        var seen = new HashSet<string>();

        // (a) Tile landmarks — id "t:<key>" (per-cluster). Auto-path when a Tile rule opts in.
        foreach (var lm in _landmarks)
        {
            var id = "t:" + lm.Key;
            if (!seen.Add(id)) continue;
            var tileRule = _displayRules.ResolveTile(lm.Path, requireMatch: false);
            if (tileRule?.Hide == true) continue;
            var autoPath = (tileRule?.Navigable ?? false) ||
                (lm.Community && _settings.AutoRouteCommunityLandmarks);
            targets.Add(new NavTarget(id, LandmarkLabel(lm), lm.Center, lm.Path, IsEntity: false, AutoPath: autoPath,
                IsCommunity: lm.Community, UserDefined: lm.UserDefined, CanonicalName: lm.CuratedName ?? lm.Name));
        }

        // (b) Entity POIs — id "e:<entityId>", nearest-first. Selectable if POI/unique/Auto-path rule;
        // AutoPath true only when the matched rule's Auto-path flag is set.
        var includeCommunity = _settings.ShowCommunityLandmarks || autoRadar.Enabled;
        var entityTargets = new List<NavTarget>();
        var communityByMeta = includeCommunity ? new Dictionary<string, string?>(StringComparer.Ordinal) : null;
        foreach (var e in _entities)
        {
            if (AutoRadarMatcher.IsCompleted(e) || Poe2Live.IsAbyssCrack(e.Metadata)) continue; // ~15 segments per crack: navigate to the pit
            var rule = _displayRules.Resolve(e);
            if (rule?.Hide == true || (Poe2Live.IsSupplyChest(e.Metadata) && rule is not { Hide: false })) continue;
            string? community = null;
            if (communityByMeta != null && !communityByMeta.TryGetValue(e.Metadata, out community))
                communityByMeta[e.Metadata] = community = RadarTargetCatalog.Shared.TryMatchEntity(areaCode, e.Metadata);
            var eligible = MonolithNavAllowed(e);
            var nav = eligible && ((rule?.Navigable ?? false) || (community != null && _settings.AutoRouteCommunityLandmarks));
            var boss = e.Category == Poe2Live.EntityCategory.Monster && e.Rarity == Poe2Live.Rarity.Unique;
            var transition = e.Category == Poe2Live.EntityCategory.Transition;
            if (!e.Poi && !boss && !transition && !nav && community == null) continue;
            var target = EntityNavTarget(e, community, nav, eligible);
            if (seen.Add(target.Id)) entityTargets.Add(target);
        }
        targets.AddRange(entityTargets.OrderBy(t => NumVec2.DistanceSquared(t.Grid, player)));

        return targets;
    }

    private static NavTarget EntityNavTarget(Poe2Live.EntityDot e, string? community, bool autoPath = false, bool eligible = true)
    {
        // Shown in the display language; categories and duplicates are matched on the canonical English name.
        var name = community is null ? EntityLabel(e.Metadata) : GameLocale.Landmark(community);
        return new NavTarget("e:" + e.Id, name, e.Grid, e.Metadata, IsEntity: true, AutoPath: autoPath,
            IsUniqueBoss: e.Category == Poe2Live.EntityCategory.Monster && e.Rarity == Poe2Live.Rarity.Unique,
            IsTransitionEntity: e.Category == Poe2Live.EntityCategory.Transition,
            IsChest: e.Category == Poe2Live.EntityCategory.Chest, IsCommunity: community != null,
            CanonicalName: community ?? EntityLabel(e.Metadata, english: true), AutoEligible: eligible);
    }

    private CampaignMapMarkers? UpdateCampaignNavigation(List<NavTarget> candidates, NumVec2 player, string areaCode,
        AutoRadarSettings settings, bool firstVisit)
    {
        var completedIds = new HashSet<uint>();
        var completed = new List<NavTarget>();
        var clean = _settings.CleanObjectiveMarkers;
        foreach (var e in _entities)
        {
            if (!AutoRadarMatcher.IsCompleted(e)) continue;
            completedIds.Add(e.Id);
            if (!clean) continue;
            // Ordinary dead monsters never represent a static campaign objective.
            if (e.Category == Poe2Live.EntityCategory.Monster && e.Rarity != Poe2Live.Rarity.Unique) continue;
            if (!e.Poi && e.Category is not (Poe2Live.EntityCategory.Chest or Poe2Live.EntityCategory.Monster)) continue;
            var community = RadarTargetCatalog.Shared.TryMatchEntity(areaCode, e.Metadata);
            completed.Add(EntityNavTarget(e, community, eligible: false));
        }
        lock (_navLock)
        {
            _navTargets = _campaignNav.CleanTargets(candidates, completed, clean,
                deduplicateBosses: ZoneGuide.Shared.Area(areaCode) is { Act: > 0 } || areaCode is ['G', >= '1' and <= '6', '_', ..]);
            _campaignNav.Reconcile(_selectedIds, _navTargets, completedIds, clean);
            if (firstVisit && !settings.Enabled)
            {
                foreach (var target in _navTargets)
                {
                    if (_selectedIds.Count >= MaxSelectedTargets) break;
                    if (target.AutoPath && target.AutoEligible && !IsSupplyTarget(target) && !_selectedIds.Contains(target.Id))
                    {
                        _selectedIds.Add(target.Id);
                        _campaignNav.MarkAutomatic(target.Id, category: false);
                    }
                }
            }
            _campaignNav.Sync(_selectedIds, _navTargets, settings, player, MaxSelectedTargets, IsSupplyTarget);
        }
        if (clean)
        {
            var visible = _navTargets.Where(t => !t.IsEntity).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            if (visible.Count != _landmarks.Count) _landmarks = _landmarks.Where(m => visible.Contains("t:" + m.Key)).ToArray();
        }

        var promoted = _campaignNav.Aliases.Where(a => a.Key.StartsWith("t:", StringComparison.Ordinal)).Select(a => a.Value).ToHashSet();
        var labels = new Dictionary<uint, string>();
        foreach (var target in _navTargets)
            if (target.IsEntity && (target.IsCommunity || promoted.Contains(target.Id) || AutoRadarMatcher.ShouldAutoSelect(target, settings)) &&
                uint.TryParse(target.Id.AsSpan(2), out var id)) labels[id] = target.Name;
        var suppressed = new HashSet<uint>();
        foreach (var alias in _campaignNav.Aliases.Keys)
            if (alias.StartsWith("e:", StringComparison.Ordinal) && uint.TryParse(alias.AsSpan(2), out var id)) suppressed.Add(id);
        return labels.Count > 0 || suppressed.Count > 0 ? new CampaignMapMarkers(labels, suppressed) : null;
    }

    /// <summary>Zone change: remember the leaving zone's selection (by its instance hash), then either
    /// RESTORE the selection we previously had for the zone we're entering (so a town round-trip keeps
    /// your pathing) or — on a first visit — seed it from the persistent auto-nav patterns. Trackers are
    /// NOT touched here — the per-tick reconciliation (ReconcileTrackers) syncs them to _selectedIds.</summary>
    private bool OnAreaChanged(uint areaHash)
    {
        int count; bool restored;
        lock (_navLock)
        {
            // Save what was selected in the zone we're leaving, keyed by ITS instance hash.
            if (_selectionAreaHash != 0) RememberZoneSelection(_selectionAreaHash);

            _selectedIds.Clear();
            _trackedSupplies.Clear();
            _campaignNav = new CampaignNavigationState();
            _selectionCapWarned = false;
            _selectionAreaHash = areaHash;

            // Returning to a remembered instance → restore its selection verbatim (the user's explicit
            // choices win, including an intentionally-empty one, so a zone they cleared stays cleared).
            if (areaHash != 0 && _zoneSelections.TryGetValue(areaHash, out var remembered))
            {
                restored = true;
                _campaignNav = remembered.Campaign;
                _trackedSupplies.UnionWith(remembered.TrackedSupplies);
                foreach (var id in remembered.Ids)
                {
                    if (_selectedIds.Count >= MaxSelectedTargets) break;
                    if (!_selectedIds.Contains(id)) _selectedIds.Add(id);
                }
            }
            else
            {
                restored = false;
            }
            count = _selectedIds.Count;
        }
        _selectedPaths = new List<SelectedPath>();
        _trackers.Clear();
        _replanner.DiscardPending();

        if (count > 0)
            Console.WriteLine($"\nNav: restored {count} target(s) on zone change.");
        return !restored;
    }

    private static bool IsSupplyTarget(NavTarget target) =>
        target.MatchKey == SupplyTerrain.Path || Poe2Live.IsSupplyChest(target.MatchKey);

    // Supplies can be revealed after zone entry. Remember which chests have already been selected
    // so toggling a route off, clearing routes, or revisiting the instance keeps that choice.
    private void SelectDiscoveredSupplyChests(AutoRadarSettings settings)
    {
        lock (_navLock)
        {
            // Remove stale estimate routes before allocating a slot to the exact pin.
            _selectedIds.RemoveAll(id => id.StartsWith("t:" + SupplyTerrain.Path + "@", StringComparison.Ordinal)
                && !_navTargets.Any(target => target.Id == id));
            foreach (var target in _navTargets)
            {
                if (!IsSupplyTarget(target) || !(settings.Enabled ? AutoRadarMatcher.ShouldAutoSelect(target, settings) : target.AutoPath)) continue;
                if (_selectedIds.Contains(target.Id))
                {
                    _trackedSupplies.Add(target.Id);
                    continue;
                }
                if (_selectedIds.Count < MaxSelectedTargets &&
                    (settings.Enabled ? _campaignNav.CanAutoSelect(target.Id) : _trackedSupplies.Add(target.Id)))
                {
                    _selectedIds.Add(target.Id);
                    _trackedSupplies.Add(target.Id);
                    _campaignNav.MarkAutomatic(target.Id, settings.Enabled);
                }
            }
        }
    }

    /// <summary>Store the current selection and tracked supplies under <paramref name="hash"/>, evicting the
    /// oldest remembered zone when the table is full. Call under <see cref="_navLock"/>.</summary>
    private void RememberZoneSelection(uint hash)
    {
        if (!_zoneSelections.ContainsKey(hash))
        {
            if (_zoneOrder.Count >= MaxRememberedZones)
            {
                _zoneSelections.Remove(_zoneOrder[0]);
                _zoneOrder.RemoveAt(0);
            }
            _zoneOrder.Add(hash);
        }
        _zoneSelections[hash] = (new(_selectedIds), new(_trackedSupplies), _campaignNav);
    }

    /// <summary>Surfacing matcher fed to Poe2Live: a terrain tile surfaces as a landmark when a user
    /// landmark pattern matches OR a (non-hide) "Tile" display rule with explicit match terms matches.
    /// Returns the label to show (empty string = use the tile's derived name), or null to not surface.</summary>
    private string? TileLandmarkMatch(string tilePath)
    {
        var tr = _displayRules.ResolveTile(tilePath, requireMatch: true);
        return tr is { Hide: false } ? (tr.Label ?? "") : null;
    }

    /// <summary>Distinct terrain-tile paths for the current area (served by /api/tiles for the add-rule
    /// picker). Empty when not in game. Cached per area inside Poe2Live. Runs on the HTTP thread, so it
    /// uses the API's OWN reader stack (_liveApi) — never the world thread's _live.</summary>
    private IReadOnlyList<string> CurrentTilePaths()
        => _areaInstanceForApi != 0 ? _liveApi.TilePaths(_areaInstanceForApi) : Array.Empty<string>();


    /// <summary>F6 (render thread): add the nearest navigation target not already selected into the
    /// selection.</summary>
    private void AddNearestPathTarget()
    {
        var targets = _navTargets;   // one volatile read — work off this fully-built list
        if (targets.Count == 0) return;
        var player = _state.Player;

        // _navTargets isn't fully distance-sorted (tiles come first), so scan for the nearest
        // unselected target by grid distance. Snapshot the selection to test membership.
        var selected = SnapshotSelection();
        var bestId = (string?)null;
        var bestD = float.MaxValue;
        foreach (var t in targets)
        {
            if (selected.Contains(t.Id)) continue;
            var d = NumVec2.DistanceSquared(t.Grid, player);
            if (d < bestD) { bestD = d; bestId = t.Id; }
        }
        if (bestId is not null) ToggleSelectionCore(bestId); // shares the cap check + locked mutate + log
    }

    /// <summary>F7: clear the entire path selection. Only edits _selectedIds (under the lock); the
    /// per-tick reconciliation removes the now-orphaned trackers.</summary>
    private void ClearPathTargets()
    {
        bool wasEmpty;
        lock (_navLock)
        {
            wasEmpty = _selectedIds.Count == 0;
            _selectedIds.Clear();
            _campaignNav.ClearAutomatic();
            _selectionCapWarned = false;
        }
        if (!wasEmpty) Console.WriteLine("\nPath targets: cleared");
    }

    /// <summary>
    /// Toggle a navigation target by its stable id (legend-row click / F6 / API). Delegates to the
    /// single locked toggle core so in-game and API mutations share identical semantics.
    /// </summary>
    private void TogglePathTarget(string id) => ToggleSelectionCore(id);

    /// <summary>
    /// THE one place the selection set is mutated. Adds the id if absent (unless at the cap), removes
    /// it if present — all under <see cref="_navLock"/>. Does NOT touch trackers (those are created/
    /// removed by the tick-thread reconciliation from _selectedIds), so it is safe to call from the
    /// HTTP thread. Returns the new selection labels for logging.
    /// </summary>
    private void ToggleSelectionCore(string id)
    {
        if (string.IsNullOrEmpty(id)) return;

        bool changed;
        string labels;
        lock (_navLock)
        {
            id = _campaignNav.ActiveId(id);
            if (_selectedIds.Remove(id))
            {
                _campaignNav.Dismiss(id);
                _selectionCapWarned = false;
                changed = true;
            }
            else if (_selectedIds.Count >= MaxSelectedTargets)
            {
                if (!_selectionCapWarned)
                {
                    Console.WriteLine($"\nPath targets: selection full ({MaxSelectedTargets}); ignoring add.");
                    _selectionCapWarned = true;
                }
                return; // over cap — ignore the add
            }
            else
            {
                _selectedIds.Add(id);
                _campaignNav.MarkManual(id);
                changed = true;
            }

            labels = _selectedIds.Count == 0 ? "none" : string.Join(", ", _selectedIds.Select(TargetLabel));
        }

        if (changed) Console.WriteLine($"\nPath targets: {labels}");
    }

    /// <summary>Snapshot the current selection ids (under the lock) into a fresh list — the standard
    /// way every reader observes the selection without holding the lock during its work.</summary>
    private List<string> SnapshotSelection()
    {
        lock (_navLock) return new List<string>(_selectedIds);
    }

    /// <summary>
    /// Tick-thread tracker reconciliation: bring the (tick-thread-owned) <see cref="_trackers"/> map in
    /// line with the selection. Creates a <see cref="RouteTracker"/> (and enqueues its initial replan)
    /// for any selected id lacking one, and removes trackers whose id is no longer selected (their
    /// in-flight results are ignored on drain). This is the ONLY code that adds/removes trackers, so
    /// API-thread selection edits never race the tracker map. Takes a selection snapshot.
    /// </summary>
    private void ReconcileTrackers(List<string> selected)
    {
        // Remove trackers no longer selected.
        if (_trackers.Count > 0)
        {
            var live = new HashSet<string>(selected);
            var stale = _trackers.Keys.Where(k => !live.Contains(k)).ToList();
            foreach (var id in stale) _trackers.Remove(id);
        }

        // Create trackers for newly-selected ids and kick off their first plan.
        foreach (var id in selected)
        {
            if (_trackers.ContainsKey(id)) continue;
            var tracker = new RouteTracker();
            _trackers[id] = tracker;
            if (TryResolveTargetGrid(id, out var grid))
                EnqueueReplan(id, tracker, grid);
        }
    }

    /// <summary>
    /// Resolve ANY selected id to its current goal grid against the live world (not just the curated
    /// <see cref="_navTargets"/> menu), so the dashboard can navigate to any entity/landmark:
    /// <list type="bullet">
    /// <item>"t:&lt;path&gt;" → the landmark in <see cref="_landmarks"/> whose Path matches; grid = Center.</item>
    /// <item>"e:&lt;id&gt;" → the entity in <see cref="_entities"/> whose Id matches; grid = Grid.</item>
    /// </list>
    /// Returns false if the id is malformed or the target isn't present this tick (despawned / other
    /// zone) — callers keep the id selected and simply skip planning until it resolves.
    /// </summary>
    private bool TryResolveTargetGrid(string id, out NumVec2 grid)
    {
        grid = default;
        if (string.IsNullOrEmpty(id) || id.Length < 2) return false;

        if (id.StartsWith("t:", StringComparison.Ordinal))
        {
            var key = id[2..];
            foreach (var lm in _landmarks)
                if (lm.Key == key)
                {
                    grid = lm.Path == SupplyTerrain.Path
                        ? _supplyApproaches.GetValueOrDefault(lm.Center, lm.Center)
                        : lm.Center;
                    return true;
                }
            return false;
        }

        if (id.StartsWith("e:", StringComparison.Ordinal))
        {
            if (!uint.TryParse(id[2..], out var entityId)) return false;
            foreach (var e in _entities)
                if (e.Id == entityId && !AutoRadarMatcher.IsCompleted(e)) { grid = e.Grid; return true; }
            return false;
        }

        return false;
    }

    /// <summary>
    /// Per-tick route maintenance — runs on the tick thread, NEVER calls A*. Snapshots the selection
    /// (once, under the lock), reconciles the tracker map to it, then for each selected target:
    /// advance its cursor (cheap), and if a trigger fires and no replan is in flight, enqueue a
    /// BACKGROUND replan toward the target's resolved grid. Then drain finished routes into the
    /// trackers and rebuild <see cref="_selectedPaths"/> from the trackers' cursors.
    /// </summary>
    private void MaintainRoutes(NumVec2 player)
    {
        // Snapshot the selection ONCE; everything below works off this local list (tick-thread only).
        var selected = SnapshotSelection();

        // (a) Bring the tick-thread-owned tracker map in line with the selection (create/remove).
        ReconcileTrackers(selected);

        // (b) Drain completed background routes FIRST, then maintain. Applying a fresh path resets the
        //     cursor to 0; advancing it (in (c) below) in the SAME tick — before RebuildSelectedPaths
        //     reads CurrentPoints — prevents a one-frame "backward tail" pop when the waypoints swap.
        if (_replanner.TryDrainResults(out var results))
        {
            foreach (var r in results)
            {
                if (!_trackers.TryGetValue(r.TargetId, out var tracker) || tracker.RequestToken != r.Token) continue;
                tracker.ApplyResult(r.Waypoints, new NumVec2(r.Goal.x, r.Goal.y));
            }
        }

        // (c) Maintain (advance cursor, cheap) + trigger replans. Resolve each id to its live grid; if it
        //     doesn't resolve this tick (despawned / not yet present) keep it selected but skip planning.
        foreach (var id in selected)
        {
            if (!_trackers.TryGetValue(id, out var tracker)) continue;
            tracker.Maintain(player);
            if (!TryResolveTargetGrid(id, out var goal)) continue;
            if (!tracker.ReplanInFlight && tracker.ShouldReplan(player, goal))
                EnqueueReplan(id, tracker, goal);
        }

        // (d) Cheap rebuild of the draw list from each tracker's current (cursor-advanced) points.
        RebuildSelectedPaths(selected);
    }

    /// <summary>Snapshot the immutable terrain + player/goal and hand a replan request to the worker
    /// (marks the tracker in-flight). No A* on this thread.</summary>
    private void EnqueueReplan(string id, RouteTracker tracker, NumVec2 goal)
    {
        if (_terrain is not { } terrain) return; // can't plan without terrain yet
        var player = _worldPlayer;   // the world tick's current player (this all runs on the world thread)
        var token = ++_routeRequestSequence;
        tracker.MarkReplanRequested(player, token);
        _replanner.Enqueue(new BackgroundReplanner.Request(
            id, terrain, ((int)player.X, (int)player.Y), ((int)goal.X, (int)goal.Y), _settings.AllowPartialRoutes, token));
    }

    /// <summary>Rebuild <see cref="_selectedPaths"/> from the trackers' CurrentPoints, each colored by
    /// its id's selection-order slot (capped at the palette size). CHEAP — no A*. Takes a selection
    /// snapshot so it never touches _selectedIds directly.</summary>
    private void RebuildSelectedPaths(List<string> selected)
    {
        var paths = new List<SelectedPath>(selected.Count);
        for (var i = 0; i < selected.Count; i++)
        {
            if (!_trackers.TryGetValue(selected[i], out var tracker)) continue;
            if (!TryResolveTargetGrid(selected[i], out _)) continue;
            var pts = tracker.CurrentPoints;
            if (pts.Count > 0) paths.Add(new SelectedPath(Math.Min(i, MaxSelectedTargets - 1), pts));
        }
        _selectedPaths = paths;
    }

    /// <summary>Display label for a selected id (its NavTarget name if still present, else the raw id).
    /// Callable from the API thread (via ToggleSelectionCore), so it reads the volatile _navTargets once.</summary>
    private string TargetLabel(string id)
    {
        foreach (var t in _navTargets) if (t.Id == id) return t.Name;
        return id;
    }

    /// <summary>Friendly display label for a tile landmark (curated if enabled + present, else derived),
    /// in the display language.</summary>
    private string LandmarkLabel(Poe2Live.Landmark lm)
        => _settings.UseCuratedLandmarks && lm.CuratedName is { } c ? GameLocale.Landmark(c) : lm.Name;

    /// <summary>An atlas mark label (a canonical-English map name, content tag or kind) in the display
    /// language. Matching/colour lookups stay on the English key; only the drawn text is localized.</summary>
    private static string? AtlasLabelText(string? label, string? mapCode, string? mapName)
    {
        if (label is null || !GameLocale.IsZhTw) return label;
        if (label == mapName) return AtlasMapData.Shared.DisplayMap(mapCode, label);
        var c = AtlasMapData.Shared.DisplayContent(label);
        return c != label ? c : UiText.T(label);
    }

    /// <summary>
    /// Turn an entity metadata path into a readable label: take the last '/'-segment, strip a trailing
    /// "_NN"/digit run, and insert spaces before interior capitals
    /// (e.g. ".../Expedition2/Expedition2Encounter" → "Expedition Encounter";
    /// "Waypoint_LongActivationRadius" → "Waypoint Long Activation Radius").
    /// </summary>
    private static string EntityLabel(string metadata, bool english = false)
    {
        if (string.IsNullOrEmpty(metadata)) return "(entity)";
        if (AbyssMarkerMemory.Kind(metadata) is { } abyss) return english ? abyss : UiText.T(abyss);
        if (Poe2Live.IsSupplyChest(metadata)) return Poe2Live.SupplyChestName;

        // Prefer a curated friendly name from the entity-name table when one exists
        // (e.g. "Lightning Wraith"); fall back to the path-derived prettifier below.
        if ((english ? EntityNameResolver.Shared.ResolveEnglish(metadata) : EntityNameResolver.Shared.Resolve(metadata)) is { Length: > 0 } resolved)
            return resolved;

        var slash = metadata.LastIndexOf('/');
        var seg = slash >= 0 ? metadata[(slash + 1)..] : metadata;

        // Strip a trailing "_NN" or trailing digit run (e.g. "Expedition2Encounter" keeps the
        // interior "2"; "Encounter_03" → "Encounter").
        var end = seg.Length;
        while (end > 0 && char.IsDigit(seg[end - 1])) end--;
        if (end > 0 && seg[end - 1] == '_') end--;
        if (end > 0) seg = seg[..end];

        // Insert spaces before interior capitals / before a digit-to-letter or letter-to-digit edge.
        var sb = new System.Text.StringBuilder(seg.Length + 8);
        for (var i = 0; i < seg.Length; i++)
        {
            var ch = seg[i];
            if (i > 0)
            {
                var prev = seg[i - 1];
                var boundary = (char.IsUpper(ch) && (char.IsLower(prev) || char.IsDigit(prev)))
                               || (char.IsDigit(ch) && char.IsLetter(prev) && !char.IsDigit(prev));
                if (boundary && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            sb.Append(ch);
        }
        var label = sb.ToString().Trim();
        return label.Length == 0 ? "(entity)" : label;
    }

    /// <summary>Build the legend rows (one per unified navigation target), marking the selected targets
    /// and their selection-order color slot (-1 when unselected). Takes a selection snapshot so it
    /// doesn't touch _selectedIds while the API thread may be mutating it.</summary>
    private List<LegendEntry> BuildLegend(List<string> selected)
    {
        var legend = new List<LegendEntry>(_navTargets.Count);
        foreach (var t in _navTargets)
        {
            var slot = selected.IndexOf(t.Id);
            legend.Add(new LegendEntry(t, slot, slot >= 0));
        }
        return legend;
    }

    // ── Public navigation accessors (callable from the API/HTTP thread; all _navLock-guarded). ──

    /// <summary>API: a snapshot of the selected ids with their slot (index in selection order).
    /// Safe to call concurrently with the tick loop.</summary>
    public IReadOnlyList<(string Id, int Slot)> GetNavSelection()
    {
        lock (_navLock)
        {
            var list = new List<(string, int)>(_selectedIds.Count);
            for (var i = 0; i < _selectedIds.Count; i++) list.Add((_selectedIds[i], i));
            return list;
        }
    }

    /// <summary>API: toggle a nav target by id — add if absent (respecting the cap), remove if present.
    /// Shares the exact locked core the in-game toggle uses; only edits _selectedIds (trackers are
    /// reconciled on the tick thread). Safe to call concurrently with the tick loop.</summary>
    public void ToggleNavTarget(string id) => ToggleSelectionCore(id);

    /// <summary>API: clear the whole nav selection. Safe to call concurrently with the tick loop.</summary>
    public void ClearNavSelection() => ClearPathTargets();

    /// <summary>API (/api/atlas): a JSON-ready snapshot of the atlas map-data we can read — the full
    /// WorldAreas catalog and the separately observed live node graph.</summary>
    private object AtlasJson()
    {
        var nodes = _inGameStateForApi != 0 ? _atlas.ReadNodes(_inGameStateForApi) : new List<Poe2Atlas.AtlasNodeLive>();
        var d = _atlas.Read(_lastAreaInstance, nodes);
        var vis = nodes.Where(n => n.Visible).ToList();
        return new
        {
            located = d.Located,
            note = d.Note,
            catalogAddr = $"0x{d.CatalogAddr:X}",
            catalogCount = d.CatalogCount,
            regionCount = d.Region.Count,
            catalog = d.Catalog.Select(m => new { id = m.Id, code = m.Code, name = m.Name, kind = m.Kind, parsedObj = $"0x{m.ParsedObj:X}" }),
            region = d.Region.Select(r => new { code = r.Code, name = r.Name, kind = r.Kind }),
            nodes = new
            {
                total = nodes.Count,
                visible = vis.Count,
                hasContent = nodes.Count(n => n.HasContent),
                unvisited = nodes.Count(n => !n.Visited),
                unlocked = nodes.Count(n => n.Unlocked),
                biomes = nodes.GroupBy(n => (int)n.Biome).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            },
            // Every distinct content tag currently on the atlas (+ count), for the dashboard's filter /
            // highlight-rule pickers. These are the readable content/mechanic names (Powerful Map Boss,
            // Breach, Delirium, …) resolved from each node's EndgameMapAtlas row.
            allTags = nodes.SelectMany(n => n.Tags).GroupBy(t => t).OrderByDescending(g => g.Count())
                .Select(g => new { tag = g.Key, count = g.Count(), desc = AtlasMapData.Shared.ContentDesc(g.Key), icon = AtlasMapData.Shared.ContentIcon(g.Key) }),
            // Distinct MAP NAMES (Sun Temple, Precursor Tower, Vaal City, …) — the separate "Map" filter
            // group, so towers/temples/specific maps are highlightable independently of rolled content.
            allMaps = nodes.Where(n => !string.IsNullOrEmpty(n.MapName)).GroupBy(n => n.MapName)
                .OrderBy(g => g.Key).Select(g => new { tag = g.Key, count = g.Count() }),
            // Map-archetype KINDS present (Citadel / Boss / Tower / Unique / Merchant) — first-class track
            // targets (improvement 3): tracking "Tower" rings/routes EVERY tower without listing each name.
            allKinds = nodes.Select(n => n.Kind).Concat(new[] { "Castle", "Citadel", Poe2Atlas.UsableOutpostKind, Poe2Atlas.PlayerHideoutKind })
                .Where(k => !string.IsNullOrEmpty(k) && k != "Normal").Distinct()
                .Select(k => new { tag = k, count = nodes.Count(n => n.Kind == k) }).OrderByDescending(k => k.count),
            // maps.json classification tokens (#7): the map TYPE (e.g. "unique") + cross-cutting TAGS
            // (lineage/arbiter). Selectable as one-click route/track targets like allKinds. De-duped union.
            allDataTags = nodes.SelectMany(n =>
                    (string.IsNullOrEmpty(n.MapType) || n.MapType == "normal" ? Enumerable.Empty<string>() : new[] { n.MapType })
                    .Concat(n.MapDataTags ?? Array.Empty<string>()))
                .GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => new { tag = g.Key, count = g.Count() }),
            // The currently active rules (persisted): tracked tags (rings) + arrow tags (off-screen
            // direction). Match against BOTH content tags and map names.
            highlightTags = _settings.AtlasHighlightTags,
            navTags = _settings.AtlasNavTags,
            arrowTags = _settings.AtlasArrowTags,
            // Route-pipeline diagnostics (post-patch triage): what the world thread last PUBLISHED for the
            // renderer, plus the graph/current-node inputs it routes from. If marks>0 but autoRoutes==0 the
            // graph or the nav set is the problem, not the projection.
            routing = new
            {
                graphNodes = _atlas.GraphNodeCount,
                currentGrid = _atlas.CurrentNodeGrid() is { } cgd ? $"{cgd.X},{cgd.Y}" : null,
                accessible = nodes.Count(n => n.Accessible),
                completed = nodes.Count(n => n.Completed),
                published = _atlasRender is { } arn ? new
                {
                    open = arn.Open,
                    marks = arn.Marks.Count,
                    navMarks = arn.Marks.Count(m => m.Nav),
                    current = arn.Current != null,
                    autoRoutes = arn.AutoRoutes.Count,
                    hops = arn.AutoRoutes.Select(r => r.Hops).ToArray(),
                    f10Route = arn.Route?.Count ?? 0,
                } : null,
            },
            // The individual live nodes for the dashboard's grid. On-screen first, then content/unvisited.
            nodeList = nodes
                .OrderByDescending(n => n.Visible).ThenByDescending(n => n.HasContent).ThenByDescending(n => !n.Visited)
                .Take(2000)
                .Select(n => new
                {
                    el = ((long)n.Element).ToString(), // unique stable key (element address) for selection
                    id = n.Id, biome = (int)n.Biome, type = n.IconType, hasContent = n.HasContent,
                    unlocked = n.Unlocked, visited = n.Visited, visible = n.Visible,
                    accessible = n.Accessible, completed = n.Completed, kind = n.Kind,
                    x = (int)n.X, y = (int)n.Y, map = n.MapName, code = n.MapCode,
                    gridX = n.GridX, gridY = n.GridY, tags = n.Tags,
                }),
        };
    }

    // Built-in "Map Targets" preset (#6) — high-value maps to ring/route/arrow on first open, matched by
    // exact internal MapId (reliable via the maps.json layer). Ported from the GameHelper2 Atlas plugin's
    // BuiltInTargets. On=true → seeded as an active default; off targets are discoverable in the dashboard.
    private static readonly (string Code, string Color, bool On)[] BuiltInAtlasTargets =
    {
        ("MapUberBoss_StoneCitadel",   "#e0b341", true),   // Citadel gold
        ("MapUberBoss_IronCitadel",    "#e0b341", true),
        ("MapUberBoss_CopperCitadel",  "#e0b341", true),
        ("MapMothersoul_Male",         "#e0b341", true),   // Halls
        ("MapMothersoul_Female",       "#e0b341", true),
        ("MapDerelictMansion",         "#058f3b", true),   // green specials
        ("MapCavernCity",              "#058f3b", true),
        ("MapVaalVault",               "#058f3b", true),
        ("MapUberBoss_JadeCitadel",    "#058f3b", true),
        ("MapUniqueUntaintedParadise", "#ff9933", false),  // orange uniques (off by default)
        ("MapUniqueCastaway",          "#ff9933", false),
    };

    // Default colour groups (#7), adopted from the plugin's Map Styles. Seeded once (AtlasGroupsSeeded).
    private static readonly (string Name, string Color, string[] Maps)[] DefaultAtlasGroups =
    {
        ("Citadels", "#e0b341", new[] { "The Copper Citadel", "The Iron Citadel", "The Stone Citadel" }),
        ("Halls",    "#e0b341", new[] { "The Matriarch Halls", "The Patriarch Halls" }),
        ("Uniques",  "#ff9933", new[] { "Untainted Paradise", "Castaway", "The Fractured Lake",
            "The Ezomyte Megaliths", "Moment of Zen", "The Viridian Wildwood" }),
        ("Expedition", "#fff0d9", new[] { "Sprawling Jungle", "Secluded Temple", "Obscure Island",
            "Mournful Cliffside", "Moor of Fallen Skies" }),
    };

    /// <summary>One-time seed (#6 + #7) of the built-in target rules + colour groups, gated on first full
    /// node read (AllTagsResolved) so names/ids are available. Idempotent via the two settings guards; any
    /// later dashboard edit keeps its own state (AtlasRulesInitialized locks out re-seeding the rules).</summary>
    private void SeedAtlasDefaults(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes)
    {
        if (!_atlas.AllTagsResolved) return;
        var changed = false;

        if (!_settings.AtlasCastlesSeeded)
        {
            foreach (var tags in new[] { _settings.AtlasHighlightTags ??= new(), _settings.AtlasNavTags ??= new(), _settings.AtlasArrowTags ??= new() })
                if (!tags.Contains("Castle", StringComparer.OrdinalIgnoreCase)) tags.Add("Castle");
            _settings.AtlasHighlightColors.TryAdd("Castle", "#ef8752");
            _settings.AtlasCastlesSeeded = true;
            changed = true;
        }

        if (!_settings.AtlasOutpostsSeeded)
        {
            var tags = _settings.AtlasHighlightTags ??= new();
            if (!tags.Contains(Poe2Atlas.UsableOutpostKind, StringComparer.OrdinalIgnoreCase)) tags.Add(Poe2Atlas.UsableOutpostKind);
            _settings.AtlasHighlightColors.TryAdd(Poe2Atlas.UsableOutpostKind, "#3dd68c");
            _settings.AtlasOutpostsSeeded = true;
            changed = true;
        }
        if (!_settings.AtlasPlayerHideoutsSeeded)
        {
            foreach (var tags in new[] { _settings.AtlasHighlightTags ??= new(), _settings.AtlasNavTags ??= new(), _settings.AtlasArrowTags ??= new() })
                if (!tags.Contains(Poe2Atlas.PlayerHideoutKind, StringComparer.OrdinalIgnoreCase)) tags.Add(Poe2Atlas.PlayerHideoutKind);
            _settings.AtlasHighlightColors.TryAdd(Poe2Atlas.PlayerHideoutKind, "#ffd24d");
            _settings.AtlasPlayerHideoutsSeeded = true;
            changed = true;
        }

        if (!_settings.AtlasTargetsSeeded)
        {
            // Resolve each built-in MapId to its live display name so the rules are dashboard-editable.
            var byCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
                if (!string.IsNullOrEmpty(n.MapCode) && !string.IsNullOrEmpty(n.MapName))
                    byCode.TryAdd(n.MapCode, n.MapName);
            // ADDITIVE: add each built-in target name to the rule lists if not already present, never
            // clearing the user's own rules. Seeds once (the AtlasTargetsSeeded guard), independent of the
            // legacy AtlasRulesInitialized so it also reaches configs from before this preset existed.
            _settings.AtlasHighlightTags ??= new List<string>();
            _settings.AtlasNavTags ??= new List<string>();
            _settings.AtlasArrowTags ??= new List<string>();
            void AddOnce(List<string> list, string name) { if (!list.Contains(name)) list.Add(name); }
            foreach (var (code, color, on) in BuiltInAtlasTargets)
            {
                if (!on || !byCode.TryGetValue(code, out var name)) continue;
                AddOnce(_settings.AtlasHighlightTags, name); // ring
                AddOnce(_settings.AtlasNavTags, name);       // + auto-route
                AddOnce(_settings.AtlasArrowTags, name);     // + off-screen arrow
                _settings.AtlasHighlightColors[name] = color;
            }
            _settings.AtlasTargetsSeeded = true;
            _settings.AtlasRulesInitialized = true;
            changed = true;
        }

        if (!_settings.AtlasGroupsSeeded)
        {
            _settings.AtlasGroups ??= new List<AtlasMapGroup>();
            if (_settings.AtlasGroups.Count == 0)
                foreach (var (name, color, maps) in DefaultAtlasGroups)
                    _settings.AtlasGroups.Add(new AtlasMapGroup { Name = name, Color = color, Maps = new List<string>(maps) });
            _settings.AtlasGroupsSeeded = true;
            changed = true;
        }

        if (changed) _settings.Save();
    }

    /// <summary>Read the live atlas nodes and rebuild the highlight marks + F10 route, publishing them as a
    /// single immutable <see cref="AtlasRender"/> the render thread reads lock-free. Runs on the world thread.
    /// Cheap when the atlas is closed (ReadNodes returns empty via its visibility gate). Rides over transient
    /// empty reads so the route doesn't flicker; freezes the marks when the view is static (no arrow jitter).</summary>
    private void UpdateAtlas(nint inGameState)
    {
        var now = Environment.TickCount64;
        var rulesVersion = System.Threading.Volatile.Read(ref _atlasRulesVersion);
        // The render thread still tracks live node positions on every frame. Bound expensive full sweeps,
        // including the initial tag-resolution passes, and refresh rules immediately when they change.
        if (_atlasRender.Open && rulesVersion == _atlasLastRulesVersion && now < _atlasNextScan) return;
        _atlasLastRulesVersion = rulesVersion;
        _atlasNextScan = now + (_atlas.AllTagsResolved ? 200 : 100);
        var nodes = _atlas.ReadNodes(inGameState);
        if (nodes.Count == 0)
        {
            // Empty read: ride over TRANSIENT misses (a node read hiccupping ~1×/sec was the ~0.1s route
            // flicker) so the route doesn't blink out. Treat the atlas as CLOSED only when the panel's visible
            // bit reads closed AND we've had no good read for a short grace — that absorbs both the node-read
            // miss and a racy visible-bit read, while still clearing promptly on a real close.
            var worldOpen = _atlas.IsWorldOpen(inGameState);
            var atlasOpen = worldOpen && _atlas.IsAtlasOpen(inGameState);
            var grace = !worldOpen && (DateTime.UtcNow - _atlasGoodAt).TotalSeconds < 0.4;
            if (_atlasRender.Open && (atlasOpen || grace)) return;
            _builtAtlasOnce = false; _lastAtlasSig = 0;      // force a rebuild on reopen
            _atlasRender = worldOpen ? AtlasRender.OpenWithoutNodes : AtlasRender.Closed;
            return;                                          // (manual START/END grids persist)
        }
        _atlasGoodAt = DateTime.UtcNow;
        // One-time defaults (#6 + #7): seed the built-in "Map Targets" preset (Citadels/bosses/key uniques,
        // matched by exact internal MapId via the maps.json layer and resolved to the live display name so
        // the rules stay editable in the dashboard) + the colour groups. Waits for AllTagsResolved (tag
        // resolution is budget-limited per tick) so the full node set — incl. names/ids — is available.
        SeedAtlasDefaults(nodes);
        // Live zoom = the nodes' shared canvas scale (+0x130). Use the median (robust to a stray 0/odd node).
        // Drives both the ring projection and the route projection (relPos × winH/1600 × zoom).
        var scales = nodes.Where(n => n.Scale > 0.01f).Select(n => n.Scale).OrderBy(s => s).ToList();
        if (scales.Count > 0) _atlasZoom = scales[scales.Count / 2];

        // Snapshot the cross-thread inputs ONCE under the lock: the F10 START/END grids (written by the
        // render thread) and the dashboard node selection (written by the API thread).
        (int X, int Y)? startGrid, goalGrid; HashSet<nint> sel;
        lock (_atlasLock) { startGrid = _atlasStartGrid; goalGrid = _atlasGoalGrid; sel = new HashSet<nint>(_atlasSel); }
        // The player's CURRENT atlas node (the route source for auto-navigation). Changes only on zone
        // change, but it MUST feed the freeze signature so the auto-routes re-solve as the player advances.
        var curGrid = _atlas.CurrentNodeGrid();

        // ARROW JITTER FIX — freeze the marks when the atlas view is static. PoE2 doesn't keep CULLED
        // (off-screen) UI elements' relPos cleanly updated, so off-screen nodes' positions are noisy — which
        // is why the off-screen ARROWS jitter while on-screen rings (properly laid out) stay still. Arrows
        // are only a direction hint, so we don't need to re-read them every tick: build a signature from the
        // live zoom + the centroid of FIRMLY on-screen nodes (stable when idle) + the inputs that affect the
        // marks (route endpoints, rule/selection counts). If it's unchanged, KEEP the previous marks/route
        // frozen → no jitter. Rebuild only when the view pans/zooms or an input changes. (Stay live until tag
        // resolution finishes so all default highlights get seeded first.)
        float pscale = (_window.Height > 0 ? _window.Height / 1600f : 0.675f) * (_atlasZoom > 0.01f ? _atlasZoom : 0.85f);
        double cxSum = 0, cySum = 0; int onCount = 0; float vw = _window.Width, vh = _window.Height; const float vm = 80f;
        var stateHash = new HashCode();
        foreach (var n in nodes)
        {
            float sx = n.X * pscale, sy = n.Y * pscale;
            if (sx > vm && sx < vw - vm && sy > vm && sy < vh - vm) { cxSum += n.X; cySum += n.Y; onCount++; }
            stateHash.Add(n.Grid);
            stateHash.Add(n.State);
        }
        long viewSig = onCount == 0 ? 0
            : (long)Math.Round(cxSum / onCount) * 73856093L
            ^ (long)Math.Round(cySum / onCount) * 19349663L
            ^ (long)Math.Round(_atlasZoom * 2000f) * 83492791L;
        long inputSig = (long)(startGrid?.GetHashCode() ?? 0)
            ^ ((long)(goalGrid?.GetHashCode() ?? 0) << 1)
            ^ ((long)(_settings.AtlasHighlightTags?.Count ?? 0) << 20)
            ^ ((long)(_settings.AtlasArrowTags?.Count ?? 0) << 28)
            ^ ((long)sel.Count << 36)
            ^ (_settings.AtlasDrawAll ? 1L << 44 : 0L);
        long sig = viewSig * 2654435761L ^ inputSig ^ stateHash.ToHashCode();
        sig = sig * 1000003L ^ (curGrid?.GetHashCode() ?? 0);                       // re-solve routes as the player moves
        sig = sig * 1000003L ^ (_settings.AtlasAutoRoute ? 1L : 0L) ^ ((long)_settings.AtlasAutoRouteMaxHops << 1);
        sig = sig * 1000003L ^ (long)(_settings.AtlasNavTags?.Count ?? 0);          // re-solve when the nav set changes
        // Rebuild when the #3 hide filters, #5 icon toggle, or #7 group set change.
        sig = sig * 1000003L ^ (_settings.AtlasHideCompleted ? 2L : 0L) ^ (_settings.AtlasHideAccessible ? 4L : 0L)
            ^ (_settings.AtlasShowContentIcons ? 8L : 0L) ^ ((long)(_settings.AtlasGroups?.Count ?? 0) << 4);
        sig = sig * 1000003L ^ _atlas.GraphNodeCount;
        sig = sig * 1000003L ^ System.Threading.Volatile.Read(ref _atlasRulesVersion);
        if (_builtAtlasOnce && _atlas.AllTagsResolved && sig == _lastAtlasSig)
            return;   // view + inputs unchanged → marks/route stay frozen (off-screen arrows don't jitter)
        _lastAtlasSig = sig; _builtAtlasOnce = _atlas.AllTagsResolved;

        // A node matches a rule set if its map name or one of its content tags is in the set; returns the
        // matched tag (drives label + colour). Track set ⇒ draw a ring; Arrow set ⇒ off-screen edge arrow.
        var hlTrack = new HashSet<string>(_settings.AtlasHighlightTags ?? new(), StringComparer.OrdinalIgnoreCase);
        var hlNav = new HashSet<string>(_settings.AtlasNavTags ?? new(), StringComparer.OrdinalIgnoreCase);
        var hlArrow = new HashSet<string>(_settings.AtlasArrowTags ?? new(), StringComparer.OrdinalIgnoreCase);
        // A node matches a rule set if its map name, one of its content tags, OR its map-archetype KIND
        // (Citadel/Boss/Tower/Unique/Merchant — improvement 3) is in the set. Returns the matched token.
        static string? Match(HashSet<string> set, in Poe2Atlas.AtlasNodeLive nd)
        {
            if (set.Count == 0) return null;
            if (!string.IsNullOrEmpty(nd.MapCode) && set.Contains(nd.MapCode)) return nd.MapCode;
            if (!string.IsNullOrEmpty(nd.MapName) && set.Contains(nd.MapName)) return nd.MapName;
            if (nd.Tags is { Count: > 0 }) foreach (var t in nd.Tags) if (set.Contains(t)) return t;
            if (!string.IsNullOrEmpty(nd.Kind) && nd.Kind != "Normal" && set.Contains(nd.Kind)) return nd.Kind;
            // maps.json classification (#7): type (e.g. "unique") + cross-cutting tags (lineage/arbiter),
            // so one-click "route to all uniques / lineage / arbiter" works without listing each map.
            if (!string.IsNullOrEmpty(nd.MapType) && set.Contains(nd.MapType)) return nd.MapType;
            if (nd.MapDataTags is { Count: > 0 }) foreach (var t in nd.MapDataTags) if (set.Contains(t)) return t;
            return null;
        }
        // #7 colour groups: map display name → group colour (the first group containing it). A matched node
        // with no per-rule colour falls back to its group colour. Built once per rebuild.
        Dictionary<string, string>? groupColor = null;
        if (_settings.AtlasGroups is { Count: > 0 } groups)
        {
            groupColor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var grp in groups)
                if (grp?.Maps is { Count: > 0 } && !string.IsNullOrEmpty(grp.Color))
                    foreach (var m in grp.Maps)
                        if (!string.IsNullOrWhiteSpace(m)) groupColor.TryAdd(m, grp.Color);
        }
        var marks = new List<AtlasMark>(128);
        // Routing inputs gathered alongside the marks: grid→node ELEMENT (so the render thread re-reads each
        // route point's live relPos per frame), the tracked tiles to route to, and each tile's ring colour.
        var gridToPoint = new Dictionary<(int, int), AtlasPoint>(nodes.Count);
        var trackedGrids = new List<(int, int)>();
        var gridColor = new Dictionary<(int, int), string?>();
        foreach (var n in nodes) gridToPoint[n.Grid] = new AtlasPoint(n.Element, n.X, n.Y);
        foreach (var n in nodes)
        {
            var selected = sel.Contains(n.Element);
            var mTrack = Match(hlTrack, n);
            var mNav = Match(hlNav, n);
            var mArrow = Match(hlArrow, n);
            var isTracked = selected || mTrack != null;   // Highlight (ring)
            var isNav = mNav != null;                     // Nav-to (route line)
            var isArrow = mArrow != null;                 // Arrow (off-screen pointer)

            // #3 declutter: hide done maps (and optionally accessible-now ones). F10 route endpoints are
            // drawn separately (BuildAtlasRoute), so they survive. Completed maps are already nav-excluded.
            if (_settings.AtlasHideCompleted && n.Completed) continue;
            if (_settings.AtlasHideAccessible && n.Accessible && !n.Completed) continue;

            // #5 on-node content icons: resolve this node's content tags to icon asset basenames. Drawn on
            // tracked nodes and, crucially, on FOGGED nodes the game hides icons on (surfacing what's hidden).
            IReadOnlyList<string>? contentIcons = null;
            if (_settings.AtlasShowContentIcons && n.Tags is { Count: > 0 })
            {
                List<string>? ic = null;
                foreach (var t in n.Tags)
                    if (AtlasMapData.Shared.ContentIcon(t) is { Length: > 0 } bn && (ic ??= new List<string>()).Contains(bn) == false)
                        ic!.Add(bn);
                contentIcons = ic;
            }
            // An untracked node still earns a mark when it's a FOGGED content node with a drawable icon (the
            // renderer draws icons only for !Visible nodes), so we reveal content on un-revealed maps. Otherwise
            // only highlighted/nav/arrow maps draw. AtlasDrawAll debug overrides this to draw every node.
            bool foggedIconNode = contentIcons is { Count: > 0 } && !n.Visible;
            if (!_settings.AtlasDrawAll && !isTracked && !isNav && !isArrow && !foggedIconNode) continue;
            var matched = mTrack ?? mNav ?? mArrow;
            var label = matched ?? (isTracked || isNav || isArrow
                ? (n.Tags is { Count: > 0 } ? n.Tags[0] : (string.IsNullOrEmpty(n.MapName) ? null : n.MapName))
                : null);   // icon-only fogged marks carry no label (icons alone)
            string? color = matched != null && _settings.AtlasHighlightColors.TryGetValue(matched, out var c) ? c
                : (groupColor != null && !string.IsNullOrEmpty(n.MapName) && groupColor.TryGetValue(n.MapName, out var gc) ? gc : null);
            // Route to NAV tiles that aren't already done — independent of the ring/arrow toggles.
            if (isNav && !n.Completed) { trackedGrids.Add(n.Grid); gridColor[n.Grid] = color; }
            marks.Add(new AtlasMark(n.X, n.Y, isTracked, n.HasContent, n.Visited, n.Unlocked, n.Biome, n.IconType, AtlasLabelText(label, n.MapCode, n.MapName), color, isArrow, isNav, n.Element, contentIcons, n.Visible));
        }

        // ── Auto-routing (improvement 1): "you are here" + a route to each tracked tile ──────────────
        // Sources = the player's CURRENT atlas node when known, else the accessible-now frontier (every
        // map you can run right now). One multi-source BFS gives the fewest-hops route to each tracked tile.
        AtlasPoint? currentPt = (curGrid is { } cg && gridToPoint.TryGetValue(cg, out var ce)) ? ce : null;
        var autoRoutes = new List<AtlasAutoSpec>();
        if (_settings.AtlasAutoRoute && trackedGrids.Count > 0)
        {
            // Sources = the ACCESSIBLE-NOW frontier (every map you can run right now) — fixed regardless of
            // the mouse. We deliberately do NOT seed from the current-node marker: on some patches that
            // element tracks the HOVERED tile, which made every route re-origin from the cursor ("navs to
            // whatever I mouse over"). Fall back to the marker only when no accessible node is known (rare).
            var sources = new List<(int, int)>();
            foreach (var n in nodes) if (n.Accessible) sources.Add(n.Grid);
            if (sources.Count == 0 && curGrid is { } c0 && _atlas.GraphHas(c0)) sources.Add(c0);
            if (sources.Count > 0)
            {
                foreach (var kv in _atlas.RoutesFromSources(sources, trackedGrids).OrderBy(r => r.Value.Count))
                {
                    int hops = kv.Value.Count - 1;
                    if (hops <= 0) continue;                                       // already on the tile
                    if (_settings.AtlasAutoRouteMaxHops > 0 && hops > _settings.AtlasAutoRouteMaxHops) continue;
                    var pts = new List<AtlasPoint>(kv.Value.Count);
                    foreach (var gp in kv.Value) if (gridToPoint.TryGetValue(gp, out var ep)) pts.Add(ep);
                    if (pts.Count < 2) continue;
                    gridColor.TryGetValue(kv.Key, out var col);
                    autoRoutes.Add(new AtlasAutoSpec(pts, col, hops));
                    if (autoRoutes.Count >= 30) break;                            // keep the view readable
                }
            }
        }

        var (start, end, route) = BuildAtlasRoute(nodes, startGrid, goalGrid);
        _atlasRender = new AtlasRender(true, marks, start, end, route, currentPt, autoRoutes);   // publish atomically
    }

    /// <summary>Resolve the F10 START/END grid coords to canvas-space (relPos) points for the markers, and —
    /// when both are set — A* through the connection graph for the route polyline. All keyed by grid coord,
    /// so the markers + route survive pan/zoom and tiles going off-screen (every canvas child is in
    /// <paramref name="nodes"/>, so its relPos is available even when off-screen). Returns (startPt, endPt,
    /// route) for the caller to fold into the published <see cref="AtlasRender"/>. Logs once when a freshly-set
    /// END produces (or fails to produce) a path, so we can see whether the graph connected the two.</summary>
    private (AtlasPoint? Start, AtlasPoint? End, List<AtlasPoint> Route) BuildAtlasRoute(
        IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, (int X, int Y)? startGrid, (int X, int Y)? goalGrid)
    {
        var route = new List<AtlasPoint>();
        AtlasPoint? startPt = null, endPt = null;
        if (nodes.Count == 0) return (null, null, route);

        var gridToPoint = new Dictionary<(int, int), AtlasPoint>(nodes.Count);
        foreach (var n in nodes) gridToPoint[n.Grid] = new AtlasPoint(n.Element, n.X, n.Y);

        if (startGrid is { } s && gridToPoint.TryGetValue(s, out var sp)) startPt = sp;
        if (goalGrid is { } g && gridToPoint.TryGetValue(g, out var gp)) endPt = gp;

        if (startGrid is { } start && goalGrid is { } goal)
        {
            var path = _atlas.FindPath(start, goal);
            if (path != null) foreach (var p in path) if (gridToPoint.TryGetValue(p, out var rp)) route.Add(rp);
            // Log once per (start,goal) pair so we can see graph connectivity (or the lack of it).
            if (_loggedRoute != (start, goal))
            {
                _loggedRoute = (start, goal);
                Console.WriteLine($"[atlas route] {start}→{goal}: {(path == null ? $"NO graph path (graph has {_atlas.GraphNodeCount} nodes; start in graph={_atlas.GraphHas(start)}, goal in graph={_atlas.GraphHas(goal)})" : $"{path.Count} hops")}");
            }
        }
        else _loggedRoute = null;
        return (startPt, endPt, route);
    }
    private (( int, int) s, (int, int) g)? _loggedRoute;

    /// <summary>API: set the dashboard-selected atlas nodes (by element address) to highlight in-game.
    /// Draw-only — never sends input to the game. Safe to call from the API thread.</summary>
    public void SetAtlasSelection(IReadOnlyList<long> els)
    {
        lock (_atlasLock) { _atlasSel.Clear(); foreach (var e in els) _atlasSel.Add((nint)e); }
    }

    /// <summary>API: set the active atlas highlight rules (tag + ring colour). Only nodes whose content
    /// tags or map name match one of these are drawn in-game, in the rule's colour. Persisted; applied on
    /// the next world tick. Draw-only.</summary>
    public void SetAtlasHighlight(IReadOnlyList<(string tag, string color, bool track, bool nav, bool arrow)> rules)
    {
        var tags = new List<string>(); var navs = new List<string>(); var arrows = new List<string>();
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, color, track, nav, arrow) in rules)
        {
            if (string.IsNullOrWhiteSpace(tag) || !seen.Add(tag)) continue;
            if (track) tags.Add(tag);
            if (nav) navs.Add(tag);
            if (arrow) arrows.Add(tag);
            if (!string.IsNullOrWhiteSpace(color)) colors[tag] = color;
            else if (_settings.AtlasHighlightColors.TryGetValue(tag, out var previous)) colors[tag] = previous;
        }
        _settings.AtlasHighlightTags = tags;
        _settings.AtlasNavTags = navs;
        _settings.AtlasArrowTags = arrows;
        _settings.AtlasHighlightColors = colors;
        System.Threading.Interlocked.Increment(ref _atlasRulesVersion);
        _settings.AtlasRulesInitialized = true;   // any explicit edit locks out the Citadel default-seed
        _settings.Save();
    }

    /// <summary>Open the web dashboard in the user's default browser (F12). Launches a browser only —
    /// nothing is sent to the game.</summary>
    private void OpenDashboard()
    {
        var url = $"http://localhost:{_settings.ApiPort}/";
        try
        {
            Console.WriteLine($"F12 — opening {url}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Console.Error.WriteLine($"Open dashboard failed: {ex.Message}"); }
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint p);

    // Raise the system timer resolution to 1 ms so the render-loop frame pacer (Thread.Sleep) is accurate.
    // Without this, Windows' default ~15.6 ms timer granularity caps ANY Thread.Sleep-paced loop at ~64 fps —
    // which made the overlay judder on high-refresh monitors regardless of FpsCap.
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);

    // Detect the refresh rate of the monitor the game window is currently on, so FpsCap=0 ("auto") matches it.
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfoEx lpmi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DevMode lpDevMode);

    [StructLayout(LayoutKind.Sequential)] private struct DisplayRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint cbSize;
        public DisplayRect rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    // Only the head of DEVMODEW matters up to dmDisplayFrequency; the layout below mirrors DEVMODEW exactly
    // through that field (the display union is dmPosition(8)+orientation(4)+fixedOutput(4)).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
        public uint dmPanningWidth, dmPanningHeight;
    }

    /// <summary>Refresh rate (Hz) of the monitor the game window is on, or 0 if it can't be determined
    /// (e.g. dmDisplayFrequency reports 0/1 = "default"). Used only when FpsCap is set to 0 (auto-match).</summary>
    private int DetectGameMonitorHz(nint hwnd)
    {
        try
        {
            if (hwnd == 0) return 0;
            var hmon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (hmon == 0) return 0;
            var mi = new MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<MonitorInfoEx>() };
            if (!GetMonitorInfoW(hmon, ref mi)) return 0;
            var dm = new DevMode { dmSize = (ushort)Marshal.SizeOf<DevMode>() };
            if (!EnumDisplaySettingsW(mi.szDevice, -1 /* ENUM_CURRENT_SETTINGS */, ref dm)) return 0;
            return dm.dmDisplayFrequency > 1 ? (int)dm.dmDisplayFrequency : 0;
        }
        catch { return 0; }
    }

    public void Dispose()
    {
        _shutdown = true;
        ClearExpeditionSearch();
        _worldThread?.Join(1000);   // let the background world loop observe _shutdown and exit
        _mapRuns.Flush();
        _itemPanels.Dispose();
        _modCatalog.Flush(); // persist any mods seen since the last debounced write
        _replanner.Dispose();
        _api.Dispose();
        _renderer.Dispose();
        _window.Dispose();
    }
}
