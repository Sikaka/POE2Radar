using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Radar.Overlay.Config;

/// <summary>
/// User-tweakable overlay settings, persisted as JSON under %APPDATA%\POE2Radar
/// (<c>config\radar_settings.json</c>; see <see cref="ConfigDirectory"/>). Defaults reproduce the original hardcoded behavior exactly,
/// so a missing/partial file changes nothing. Calibration is saved live as hotkeys adjust it.
/// </summary>
public sealed class RadarSettings
{
    // ── Display language for the dashboard, overlay HUD, tray menu and game names (entities, areas,
    //    atlas, curated landmarks). "en" (default) or "zh-TW" (Traditional Chinese, international client).
    //    Independent of the GAME client's language: zh-TW client strings are matched either way. ──
    public string Language { get; set; } = "en";

    // ── Feature flags (reserved for later phases; no behavior wired yet). ──
    public bool HideJunk { get; set; } = false;
    public bool ShowPath { get; set; } = false;
    public bool UseCuratedLandmarks { get; set; } = true;
    public bool DrawAllLandmarkPaths { get; set; } = false;

    // ── Landmark clustering. A reusable tile (e.g. a "stairs up" wall piece) recurs in several
    //    disjoint spots — a multi-level dungeon has several stair-up/stair-down sections — so the
    //    scanner groups a tile path's cells into spatial clusters and emits one marker per cluster.
    //    This is the MAX GAP (in TILES; 1 tile ≈ 23 grid units) between cells still considered the
    //    same cluster: larger = merges nearby spots (fewer markers, less map spam), smaller = splits
    //    them (more markers). 0 disables bridging (only directly-touching tiles group). ──
    public int LandmarkClusterGap { get; set; } = 2;

    // ── Radar display toggles. ──
    public bool ShowMonsters { get; set; } = true;
    public bool ShowDistantEntities { get; set; }
    public bool RememberAbyssMarkers { get; set; }
    public bool ShowRoomLandmarks { get; set; }
    public bool ShowCommunityLandmarks { get; set; }
    public bool AutoRouteCommunityLandmarks { get; set; }
    public bool AllowPartialRoutes { get; set; }
    public bool CleanObjectiveMarkers { get; set; } = true;
    public StashValueSettings StashValue { get; set; } = new();
    private AutoRadarSettings _autoRadar = new();
    private readonly object _settingsGate = new();
    public AutoRadarSettings AutoRadar
    {
        get => Volatile.Read(ref _autoRadar);
        set => Volatile.Write(ref _autoRadar, value ?? new AutoRadarSettings());
    }

    public void EditAutoRadar(Func<AutoRadarSettings, AutoRadarSettings> edit)
    {
        lock (_settingsGate) AutoRadar = edit(AutoRadar);
    }
    public bool BattlefieldAdvisorEnabled { get; set; }
    public bool BattlefieldReserveSiege { get; set; }
    public bool ShowTerrain { get; set; } = true;
    // The player position blip at map-center. Default on (prior behavior); some prefer it off.
    public bool ShowPlayerBlip { get; set; } = true;

    // ── Overlay render/present rate (Hz). The overlay redraws + UpdateLayeredWindow-blits at this
    //    rate; lower = less CPU/GPU tax on the game (the blit cost is proportional to resolution).
    //    0 = AUTO: match the refresh rate of the monitor the game is on (re-detected ~1/s) — recommended,
    //    so fast screen-anchored elements (loot-value chips) track smoothly. Set a fixed number to cap it.
    //    The heavier entity/terrain walk stays fixed at ~30 Hz regardless. ──
    public int FpsCap { get; set; } = 0;

    // ── Navigation-menu widget: which screen corner it is pinned to.
    //    One of "TopLeft", "TopRight", "BottomLeft", "BottomRight". ──
    public string NavMenuCorner { get; set; } = "TopLeft";

    // ── Persistent auto-nav: substrings matched (case-insensitive Contains) against a navigation
    //    target's MatchKey (tile path / entity metadata). On every zone change, every target whose
    //    MatchKey matches ANY pattern is auto-selected (up to the 8-color cap), so entering a new
    //    zone auto-draws a path to e.g. the expedition encounter. Seeded with one example so the
    //    feature is visible out of the box; clear the list to disable. ──
    // Dir-qualified so it matches the real marker ("Expedition2/Expedition2Encounter") and not the
    // transient ".../Objects/Expedition2EncounterCrack" effects. (Plain "ExpeditionEncounter" matched
    // nothing — the live path is "Expedition2Encounter" with a digit.)
    public List<string> AutoNavPatterns { get; set; } = new() { "Expedition2/Expedition2Encounter" };

    // ── Monster HP bars (world-space nameplates) by rarity.
    //    Defaults preserve prior behavior: Magic/Rare/Unique shown, Normal hidden. ──
    public bool HpBarNormal { get; set; } = false;
    public bool HpBarMagic { get; set; } = true;
    public bool HpBarRare { get; set; } = true;
    public bool HpBarUnique { get; set; } = true;

    // ── Projection calibration (PageUp/Down = scale, arrows = offset, Home = reset). ──
    public float ScaleMul { get; set; } = 1.0f;
    public float OffX { get; set; } = 0f;
    public float OffY { get; set; } = 0f;

    // Draw the overlay even when PoE2 isn't the foreground window (e.g. while tweaking the dashboard).
    // Auto-flask stays foreground-gated regardless (safety). Default off (overlay hides when unfocused).
    public bool AlwaysShowOverlay { get; set; } = false;

    // NOTE: the atlas canvas→screen projection has NO stored settings — it's derived live from the game
    // window height (UIscale = winH/1600 × live zoom) in RadarApp.AtlasProjection, so it's resolution-
    // correct everywhere with no calibration. (The old F10/F11 homography calibration + its AtlasScale/
    // Off/Shear/Pers/CalibZoom settings were removed; F10 now inspects the tile under the cursor.)

