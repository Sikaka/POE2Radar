# POE2Radar — Contributor Guide

External memory-reading **map/radar overlay for Path of Exile 2**. .NET 10, Windows, x64 only.
Reads game state out of process (no injection) and draws an overlay; an opt-in auto-flask feature
sends keystrokes. Forked from a PoE1 framework, since rewritten around the live PoE2 layout.

## Non-negotiable rules

**PoE2, not PoE1.** Offsets are PoE2-specific and drift with patches. Validated values live in
`Game/Poe2Offsets.cs` (marked `✓` when confirmed live); re-discover via the `POE2Radar.Research` probes.

**Stay external.** Memory access via `OpenProcess` + `ReadProcessMemory`. **Never** inject into the
PoE2 process — no DLL injection, no function hooking, no packet manipulation.

**Input/automation (opt-in).** The overlay may send keystrokes via `SendInput`
(`Input/SendInputNative`) for auto-flask only. Rules: foreground-gated (only when PoE2 is focused),
in-game-gated, per-action cooldowns, master kill-switch hotkey (F8). Keep automation minimal and
clearly gated — a personal QoL tool, not a headless bot.

**Offset discovery lives in Research.** The overlay just reads; reverse-engineering/probes live in
`POE2Radar.Research`. When a patch breaks reads, run the Research probes, re-validate, commit.

**Three-pillar layout.** Exactly three projects:
- `src/POE2Radar.Core` — memory plumbing + the PoE2 offset table + the live read layer. Read-side.
- `src/POE2Radar.Overlay` — tick loop, Direct2D overlay, HTTP API, opt-in input. The deliverable `.exe`.
- `src/POE2Radar.Research` — dev-time discovery/validation tooling. Never linked into the overlay.

## Architecture

**Entry point:** `src/POE2Radar.Overlay/Program.cs` — attach (`ProcessHandle.AttachToPoE`) →
`Bootstrap.ResolveGameStateSlot` (AOB scan for the GameState pointer, validated by a working chain)
→ `RadarApp.Run`.

**Core read layer:**
- `MemoryReader.cs`, `ProcessHandle.cs`, `Native/` — Win32 + typed reads. `AttachToPoE` lists the
  PoE2 client process names.
- `Game/Poe2Offsets.cs` — **single source of truth for all PoE2 offsets** (validated + GameHelper2-
  sourced; markers `✓` = confirmed live).
- `Game/Poe2Live.cs` — the live reader: resolves GameState → InGameState → AreaInstance →
  LocalPlayer each tick; reads player vitals, walks the entity std::maps into categorized dots
  (rarity, reaction/hostility, POI via MinimapIcon, HP), reads the walkable terrain grid, the map
  UI element (visibility/shift/zoom), tile landmarks, and area/character info. Caches per-entity
  component addresses; cache key is the AreaInstance address (invalidates on zone change).
- `Game/GameStructs.cs` — blittable structs (`StdVector`, `Vector2/3`, `VitalStruct`).
- `Game/AobScanner.cs` + `AobPatterns.cs` — pattern scan for the GameState global slot.
- `Game/LifeValidator.cs` — value-scan to find the Life component by HP (Research `--hp`).
- `Game/ItemModTranslator.cs` — renders item mods (internal mod id + rolled values read from memory) to
  the game's English stat lines (e.g. `IncreasedLife5 [67]` → "+67 to maximum Life"). Two embedded RePoE
  PoE2 tables (`poe2_mod_stats.json` mod→stat-ids, `poe2_stat_descriptions.json` GGG stat descriptions),
  regenerated per patch via `resources/poe2-data/regenerate.py`. Validate with `--inventory --itemmods`.
- `Pathfinding/MapProjection.cs` + `GridConstants.cs` — isometric grid→screen projection and the
  grid↔world scale (250/23 ≈ 10.87).