    // Atlas highlight rules: only nodes whose content tags include one of these are drawn in-game (the
    // point is to surface content the game hides by default). Set live from the dashboard Atlas tab.
    // Matched case-insensitively against each node's resolved content tags (e.g. "Breach", "Powerful Map Boss").
    public List<string> AtlasHighlightTags { get; set; } = new();
    // Tags with the off-screen ARROW enabled: when a matching map is outside render distance, an edge
    // arrow points toward it (for hunting high-value maps you can't zoom out to). Independent of tracking.
    public List<string> AtlasArrowTags { get; set; } = new();
    // Tags with NAV-TO enabled: a shortest-hop route line is drawn from the accessible frontier to each
    // matching map. Independent of Highlight (ring) and Arrow — you can route to a map without ringing it,
    // or ring without routing. This is the set the auto-router targets.
    public List<string> AtlasNavTags { get; set; } = new();
    // Per-rule ring colour (tag → "#RRGGBB"), so each highlighted map draws in its filter's category
    // colour in-game (Citadel gold, Boss red, …). Set from the dashboard alongside AtlasHighlightTags.
    public Dictionary<string, string> AtlasHighlightColors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Seeded-defaults guard: false until the atlas rules have been initialized once (either by seeding
    // the Citadel defaults when nodes are first read, or by any dashboard edit). Stops re-seeding.
    public bool AtlasRulesInitialized { get; set; }
    // Separate guard for the built-in "Map Targets" preset (#6). Distinct from AtlasRulesInitialized so the
    // preset seeds ONCE even on a config from before the preset existed (where RulesInitialized was already
    // true). The seed is ADDITIVE — it only adds the built-in target names/colours, never clears user rules.
    public bool AtlasCastlesSeeded { get; set; }
    public bool AtlasOutpostsSeeded { get; set; }
    public bool AtlasPlayerHideoutsSeeded { get; set; }
    public bool AtlasTargetsSeeded { get; set; }
    // DEBUG: draw EVERY atlas node (overriding the highlight-only rule) — for offset/coverage diagnostics.
    // Off by default: normally only nodes matching AtlasHighlightTags (or manually selected) are drawn.
    public bool AtlasDrawAll { get; set; } = false;
    // Atlas routing: F10 over a tile sets it as the route destination; the overlay draws the shortest path
    // (through the node connection graph) from the player's current node to it. On by default.
    public bool AtlasShowRoute { get; set; } = true;
    // Auto-routing: draw a shortest-hop route from the player's CURRENT atlas node (or the accessible-now
    // frontier when the current node isn't known) to every tracked tile, with a hop-count chip per target.
    // This is the "auto-navigate to the key tiles I'm tracking" feature. On by default.
    public bool AtlasAutoRoute { get; set; } = true;
    // Suppress auto-routes longer than this many map hops (0 = no limit). Keeps the view readable when a
    // common content type (e.g. Breach) is tracked across the whole atlas.
    public int AtlasAutoRouteMaxHops { get; set; } = 0;
    // Draw a biome-coloured border around tracked map labels on the open Atlas (richer in-game info). On by default.
    public bool AtlasShowBiomeBorder { get; set; } = true;
    // Declutter filters (#3): suppress drawing rings/icons/routes on maps in these states. Completed maps
    // are hidden by default (you've run them); accessible-now maps stay visible. F10 route endpoints are
    // always drawn regardless. We already skip routing to completed maps.
    public bool AtlasHideCompleted { get; set; } = true;
    public bool AtlasHideAccessible { get; set; } = false;
    // On-node content icons (#5): draw the in-game content art (Breach/Boss/Essence/…) above tracked maps
    // and above FOGGED/off-screen maps the game isn't drawing icons for (never on already-visible nodes —
    // the game draws those itself). On by default. Size is the icon height in px before any scaling.
    public bool AtlasShowContentIcons { get; set; } = true;
    public float AtlasContentIconSize { get; set; } = 26f;
    // Route chevron spacing (#4): gap between the directional arrowheads drawn along a route, as a multiple
    // of the chevron size (higher = more spread out). Mirrors the GameHelper2 Atlas plugin's RouteArrowSpacing.
    public float AtlasRouteArrowSpacing { get; set; } = 8f;
    // Map colour groups (#7): named sets of map display names → one ring/label colour, so a whole category
    // (Citadels, Halls, Uniques, Expedition) recolours together. Seeded with sensible defaults once
    // (AtlasGroupsSeeded). A node in a group draws in the group colour when it has no per-rule colour.
    public List<AtlasMapGroup> AtlasGroups { get; set; } = new();
    public bool AtlasGroupsSeeded { get; set; }

    // One-time guard: false until the default "Abyss Lightless (Void)" monster display rule has been
    // seeded into display_rules.json. Set true after seeding so a user who deletes the rule keeps it gone.
    public bool AbyssRuleSeeded { get; set; }

    // One-time guard: false until the abyss crack/pit location rules have been seeded (and the old default
    // that hid "AbyssCrack" lifted), so later user edits to either stick.
    public bool AbyssLocationsSeeded { get; set; }
    // Same, for adding the Abyssal Depths entrance object to the "Abyss Entrance" rule.
    public bool AbyssEntranceSeeded { get; set; }

    // One-time guard: false until the curated icon glyphs have been applied to the stock display rules
    // (Skull/Crown/Chest/MapPin/…). The migration only retouches rules still on their OLD default shape,
    // so user customizations are preserved; set true afterward so it runs at most once.
    public bool IconDefaultsApplied { get; set; }
    // v2 guard: re-runs the icon migration with separator-insensitive name matching (the v1 pass missed the
    // rules whose names contain "·" due to a code-point mismatch) and the monster Magic/Rare glyphs.
    public bool IconDefaultsApplied2 { get; set; }
    // One-time guard: removes the stale legacy "watched" Diamond rules that duplicated (and shadowed) the
    // mechanic rules, gates Ritual/Breach/Essence to Object/Other so they can't tag league monsters, and
    // reskins the remaining navigation-POI diamonds. Set true afterward so it runs at most once.
    public bool RuleCleanupV1 { get; set; }
    // One-time guard: gives the non-monster mechanic/special rules a default in-game LABEL where they had
    // none (Strongbox/Essence/Shrine/Transition/chest rarities), so the marker shows text, not just an icon.
    public bool MechanicLabelsV1 { get; set; }
    // One-time guard: broadens the ground-item category set from the old {Uniques,Runes,Essences,Currency}
    // to the full high-value set, now that non-uniques actually price + draw.
    public bool GroundDefaultsV2 { get; set; }
    // One-time guard: bumps the monster Magic/Rare/Unique rule sizes — the detailed Fang/Claw/Skull glyphs
    // need ~1.5× the size the old flat shapes used to be legible at radar scale.
    public bool IconSizesV1 { get; set; }
    // One-time guard: folds the built-in tracked-tile rules (DisplayRules.BuiltInTileRules — currently the
    // WaygateDevice waygate) into existing display_rules.json configs. Additive; set true after seeding so a
    // user who deletes the rule keeps it gone. Fresh configs get them via DisplayRules.BuildDefault.
    public bool BuiltInTileRulesSeeded { get; set; }
    public bool CampaignRulesV1 { get; set; }
    public bool SupplyChestRuleSeeded { get; set; }
    public bool SupplyChestPathMigrated { get; set; }
    public bool SupplyEstimateRuleSeeded { get; set; }

    // F8 saves the user's choice across launches. Normal launches use this default when no choice is saved.
    public bool AutoFlaskEnabled { get; set; } = true;

    // ── Auto-flask thresholds + per-flask cooldowns (milliseconds). ──
    // What the (single) life-flask key triggers on: "Health" watches HP% only (default — unchanged
    // behavior), "EnergyShield" watches ES% only (for CI / ES-stacking builds), "Either" fires when
    // EITHER pool drops below its own threshold. ES is ignored when the build has no ES pool.
    public string LifeFlaskMode { get; set; } = "Health";
    public float LifeThresholdPct { get; set; } = 65f;
    public float EsThresholdPct { get; set; } = 50f;
    public float ManaThresholdPct { get; set; } = 30f;
    public int LifeCooldownMs { get; set; } = 2500;
    public int ManaCooldownMs { get; set; } = 2000;

    // ── Flask key codes (Win32 virtual-key). Defaults: '1' = life, '2' = mana. ──
    public int LifeKey { get; set; } = 0x31;
    public int ManaKey { get; set; } = 0x32;

    // ── HTTP API. ──
    public int ApiPort { get; set; } = 7777;

    // ── Per-item icon styling (shape / color / opacity / size) + metadata-matched "mechanic"
    //    overrides. Defaults reproduce the original hardcoded look exactly. ──
    public RadarStyles Styles { get; set; } = new();

    // ── Monster HP-bar geometry (the per-rarity ENABLE flags above stay the source of truth;
    //    this adds per-rarity sizing, border thickness, and border color). ──
    public HpBarSettings HpBars { get; set; } = new();

    // ── Walkable-terrain bitmap colors/transparency. Defaults reproduce the old hardcoded wash. ──
    public TerrainSettings Terrain { get; set; } = new();

    // ── Ground-item value overlay (unique drops): name + price over the loot icon, border if above value. ──
    public GroundItemSettings GroundItems { get; set; } = new();
    public bool GroundForgemarksSeeded { get; set; }

    // ── Hover price: chip beside the game's item tooltip (inventory/stash/vendor); stacks show per-unit + total. ──
    public HoverPriceSettings HoverPrice { get; set; } = new();

    // ── Runeshape-monolith reward overlay: value-coloured map icon + N badge + nearby reward panel. ──
    public MonolithSettings Monoliths { get; set; } = new();
    public ItemHighlightSettings ItemHighlight { get; set; } = ItemHighlightSettings.CreateDefault();

    // ── Currency Exchange (Kalguur market) order-book depth overlay: top-right panel with the best
    //    offered/wanted ratios + depth. Mirrors the GroundItems/Monoliths settings pattern. ──
    public CurrencyExchangeSettings CurrencyExchange { get; set; } = new();

    // ── Classic Expedition explosive path planner & overlay (settings in web app; overlay strictly draws circles/path/red X). ──
    public ExpeditionSettings Expedition { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Config directory: <c>%APPDATA%\POE2Radar\config</c>, so settings survive unzipping a new
    /// release into a fresh folder. <c>POE2RADAR_CONFIG_DIR</c> overrides it. On first use, a "config"
    /// folder next to the executable (where older builds kept it) is copied over once.</summary>
    internal static string ConfigDirectory { get; } = ResolveConfigDirectory();

    private static string ResolveConfigDirectory()
    {
        if (Environment.GetEnvironmentVariable("POE2RADAR_CONFIG_DIR") is { Length: > 0 } env && Path.IsPathFullyQualified(env))
            return env;
        var legacy = Path.Combine(AppContext.BaseDirectory, "config");
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(appData)) return legacy;
        var dir = Path.Combine(appData, "POE2Radar", "config");
        try
        {
            if (!File.Exists(Path.Combine(dir, "radar_settings.json")) && Directory.Exists(legacy))
            {
                Directory.CreateDirectory(dir);
                foreach (var f in Directory.GetFiles(legacy))
                {
                    var dest = Path.Combine(dir, Path.GetFileName(f));
                    if (!File.Exists(dest)) File.Copy(f, dest);
                }
                Console.WriteLine($"Settings: copied {legacy} → {dir}");
            }
            return dir;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Settings: can't use {dir} ({ex.Message}); using {legacy}.");
            return legacy;
        }
    }

    /// <summary>Language for a first run (no settings file yet): Traditional Chinese when Windows'
    /// display language is a Traditional Chinese one, English otherwise.</summary>
    private static string DefaultLanguage()
    {
        var c = System.Globalization.CultureInfo.CurrentUICulture;
        for (; !string.IsNullOrEmpty(c.Name); c = c.Parent)
            if (c.Name is "zh-TW" or "zh-HK" or "zh-MO" or "zh-Hant") return "zh-TW";
        return "en";
    }
    public static string FilePath { get; } = Path.Combine(ConfigDirectory, "radar_settings.json");

    /// <summary>
    /// Load settings from disk. Returns defaults if the file is missing (and writes a default file),
    /// and is tolerant of partial/missing keys. Never throws on IO/parse errors — logs and falls back.
    /// </summary>
    public static RadarSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                var fresh = new RadarSettings { Language = DefaultLanguage() };
                fresh.Save();
                return fresh;
            }

            var json = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize<RadarSettings>(json, Json) ?? new RadarSettings();
            loaded.Expedition ??= new ExpeditionSettings();
            loaded.AutoRadar ??= new AutoRadarSettings();
            loaded.StashValue = (loaded.StashValue ?? new StashValueSettings()).Sanitized();
            loaded.ItemHighlight ??= ItemHighlightSettings.CreateDefault();
            loaded.ItemHighlight.Sanitize();
            // Existing configs are loaded verbatim (never re-seeded from defaults), so repair stale
            // patterns shipped by older builds in place, then persist the upgrade.
            if (loaded.Migrate())
            {
                loaded.Save();
                Console.WriteLine("Settings: migrated stale mechanic rules (Expedition/Strongbox category gating).");
            }
            return loaded;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Settings load failed ({ex.Message}); using defaults.");
            return new RadarSettings();
        }
    }

    /// <summary>
    /// One-time, idempotent repair of mechanic rules from older builds (loaded verbatim, so they'd
    /// otherwise keep the bug forever). Both fixes address ungated rules that tagged a mechanic's
    /// spawned monsters, not just the object:
    /// <list type="bullet">
    /// <item>Expedition: bare "Expedition" / dead "ExpeditionEncounter" → precise, Other-gated
    ///   "Expedition2/Expedition2Encounter".</item>
    /// <item>Strongbox: add a Chest category gate (the box's Vaal guards carry "...Strongbox").</item>
    /// </list>
    /// Returns true if anything changed.
    /// </summary>
    public bool Migrate()
    {
        const string precise = "Expedition2/Expedition2Encounter";
        static bool IsStaleExp(string p) =>
            string.Equals(p, "Expedition", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, "ExpeditionEncounter", StringComparison.OrdinalIgnoreCase);

        var changed = false;

        static bool IsBroadStrongbox(string p) => string.Equals(p, "Strongbox", StringComparison.OrdinalIgnoreCase);

        if (Styles?.Mechanics is { } mechanics)
            foreach (var m in mechanics)
            {
                if (m.Match is null) continue;
                // Expedition: drop the stale/over-broad keys → the precise key + an Other category gate
                // (so it can't hijack the Monster-category expedition mobs).
                if (m.Match.RemoveAll(IsStaleExp) > 0)
                {
                    if (!m.Match.Exists(p => string.Equals(p, precise, StringComparison.OrdinalIgnoreCase)))
                        m.Match.Add(precise);
                    m.Categories ??= new List<string>();
                    if (m.Categories.Count == 0) m.Categories.Add("Other");
                    changed = true;
                }
                // Strongbox: the default's bare "Strongbox" term over-matched twice — the box's spawned
                // Vaal guards (…Strongbox monsters) and ordinary area chests named "...Strongbox". Drop
                // it down to the "StrongBoxes" directory term and gate to Chest (the box is a /Chests/
                // entity). Triggers whenever the broad term is still present, regardless of category.
                else if (m.Match.Exists(IsBroadStrongbox))
                {
                    m.Match.RemoveAll(IsBroadStrongbox);
                    if (!m.Match.Exists(p => string.Equals(p, "StrongBoxes", StringComparison.OrdinalIgnoreCase)))
                        m.Match.Add("StrongBoxes");
                    m.Categories ??= new List<string>();
                    if (m.Categories.Count == 0) m.Categories.Add("Chest");
                    changed = true;
                }
            }

        // Auto-nav: the seeded "ExpeditionEncounter" matched nothing (digit in the real path).
        if (AutoNavPatterns is not null)
            for (var i = 0; i < AutoNavPatterns.Count; i++)
                if (IsStaleExp(AutoNavPatterns[i])) { AutoNavPatterns[i] = precise; changed = true; }

        return changed;
    }

    /// <summary>Persist current settings to disk. Never throws on IO error — logs and continues.</summary>
    public void Save()
    {
        lock (_settingsGate)
        {
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex) { Console.Error.WriteLine($"Settings save failed: {ex.Message}"); }
        }
    }
}