**Overlay** (`src/POE2Radar.Overlay/`):
- `RadarApp.cs` — **two threads** (the render thread is never blocked by the heavy walk):
  - *Render loop* (`Tick`, ~`FpsCap` Hz): fast per-frame reads on its OWN reader stack (`_liveRender`) —
    live player/vitals/camera/map + auto-flask + HP-bar live pos — then draws from the lock-free
    published snapshots. Publishes `RadarState` for the API.
  - *World loop* (`WorldLoop`→`WorldTick`, ~30 Hz, own thread + reader `_live`): the heavy entity/terrain/
    landmark walk + mod catalog + HP-bar specs + item labels + atlas update + nav/route maintenance.
    Publishes an immutable `WorldSnapshot` (+ a separate `AtlasRender` bundle) the render thread reads
    lock-free (volatile reference swap, same idiom as `_state`).
  - Three INDEPENDENT reader stacks over the one `ProcessHandle` (RPM is concurrency-safe; the per-instance
    buffers/caches are NOT): `_live` (world), `_liveRender` (render), `_liveApi` (HTTP/tile scans). `_atlas`
    is internally locked, so it's shared. HP-bar live reads carry the mob's Render/Life component addresses
    in the spec (`Poe2Live.TryBarComponents`/`TryLiveBarAt`) so the render thread reads them with no shared
    cache. The render thread gates drawing of snapshot data on `snap.AreaHash == liveAreaHash` (zone-load
    guard). `/state` exposes `worldMs`/`renderMs` timers. Auto-flask STAYS on the render thread.
- `Overlay/OverlayWindow.cs` — per-pixel-alpha layered window (`UpdateLayeredWindow`), tracks the
  game window. `Overlay/OverlayRenderer.cs` — Direct2D: terrain bitmap + entity dots + landmark
  markers + world-space HP bars + player blip + HUD. Drawn only when PoE2 is focused. Icon
  shape/color/opacity/size per item, metadata-matched "mechanic" overrides, and HP-bar geometry are
  config-driven via `RadarSettings.Styles` / `.HpBars` (defaults mirror the old hardcoded look) and
  editable live in the Console Settings tab. HP-bar rarity is signaled by scaling border weight.
  Icon *shapes* are named SVGs from `Overlay/IconLibrary.cs` — built-in set materialized to an
  `icons/` folder next to the exe on first run (sibling of `config/`); any `*.svg` dropped there
  (single/multi `<path>`) overrides a built-in or adds a new icon. `Overlay/SvgPath.cs` parses each
  path `d` (M/L/H/V/C/S/Q/T/Z + A→cubic) into figures the renderer normalizes (viewBox→unit) and
  caches as an `ID2D1PathGeometry` per name.