/// <summary>
/// A named Atlas colour group (#7): a set of map display names that all draw in one ring/label colour,
/// so a whole category (Citadels, Halls, Uniques, Expedition) recolours together. Adopted from the
/// GameHelper2 Atlas plugin's Map Styles. <see cref="Color"/> is <c>#RRGGBB</c>.
/// </summary>
public sealed class AtlasMapGroup
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#e0b341";
    public List<string> Maps { get; set; } = new();
}

/// <summary>
/// A single drawable radar icon: shape, RGB color, opacity, pixel size, and an enable toggle.
/// <see cref="Shape"/> is one of Circle/Triangle/Star/Diamond/Plus/Square (anything else falls back
/// to Circle when rendered); <see cref="Color"/> is <c>#RRGGBB</c>; <see cref="Opacity"/> is 0..1.
/// </summary>
public sealed class IconStyle
{
    public bool Enabled { get; set; } = true;
    public string Shape { get; set; } = "Circle";
    public string Color { get; set; } = "#FFFFFF";
    public float Opacity { get; set; } = 1.0f;
    public float Size { get; set; } = 3.0f;

    public IconStyle() { }
    public IconStyle(string shape, string color, float opacity, float size)
    {
        Shape = shape; Color = color; Opacity = opacity; Size = size;
    }
}

/// <summary>
/// A user-defined "mechanic" highlight: when an entity's metadata contains ANY of <see cref="Match"/>
/// (case-insensitive) AND its category is in <see cref="Categories"/> (if any are listed), it draws
/// this icon instead of its generic category dot — so e.g. an Expedition marker or a Strongbox stands
/// out. The first enabled matching rule wins.
/// </summary>
public sealed class MechanicStyle
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public List<string> Match { get; set; } = new();
    /// <summary>Entity-category gate by <c>Poe2Live.EntityCategory</c> name (e.g. "Monster", "Chest",
    /// "Other"). A rule applies only to these categories; empty = all categories. This stops a broad
    /// match term (e.g. "Expedition") from hijacking the wrong entities — the league POI marker
    /// (category Other) vs. the monsters that spawn during the event (category Monster).</summary>
    public List<string> Categories { get; set; } = new();
    public string Shape { get; set; } = "Star";
    public string Color { get; set; } = "#FFFFFF";
    public float Opacity { get; set; } = 1.0f;
    public float Size { get; set; } = 6.0f;
}

/// <summary>
/// Monster HP-bar geometry. Width, border thickness, and border color are per-rarity; height + X/Y
/// offset are shared. The per-rarity enable flags live on <see cref="RadarSettings"/>
/// (HpBarNormal/Magic/Rare/Unique). The bar *fill* color is taken from the matching monster icon
/// color (so "rare = gold" stays one setting); the border is configured independently below. Border
/// defaults reproduce the old weight-by-rarity cue (Normal undecorated, Magic 1px, Rare/Unique 2px)
/// with borders tinted to match each rarity's icon color.
/// </summary>
public sealed class HpBarSettings
{
    public float Height { get; set; } = 5f;
    public float OffsetX { get; set; } = 0f;
    public float OffsetY { get; set; } = -30f; // px relative to the mob's screen position (neg = up)
    public float WidthNormal { get; set; } = 30f;
    public float WidthMagic { get; set; } = 38f;
    public float WidthRare { get; set; } = 50f;
    public float WidthUnique { get; set; } = 64f;
    // Border thickness in px (0 = no border).
    public float BorderNormal { get; set; } = 0f;
    public float BorderMagic { get; set; } = 1f;
    public float BorderRare { get; set; } = 2f;
    public float BorderUnique { get; set; } = 2f;
    // Border color (#RRGGBB); defaults mirror the per-rarity monster icon colors.
    public string BorderColorNormal { get; set; } = "#FF3333";
    public string BorderColorMagic { get; set; } = "#73A6FF";
    public string BorderColorRare { get; set; } = "#FFD926";
    public string BorderColorUnique { get; set; } = "#FF7300";
}

/// <summary>
/// Walkable-terrain bitmap styling: the interior "wash" over walkable cells and the brighter
/// outline drawn on walkable cells bordering a wall/edge. Color is <c>#RRGGBB</c>; opacity is 0..1
/// (baked into the per-pixel alpha). Defaults reproduce the formerly hardcoded look exactly:
/// interior <c>#506482</c> @ ~30/255, edge <c>#3CDCFF</c> @ ~180/255. The per-area terrain bitmap
/// is rebuilt when any of these change.
/// </summary>
public sealed class TerrainSettings
{
    public string InteriorColor { get; set; } = "#506482";
    public float InteriorOpacity { get; set; } = 0.118f; // → 30/255
    public string EdgeColor { get; set; } = "#3CDCFF";
    public float EdgeOpacity { get; set; } = 0.706f;      // → 180/255
}

/// <summary>
/// Ground-item value overlay: draws a dropped UNIQUE's resolved name + Exalted price over its in-world
/// loot icon (so unidentified uniques reveal what they are), with a border when the value clears
/// <see cref="HighlightMinEx"/>. Prices come from the PriceBook (poe.ninja). <see cref="League"/> blank =
/// auto-detect the current league; set it to override. <see cref="MinSupply"/> filters low-volume
/// mislistings out of the overlay.
/// </summary>
public sealed class MonolithSettings
{
    public bool Enabled { get; set; } = true;
    // Value tiers (best offered reward, Exalted): green ≥ HighlightMinEx, yellow from 0.6×, neutral below.
    public double HighlightMinEx { get; set; } = 30.0;
    public double MinRewardEx { get; set; } = 1.0;       // hide reward rows below this (panel + dashboard)
    // Whole-structure value gate (Exalted): hide the monolith ENTIRELY — map icon, reward panel/label, AND
    // auto-navigation — when its best offered reward is below this. 0 = show & auto-path every monolith
    // (default; preserves prior behavior). Set e.g. 10 to only surface/auto-route to high-value ones.
    public double MinValueEx { get; set; } = 0.0;
    public bool HideCollected { get; set; } = true;      // hide monoliths whose reward was already claimed
    public bool ShowPanel { get; set; } = true;          // the in-overlay nearby-monolith reward panel
    public bool PanelCollapsed { get; set; } = false;    // panel shrunk to its title bar (click the header to toggle)
    public bool ShowMapLabel { get; set; } = true;       // draw the value + top-reward label at the icon
    public float PanelMaxDistance { get; set; } = 0f;    // 0 = every monolith in the area; else only within N grid
}