- `Overlay/TerrainBitmap.cs` — bakes the walkable grid into a bitmap, rebuilt per area.
- `Web/ApiServer.cs` — read-only HTTP API on `localhost:7777` (`/state`, `/entities`, `/landmarks`,
  `/api/icons` — the icon library for the dashboard's SVG-preview shape pickers).
- `Input/SendInputNative.cs` — scancode `SendInput` for auto-flask.

**Research** (`src/POE2Radar.Research/Program.cs`) — **post-patch recovery starts here**:
`--recover [--deep]` (relaxed AOB + structural GameState validation, then brute-forces
InGameState→AreaInstance→LocalPlayer and prints the block shift), `--verify-fields` (re-locates the
fields that DON'T move with that block — AreaInfo, area level/hash, entity maps, terrain, UiRoot,
Camera — each by shape, marking which committed offsets still match), and `--map-watch` (toggle-diff
to re-pin the UiElement visibility bit). Run those three in order after a patch before anything else.
⚠ These hunts must NOT require 8-byte-aligned pointers: PoE2 stores raw pointers into string blobs
and mid-buffer (WorldAreas row strings, terrain StdVector end pointers), so an alignment filter
silently hides the very fields you are looking for.

Other probes: `--hp` (value-scan), `--vitals`
(dump the local player's Life component — what the configured Health/Mana/ES offsets read + every
valid VitalStruct in the component; the per-patch re-validation for the auto-flask pools), `--chain`,
`--entity`, `--find`/`--find-entities`/`--find-terrain`/`--find-map`, `--tiles`, `--rarity`,
`--info`, `--inventory` (player inventory + item structure: lists every inventory with box dims, dumps
each item's slot/rarity/identified/art/stack/components, `--inv N` for one inventory by id, `--itemmods`
for explicit/implicit mod ids + rolled values; self-validates the drift-prone vec hops) + `--itemdump
<hexItemAddr>` (deep single-item probe: Mods rarity/identified + per-affix id/value + Mods.dat row scan,
LocalStats statIndex→value, Sockets contents), `--watch` (area-change logger),
`--item-slots` (every visible item slot the stash-value overlay sees — grouped by parent, `grid`/`cell`,
viewport-clip drops, ancestor chain of a stash slot), `--item-refs` (every visible element with `+0x4F8` set,
unfiltered), `--ui-rects [--minx N]` (visible text elements + screen rects, for anchoring),
`--dump`, `--presence` (walk-stable before/after diff to
find a buffed scalar), `--devtree` (browser-based live memory/UI/entity explorer at
`localhost:7778` — `DevTree/DevTreeServer.cs` + `DevTreeHtml.cs`; the PoE2 stand-in for ExileApi's
DevTree), and `--atlas-probe` (one-shot ATLAS PROJECTION recovery/validation — run with the Atlas map
open after a patch: re-locates the node class + canvas, validates every offset (PASS/⚠DRIFT), and prints
the derived projection + paste-ready offsets; the `--atlas-{xform,canvas,nodes2,readnodes,corr}` probes
remain for deep re-discovery), and `--atlas-graph` (validates the node GRAPH — per-node grid coords
`AtlasNode.GridPos +0x320` + the connection-edge `StdVector` `AtlasGraph.ConnectionsVec` on the canvas
`+0x5A8`; brute-scans for both so it self-heals on drift — the basis for node-to-node atlas pathfinding).

**Atlas overlay projection** (✓ live, pan + zoom): atlas nodes are UiElements; a node's screen pos is
`screen = (UIscale × zoom) × relPos + offset` — relPos `+0x118` (read live; PAN is baked in), zoom =
node/canvas scale `+0x130` (read live), UIscale = winH/1600, offset calibrated once (F10/F11). NOT a
perspective homography. Calibration is a scale+translate RANSAC fit (`AtlasHomography`); the linear part
is rescaled by liveZoom/calibZoom each frame. See `resources/atlas-research-notes.md` "FULLY SOLVED".

## Key facts (validated live; re-verify per patch)

- Chain: AOB "Game States" → GameState → InGameState (active state) → `AreaInstance @ +0x2A0` →
  `LocalPlayer @ +0x5D0`. **The AOB pattern must NOT pin the trailing jnz displacement** — the
  2026-09-05 league patch shifted it and killed the scan outright. Match `48 39 2D ?? ?? ?? ?? 0F 85`
  only; that leaves ~3 candidate slots which `Bootstrap` disambiguates by validating the chain.
- AreaInstance: AreaInfo `+0x98` (→ WorldAreas row: Code `+0x00`, Name `+0x08`, both raw UTF-16
  pointers), AreaLevel `+0xBC`, AreaHash `+0x114`, AwakeEntities std::map `+0x6F0` / Sleeping `+0x700`,
  TerrainStruct `+0x8D0` (inline, not a pointer; walkable `+0xD0`, BytesPerRow `+0x130`).
  The entity-map/player/terrain/ServerData block shifted +0x10 in the 2026-09-05 league patch, but the
  **header moved the other way (-0x08)** — do not assume one uniform shift. `+0xA0` still holds a valid
  pointer, but to the WorldAreas.dat *file object*, not the row, so a stale AreaInfo offset fails
  silently rather than nulling out.
- Entity: Details `+0x08`, ComponentList `+0x10`; component map via ComponentLookUp StdBucket.
  Rarity = ObjectMagicProperties `+0x144`; hostility = Positioned.Reaction `+0x1E0` (friendly = bit
  pattern `(b&0x7F)==1`); grid = Render world `+0x138` / 10.87; Life HP `+0x1A8` / Mana `+0x1F8` / ES
  `+0x230`; Player name `+0x1B0`, level `+0x204`.
- Map UI: UiRoot `InGameState +0x300`; Camera `+0x378`; MouseOver host `+0x310`. UiElement Self `+0x08`,
  Children `+0x10` (both UNCHANGED), but **everything after Children shifted -0x18** in the 2026-09-05
  league patch: Flags `+0x168` (visible = bit `0x0B`), RelativePos `+0x100`, LocalScaleMul `+0x118`,
  SizeW/H `+0x270`/`+0x274`, Text `+0x378`. MapUiElement Shift `+0x350`, DefaultShift `+0x358`
  (= (0,-20)), Zoom `+0x390`. Re-pin the visibility bit with `--map-watch` (toggle-diff) rather than by
  eye: the map elements are the only ones whose DefaultShift is exactly (0,-20).
- Inventory (✓ live, Research `--inventory`): `AreaInstance +0x5B0` → ServerData → `+0x48` PlayerServerData
  vec `[0]` → ServerDataStructure → `+0x320` PlayerInventories vec (InventoryArrayStruct stride `0x18`:
  `+0x00` id, `+0x08` → InventoryStruct, `+0x10` = ptr−0x10 fingerprint). ServerData `+0x2160` =
  std::wstring **current league name** (✓ live 2026-09-05, Research `--league`) — verbatim
  poe.ninja/poe2scout `Value` incl. the "HC " prefix (e.g. "HC Runes of Aldur"), so it auto-detects the
  HC vs SC price league. InventoryStruct: TotalBoxes(X,Y)
  `+0x150`, ItemList vec(ptr→InventoryItemStruct, len X·Y) `+0x170`. InventoryItemStruct: Item entity
  `+0x00`, Slot `+0x08`. Item = Entity; Mods rarity `+0x94`/identified `+0x90`, affix vecs Implicit `+0xA0`/
  Explicit `+0xB8`/Enchant `+0xD0` (ModArrayStruct stride `0x40`, `+0x28` → Mods.dat row → first qword →
  UTF-16 internal mod id); Stack count `+0x18`; RenderItem art `+0x28`.
- Item UIs (✓ live 2026-12-18, Research `--item-slots`): a slot is a visible UiElement whose `+0x4F8` → item
  entity with a RenderItem. Inactive stash tab pages are properly hidden (tab host children, flags `…06F2`), so
  the visible-subtree prune handles tabs; scrolled-out rows keep their visible bit, so `Poe2Live.SlotOnScreen`
  drops slots outside an ancestor ≥ 1.5× their area. ⚠ A slot's own CELL carries a PositionModifier that
  cancels the slot's RelativePos (currency: −3276/+3276), so the cell's rect alone computes off-screen — never
  clip a slot by a same-size ancestor. Item entity addresses are recycled on tab switch/item moves: never trust
  a cached item address without re-validating (the identity cache is checked against the RenderItem component
  address — a stale cache put chips on empty cells). Inventory grid = right-half slots whose parent is ≥ 3× the
  slot (gear sockets are one-slot parents); inventory gold = the bare-number text element below the grid.
- **Still TBD:** camera world→screen matrix (for world-space nameplates). (Area Name is solved — see
  AreaInfo `+0x08` above.)

## Releasing

**The GitHub release build is triggered ONLY by pushing a `v*` tag** — NOT by pushing to `main`
(`.github/workflows/release.yml`: `on: push: tags: ["v*"]`). A version bump + commit + push to `main`
will NOT build or publish anything on its own. To cut a release:
1. Bump `<Version>` in `src/POE2Radar.Overlay/POE2Radar.Overlay.csproj` and commit.
2. Push the branch, then create a **lightweight** tag matching the version and push it:
   `git tag v0.15.3 && git push origin v0.15.3` (lightweight = points straight at the commit, the
   existing convention; the workflow re-derives the baked-in `Version` from the tag name).
The workflow publishes a self-contained single-file win-x64 exe, zips it, and creates/updates the
GitHub Release. **Don't push a release tag unless asked** — tagging is what ships a build to users.

## Dependencies
- `Vortice.Direct2D1` (overlay rendering). Targets `net10.0-windows`, x64.