/// <summary>
/// Currency Exchange (Kalguur market) order-book overlay: when the exchange panel is open, draws a
/// top-right depth panel listing the best offered + wanted ratios and stock. <see cref="MaxRows"/> caps
/// how many ladder rows each side shows. Mirrors <see cref="GroundItemSettings"/>/<see cref="MonolithSettings"/>.
/// </summary>
public sealed class CurrencyExchangeSettings
{
    public bool Enabled { get; set; } = true;
    public int MaxRows { get; set; } = 8;        // how many ladder rows to draw per side
    public bool Collapsed { get; set; } = false; // card shrunk to a small "expand" tab (click to toggle)
}

/// <summary>Classic Expedition explosive path planner &amp; placement overlay settings (managed via the web dashboard).</summary>
public sealed record StashValueSettings
{
    public bool Enabled { get; init; }
    public bool ShowSlotLabels { get; init; } = true;
    public bool ShowPanel { get; init; } = true;
    public bool IncludeInventory { get; init; } = true;
    public double MinLabelEx { get; init; } = 0.2;
    public double HighlightMinEx { get; init; } = 10;
    public int TopCount { get; init; } = 6;
    public bool PanelCollapsed { get; init; }
    public bool InventoryPanelCollapsed { get; init; }

    public StashValueSettings Sanitized() => this with
    {
        MinLabelEx = double.IsFinite(MinLabelEx) ? Math.Max(0, MinLabelEx) : 0.2,
        HighlightMinEx = double.IsFinite(HighlightMinEx) ? Math.Max(0, HighlightMinEx) : 10,
        TopCount = Math.Clamp(TopCount, 1, 15),
    };
}

public sealed record ExpeditionSettings
{
    public bool Enabled { get; set; }
    public bool ShowPlannedCircles { get; set; } = true;
    public bool ShowPlacedCircles { get; set; } = true;
    public bool MergeOverlappingCircles { get; set; } = true;
    public bool ShowPathInWorld { get; set; } = true;
    public bool ShowPathOnMap { get; set; } = true;
    public bool ShowWarningRemnants { get; set; } = true;
    public bool HideNavPathsInExpedition { get; set; }
    public string CalculateHotkey { get; set; } = "F5";

    // Reserve F6–F12 for the established radar controls and the in-game settings panel.
    public static int CalculateHotkeyVk(string? key)
    {
        var value = key?.Trim().ToUpperInvariant();
        if (value is { Length: 2 } && value[0] == 'F' && value[1] is >= '1' and <= '5')
            return 0x70 + value[1] - '1';
        if (value is { Length: 7 } && value.StartsWith("NUMPAD", StringComparison.Ordinal) && value[6] is >= '0' and <= '9')
            return 0x60 + value[6] - '0';
        return value switch
        {
            "INSERT" => 0x2D, "HOME" => 0x24, "END" => 0x23,
            "PAGEUP" => 0x21, "PAGEDOWN" => 0x22, "PAUSE" => 0x13,
            _ => 0,
        };
    }

    public string PlannedCircleColor { get; set; } = "#B060FF";
    public string PlacedCircleColor { get; set; } = "#FF4444";
    public string WorldPathColor { get; set; } = "#FFA833";
    public string MapPathColor { get; set; } = "#FF5555";

    /// <summary>Enabled bricking/danger remnant keys (ExpeditionPlanner.DangerCatalog). Any remnant carrying one is avoided + marked with a red X.</summary>
    public List<string> WarnKeys { get; set; } =
        Core.Game.ExpeditionPlanner.DangerCatalog.Where(d => d.DefaultWarn).Select(d => d.Key).ToList();

    /// <summary>Per-upside remnant scoring weights (key → {multiplier, increase}).</summary>
    public Dictionary<string, ExpeditionRemnantWeight> RemnantWeights { get; set; } =
        Core.Game.ExpeditionPlanner.UpsideCatalog.ToDictionary(
            u => u.Key,
            u => new ExpeditionRemnantWeight { Multiplier = u.DefaultMult, Increase = u.DefaultInc },
            StringComparer.OrdinalIgnoreCase);

    public float RunicMonsterWeight { get; set; } = 3.0f;
    public float RunicMonsterLogbookWeight { get; set; } = 3.0f;
    public float NormalMonsterWeight { get; set; } = 0.2f;
    public float ChestCurrencyWeight { get; set; } = 2.0f;
    public float ChestLeagueWeight { get; set; } = 2.0f;
    public float ChestMapsWeight { get; set; } = 1.2f;
    public float ChestUniquesWeight { get; set; } = 1.0f;
    public float ChestOtherWeight { get; set; } = 0.8f;
    public float MonolithExWeight { get; set; } = 0.5f;
    public int LogbookCaveRunicMul { get; set; } = 3;
    public int LogbookCaveArtifactMul { get; set; } = 3;
    public int LogbookBossRunicMul { get; set; } = 10;

    /// <summary>Manual overrides (0 = auto-detect from HUD / area mods).</summary>
    public int ExplosivesOverride { get; set; } = 0;
    public float RadiusOverrideGrid { get; set; } = 0f;
    public float RangeOverrideGrid { get; set; } = 0f;

    public float MaxSearchSeconds { get; set; } = 5f;
    public int SearchThreads { get; set; } = 2;
    public int PopulationSize { get; set; } = 64;
    public int ValidatedIntermediatePoints { get; set; } = 1;

    public Core.Game.ExpeditionPlanner.Config ToPlannerConfig() => new()
    {
        WarnKeys = new HashSet<string>(WarnKeys ?? new(), StringComparer.OrdinalIgnoreCase),
        RemnantWeights = (RemnantWeights ?? new()).ToDictionary(
            kv => kv.Key,
            kv => new Core.Game.ExpeditionPlanner.RemnantWeight(Weight(kv.Value?.Multiplier ?? 1f, 10), Weight(kv.Value?.Increase ?? 0f, 10)),
            StringComparer.OrdinalIgnoreCase),
        RunicMonsterWeight = Weight(RunicMonsterWeight, 20),
        RunicMonsterLogbookWeight = Weight(RunicMonsterLogbookWeight, 20),
        NormalMonsterWeight = Weight(NormalMonsterWeight, 10),
        ChestCurrencyWeight = Weight(ChestCurrencyWeight, 20),
        ChestLeagueWeight = Weight(ChestLeagueWeight, 20),
        ChestMapsWeight = Weight(ChestMapsWeight, 20),
        ChestUniquesWeight = Weight(ChestUniquesWeight, 20),
        ChestOtherWeight = Weight(ChestOtherWeight, 20),
        MonolithExWeight = Weight(MonolithExWeight, 10),
        LogbookCaveRunicMul = Math.Clamp(LogbookCaveRunicMul, 0, 20),
        LogbookCaveArtifactMul = Math.Clamp(LogbookCaveArtifactMul, 0, 20),
        LogbookBossRunicMul = Math.Clamp(LogbookBossRunicMul, 0, 30),
        MaxSearchSeconds = Math.Max(0.5f, Weight(MaxSearchSeconds, 30)),
        SearchThreads = SearchThreads,
        PopulationSize = PopulationSize,
        ValidatedIntermediatePoints = ValidatedIntermediatePoints,
    };

    private static float Weight(float value, float max) => float.IsFinite(value) ? Math.Clamp(value, 0, max) : 0;
}

public sealed class ExpeditionRemnantWeight
{
    public float Multiplier { get; set; } = 1f;
    public float Increase { get; set; } = 0f;
}

/// <summary>Category-controlled automatic draw-only route selection.</summary>
public sealed record AutoRadarSettings
{
    public bool Enabled { get; init; }
    public bool Transitions { get; init; } = true;
    public bool Bosses { get; init; } = true;
    public bool Waypoints { get; init; } = true;
    public bool Checkpoints { get; init; } = true;
    public bool Rewards { get; init; } = true;
    public bool Mechanics { get; init; }
}

public sealed class GroundItemSettings
{
    public bool Enabled { get; set; } = true;
    public bool UseCurrencyPriceTiers { get; set; } = true;
    public double HighlightMinEx { get; set; } = 10.0;   // border/emphasis when value ≥ this many Exalted
    // Per-bucket value FLOORS (Exalted): a drop is labelled only if its value clears the floor for its
    // bucket. Uniques / Currency / everything-else are tuned separately because their value scales differ.
    public double UniqueMinEx { get; set; } = 5.0;       // uniques floor
    public double CurrencyMinEx { get; set; } = 1.0;     // currency floor
    public double OtherMinEx { get; set; } = 1.0;        // floor for everything else (runes/essences/fragments/…)
    // SHARED pricing-confidence threshold (ground, hover, altar, runeforge): a price with fewer units for sale or
    // recently traded is FLAGGED with a "?" and never highlighted, rather than hidden. 0 = never flag.
    public int MinSupply { get; set; } = 10;
    public string League { get; set; } = "";             // SHARED price league (ground + hover); blank = auto-detect current league
    // Draw the value chip ON the game's own loot tag (game-computed rect → no projection, no jitter) for
    // everything the game already names (currency/runes/essences/fragments/identified uniques), matched by
    // the tag's text. UNIDENTIFIED uniques (name hidden by the game) always use the world-projected reveal.
    // When false, every priced drop uses the older world-projected chip (the pre-tag behavior).
    public bool AnchorValuesToTags { get; set; } = true;
    // Which item-value category GROUPS get a ground label (see RadarApp.CategoryGroup). Default: uniques +
    // the high-value stackables. Empty list ⇒ nothing shows.
    public List<string> Categories { get; set; } = new()
    {
        "Uniques", "Currency", "Forgemarks", "Runes", "SoulCores", "Essences", "Fragments",
        "UncutGems", "Delirium", "Tablets", "Idols", "Abyss", "Ritual",
    };
    // Ritual altar shop: hide the price label of rewards worth less than this (0 = label everything priced).
    public double RitualMinEx { get; set; } = 0;
    // Ritual altar shop: rewards worth at least this many Divine Orbs get a pulsing tile frame and a large
    // filled chip (0 = off).
    public double RitualJackpotMinDiv { get; set; } = 1.0;
    // Identified magic/rare drops: "worth picking up" label from mod tiers (see RareScoringSettings).
    public RareScoringSettings Rares { get; set; } = new();
}

/// <summary>"Worth keeping / picking up" for identified magic/rare gear: how well its mods fit a popular build
/// (Pricing/RareItemScorer), overridden by the user's own EE2 price checks (Pricing/PriceCheckHistory).</summary>
public sealed class RareScoringSettings
{
    public bool Enabled { get; set; } = true;
    public double MinScore { get; set; } = 7.0;   // build-fit points needed (a T1 mod is worth 1–5 points)
    public double MinKeepEx { get; set; } = 5.0;  // once price checks exist: worth keeping from this many Exalted
    // The same bar in Chaos Orbs, which follows the Exalted price as it falls; 0 = use MinKeepEx.
    public double MinKeepChaos { get; set; } = 0.0;
    public bool LearnPrices { get; set; } = true; // learn from Exiled-Exchange-2 price checks
    public int PriceTtlDays { get; set; } = 7;   // price checks expire after this many days; they lose trust before that
    public int MaxShownMods { get; set; } = 3;    // mods listed on the label
    // Unidentified rares (mods unknown until identified): flag the best base of its kind at a high item
    // level, where the top mod tiers can roll. Jewellery/belts/quivers never count as a top base.
    public bool UnidTopBases { get; set; } = true;
    public int UnidMinItemLevel { get; set; } = 82;
    // White bases a community price sheet values at 5 Chaos or more at item level 82+ (BaseValueTable).
    public bool ValuableBases { get; set; } = true;
}

/// <summary>Hover price chip: while you hover an item in ANY item UI (inventory / stash / vendor / reward),
/// draw a small price chip beside the game's tooltip. Uniques price by 2D art (works on unidentified ones —
/// the game hides the name); everything else by base name. Stacks show per-unit AND stack total. Unlike the
/// ground overlay this ignores value floors/category toggles — hovering is explicit intent, so any priced
/// item shows.</summary>
public sealed class HoverPriceSettings
{
    public bool Enabled { get; set; } = true;
    public bool ShowItemInspection { get; set; }
    public double HighlightMinEx { get; set; } = 10.0;   // emphasize the chip when the (stack) value ≥ this many Exalted
}

/// <summary>
/// The full radar icon style table. Every default mirrors the formerly hardcoded values in
/// <c>OverlayRenderer</c>, so a missing/partial config renders identically to before.
/// </summary>
public sealed class RadarStyles
{
    // Monster dots by rarity.
    public IconStyle MonsterNormal { get; set; } = new("Circle",   "#FF3333", 0.95f, 2.6f);
    public IconStyle MonsterMagic  { get; set; } = new("Fang",     "#73A6FF", 0.97f, 5.5f);
    public IconStyle MonsterRare   { get; set; } = new("Claw",     "#FFD926", 1.00f, 7.5f);
    public IconStyle MonsterUnique { get; set; } = new("Skull",    "#FF7300", 1.00f, 8.0f);

    // Other entity categories.
    public IconStyle Player        { get; set; } = new("Person",  "#4DF2FF", 1.00f, 3.4f);
    public IconStyle Npc           { get; set; } = new("Chat",    "#FFD933", 0.95f, 4.2f);
    public IconStyle ChestRare     { get; set; } = new("Chest",   "#FFD926", 0.95f, 5.0f);
    public IconStyle ChestUnique   { get; set; } = new("Crown",   "#FF7300", 0.95f, 5.5f);
    public IconStyle ChestMagic    { get; set; } = new("Chest",   "#7AA2FF", 0.90f, 4.2f) { Enabled = false };
    public IconStyle ChestNormal   { get; set; } = new("Chest",   "#C8C8C8", 0.85f, 3.8f) { Enabled = false };
    public IconStyle Transition    { get; set; } = new("Stairs",  "#66FF99", 0.95f, 5.0f);
    public IconStyle Poi           { get; set; } = new("MapPin",  "#8CBFFF", 0.80f, 3.6f);

    // Tile landmarks (shape marker + text label at the group centroid).
    public IconStyle Landmark      { get; set; } = new("Diamond", "#F259F2", 1.00f, 5.0f);

    // Metadata-matched overrides (first enabled match wins). Seeded with common PoE2 mechanics.
    public List<MechanicStyle> Mechanics { get; set; } = new()
    {
        // Match the actual league POI marker ONLY. The old bare "Expedition" substring (with an empty
        // category gate) hijacked EVERY entity carrying "Expedition" in its path — the combat mobs
        // (".../...CrabExpedition", category Monster) and the transient detonation effects
        // (".../Objects/Expedition2EncounterCrack", category Other) all got the marker icon. The
        // dir-qualified key hits only "Expedition2/Expedition2Encounter" (NOT the "/Objects/...Crack"
        // path), and the Other gate keeps it off the monsters. ("ExpeditionEncounter" was also dead —
        // the real path is "Expedition2Encounter" with a digit, so that key matched nothing.)
        new() { Name = "Expedition", Match = new() { "Expedition2/Expedition2Encounter" }, Categories = new() { "Other" }, Shape = "Flag", Color = "#26E6D9", Opacity = 1f, Size = 7f },
        // Ritual/Breach/Essence are gated to the mechanic MARKER (Object/Other) so the bare substring can't
        // hijack the league's combat monsters (e.g. "Metadata/Monsters/LeagueRitual/…", "…LeagueBreach/…").
        new() { Name = "Ritual",     Match = new() { "Ritual" }, Categories = new() { "Object", "Other" },  Shape = "Star",     Color = "#FF3355", Opacity = 1f, Size = 7f },
        new() { Name = "Breach",     Match = new() { "Breach" }, Categories = new() { "Object", "Other" },  Shape = "Portal",   Color = "#A64DFF", Opacity = 1f, Size = 7f },
        // Match the league-strongbox DIRECTORY only ("Metadata/Chests/StrongBoxes/…") and gate to
        // Chest. The bare "Strongbox" term was too broad twice over: it tagged the box's spawned Vaal
        // guards (…Strongbox monsters — now excluded by the Chest gate) AND ordinary area chests that
        // merely carry "Strongbox" in their name (e.g. Chests/KedgeBayChests/KedgeBayChestStrongbox).
        // "StrongBoxes" hits the real boxes (BasicStrongboxLow lives under it) but not those.
        new() { Name = "Strongbox",  Match = new() { "StrongBoxes" }, Categories = new() { "Chest" }, Shape = "Chest", Color = "#FFB300", Opacity = 1f, Size = 6f },
        new() { Name = "Essence",    Match = new() { "Essence" }, Categories = new() { "Object", "Other" }, Shape = "Flask",    Color = "#33E0FF", Opacity = 1f, Size = 7f },
        // Match the real shrine namespace ONLY (Metadata/Shrines/Shrine_Trigger). A bare "Shrine" substring
        // false-positives on terrain cosmetics/spawners (GoblinShrineCosmetic, GoblinShrineSpawnerLeap) and
        // the ShrineFireDaemon effect carrier — none of which are the clickable shrine mechanic.
        new() { Name = "Shrine",     Match = new() { "Metadata/Shrines/" },                  Shape = "Star",     Color = "#7DFF7D", Opacity = 1f, Size = 6f },
    };
}
