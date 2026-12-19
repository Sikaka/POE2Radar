# PoE2 1.0 launch recovery

## Steam build 27491293, December 18

Read-only validation on `PathOfExileSteam.exe`, SHA-256
`E2631A38D0F60BF6B09A65322FE89832E179E72BC1446BE235A2BED27292CB8E`.
The loaded character was in Early Access league, in Shoreline Hideout. Both the previous
and newly integrated readers were checked against this process before adjusting offsets.

| Read | Live result |
| --- | --- |
| State and map | Core smoke passed. AreaInfo `+0xA8`, level `+0xCC`, instance counter `+0x8E0`, terrain `+0x940`, GameUi `+0x308`, camera `+0x328`; 898 × 1035 walkable grid. Two map elements at zoom 0.5. |
| Entities and vitals | Awake `+0x750`, sleeping `+0x760`; 2,445 dormant records, 256/256 sampled live IDs matched map keys. An eight-second distant-reader sample in the hideout returned zero false monster/chest markers. Health `Life+0x1B0` 2,137/2,137, mana `+0x208` 637/637, ES `+0x248` 1,031/1,031. |
| Atlas | World panel child 23 with 21 children; 561/561 nodes named, grid `+0x348`, connection vector `+0x5F8`, 862 edges, all sampled endpoints valid, 559 graph vertices. The Early Access Atlas had no loaded Conquerors castles, Recruitment Outposts or player-hideout nodes. |
| AreaGraph | `AreaInstance+0x4D8`, graph stride `0x98`, room vector `+0x58`, room stride `0x38`; one room resolved to `shoreline_hideout.arm` with bounds (4,4)–(35,41). `TgtFile+0x28` → short detail StdWString at `+0x00` resolved `Hideout` for `Shoreline_Hideout.tdt`. Campaign target matching still needs a corresponding campaign zone. |
| Item slots | Inventory hover identified Gothic Quarterstaff at `UiElement+0x4E0` (one visible matching reference); `+0x4F8` had none. Prefer `0x4E0`, retain `0x4F8` as a validated-item fallback for older layouts. |
| Gear | Equipped Hawker's Jacket: Mods `+0x240` item level 80, six explicit mods; Sockets `+0x18` inline types returned one socket, matching the socketed RuneEnhance entity at `+0x30`. Hovered quarterstaff item level 25 with four explicit mods and one socket on the socketed sample. |
| Exchange | The structural panel matcher resolved the open exchange with `HaveQty=1` from child 8. Offered stock `+0x490` had five priced rows (top 182:1) and a remainder. Wanted stock `+0x478` had a valid single priced row (1:5000, count 11), without a remainder. Keep support for one-row and one-sided markets. |
| League | ServerData `+0x22E0` still reads the active league, Early Access. |

The `--verify-new-offsets` probe reports the sleeping map, AreaGraph, hover-slot references,
gear inspection and any visible reward or battlefield panels. League-specific encounter offsets
need a corresponding loaded encounter for independent confirmation on this build.

## v0.20.0 feature integration

- PR #27 (davidgao93) supplied the Expedition animated marker `+0x288`, HUD child 102 and map-info
  child 6, with a live 19-explosive Grand Expedition Logbook capture. The optional planner validates
  the detected HUD counter, marker paths, walkable terrain, placement range and selected warnings.
- PR #15 (Sunkyoku) supplies community tile/detail and entity targets. The existing short tile-name
  and AreaGraph validation above supports the expanded catalog.
- PR #17 (Sunkyoku) supplies vendor/stash panel classification and item rules. The new reader uses
  the shared validated item-slot and inspection paths, including `+0x4E0` and the `+0x4F8` fallback.
- PR #25 (xmrea / shanhq96) supplies persistent Abyss observations, optional price tiers, localized
  item-name aliases and the bundled rare gear fit tables.

`--verify-new-offsets --sample-expedition --sample-ui-items --sample-community` prints read-only
observations for the corresponding active encounter, open panel and area. Build and fixture checks
cover the new readers' structural classification and planner behavior. A live game session was
unavailable when this release's additional features were integrated.

## Steam build 27464856, December 17

Compared [poe2-helper at 7b916ea](https://github.com/mooltik/poe2-helper/blob/7b916ea35676e193ae8a2a9302f1a7468505321c/src/memory/offsets.rs)
with [GameHelper2Fork at 886d798](https://github.com/gahehe/GameHelper2Fork/blob/886d798348912785d56cc0120df2e52c35523508/GameHelper/RemoteObjects/States/InGameStateObjects/ImportantUiElements.cs).
The Rust offsets credit GameHelper2Fork, so agreement counts as one source. The following
observations come from the running Steam client. All offsets are hexadecimal.

| Read | Evidence and decision |
| --- | --- |
| Core state | State +290 reaches AreaInstance, +308 GameUi and +328 the camera controller. Area +5D0 points to the player vector's inline storage at +5E8 here. Keep the vector lookup. Area +750 produced 54 entities including 17 POIs in Shoreline Hideout. The terrain at +940 produced an 898 × 1035 grid. |
| Area identity | The community area hash at +12C and our client instance sequence at +8E0 are different. The API's historical `areaHash` field uses the latter for cache invalidation. A revisit can change it without changing the layout. |
| UI | The two map elements had different parents. The large map followed GameUi +9C8 → +300 and the minimap followed +808 → +28. Both had default shift (0, −20) at +358 and zoom 0.5 at +394. Keep structural discovery. Hovering Ange resolved `Metadata/NPC/Hideout/Ange` through state +2F0 → +3F0 → +A8 and cleared over UI. The old +310 returned an invalid entity. |
| Atlas catalog | The previous prefix scan picked up 16 MapKeyTier item rows. Area +B0 is the WorldAreas.dat holder. Check its file name at +08 and read the row vector through +28. Its 558 rows used stride 2E0. Verify that the current area row at area +A8 belongs to the vector. The code and localized name pointers are at +00 and +08. |
| Atlas nodes | The character had 670 distinct grids at node +348 and 126 distinct area codes via node +320. The canvas vector moved from +5E8 to +5F8. All 1,007 edges had both endpoints on known grids, covering 669 nodes. Each edge spans 20 decimal bytes with endpoints at +04 and +0C. A badge child's name moved to +2C8. This restored three Deadly Map Boss tags. Four routes were published from accessible nodes. No player marker was available in the hideout. |
| Exchange | Panel +490 held the visible depth ladder. Reverse +478 was empty. Validate the +4A8 ratio label against child 14 and read quantity from child 8 (decimal indices). At 324 Exalted per Chaos the top row held 2,592 Exalted, enough for eight Chaos. The other four rates were 164, 163, 160 and 157. Skip the zero/zero remainder. No order was submitted. The reverse market still needs its own live check. |
| Expedition | The reference recipe file and ours agree after parsing all 34 runes, 321 recipes and 175 weights. That does not validate the patch's station layout or market prices. Monolith and Runeforge prices default off until an actual encounter can be checked. Keep encounter markers and ignore the minimum-value gate while pricing is off. |

### Castle identification

Match the internal prefix `Conquerors_Castle_` on a loaded node. The table below lists
WorldAreas records. Their existence establishes names only. The Early Access Atlas had zero
matching nodes and one `MapUberBoss_JadeCitadel` (The Jade Isles) at grid (0, −26).
Keep the Castle filter available at count zero. Ordinary Fortress, Stronghold and Hive
Fortress nodes must never qualify from their names alone.

| Code suffix | In-game area name |
| --- | --- |
| Ezomyte, Maraketh, Karui | Rathmire Castle, Lazarin Castle, Morukoa Castle |
| EzomytePvP, MarakethPvP, KaruiPvP | Ezomyte Castle, Maraketh Castle, Karui Castle |
| Unclaimed | The Last Bastion |
| Vampire, Vampire_Arena | Frozen Lake, The Sanguar Sanctuary |

Run `dotnet run --project tests/MarketAndAtlas -c Release` for offline checks.
With the Endgame tab visible, Research `--atlas-live` prints loaded counts and grid
coordinates by code. Use `--atlas-graph` to validate connectivity and `--atlas-gates`
to check how many names resolved. Cross-check the dashboard's `/api/atlas` node list
against the Conquerors Atlas before treating castle routing as verified. For prices,
compare `--exchange-read` against Market Ratio and use `--monolith` and `--runeforge`
at the same Expedition encounter before re-enabling predictions.

## Original launch observations

This candidate targets the Steam Windows client, build `27312575`, inspected on December 11,
2026. The SHA-256 of `PathOfExileSteam.exe` is
`FD0F0DAACFA58992E8212C4B00AFD9E0418D009DF4F058934B3DF6D84BEA4842`.
The root was first checked during maintenance. After launch, the core probe passed in Deserted
and the user confirmed that the terrain drew in the game.

## What the installed build shows

Offsets below are hexadecimal. RVAs are relative to the executable image.

| Area | Evidence |
| --- | --- |
| GameState | The shipping overlay signature reaches slot RVA `4C12098` at login. The root contains an active-state vector at `+10` and a state array at `+50` with twelve initialized interface pointers. Code that requests InGameState reads the interface at GameState `+90` (RVA `1B7F75E`). |
| Area and player | Area activation stores the AreaInstance at interface `+290` (RVA `11D4575`). The live player's entity is the first entry in the vector at area `+5D0`, with inline storage at `+5E8`. The `+670` field was empty during normal play. |
| Entity maps and POIs | The area constructor initializes matching tree sentinels at `+750` and `+760`. The first tree is walked during the local-player update (RVA `25138E8`). Confirm both maps and the MinimapIcon component on live entities. |
| Terrain and tiles | The area calls the inline terrain constructor at `+940` (RVA `18C1BC2`). The terrain base constructor initializes four consecutive vectors at `+D0` with stride `18`. Confirm the grid dimensions, walkable layer, tile stride, and tile path reads on a loaded map. |
| Area metadata | The area initializer stores the world-area row at `+A8` and writes level as a byte at `+CC` (RVAs `250EEE3` and `250EF8D`). The candidate uses the client instance counter at `+8E0` for the API's `areaHash` and for area freshness. A fresh client area object receives a new ID, including on revisits. |
| Map and camera | The gameplay UI getter reads interface `+308`. Map constructors reference shift `+350`, default shift `+358`, and the zoom candidate `+390`. The camera controller at interface `+328` exposes duplicate matrices at `+190` and `+1D0` in the live login process. Check map visibility and camera projection in-zone. |
| Loot, pricing, and vitals | Ground item names and art resolved on live drops. The league string at ServerData `+22E0` matched the poe.ninja ID and the overlay loaded prices. Life, mana, and energy shield matched the game UI. |
| Remaining samples | In-game placement of loot value chips, league reward panels, Atlas nodes/routes, and a second zone transition still need verification. The managed overlay starts with auto-flask off. |

## Run at launch

On the user's in-game signal, run from the repo root in PowerShell:

```powershell
& './recover-launch.ps1' -Action GoLive -WaitSeconds 120 -DurationSeconds 1800
```

GoLive fingerprints the running executable, waits for a loaded character, and starts a
30-minute area watcher. It then requires a usable player position, an entity tree containing
that player, and map projection data. It reports terrain and tiles separately so entity radar
can start while those reads are being repaired. The overlay starts with `--no-input` and shared
candidate settings. GoLive checks the managed process's local `/health` response and records its
first published `/state` snapshot.

| Go-live evidence | What to look for |
| --- | --- |
| `run.json` | The local client's PID, executable SHA-256, and exact staged build. A new hash means recheck root and field shapes against that executable. |
| `wait-area.log`, `root.log`, `chain.log` | The first confirms a loaded character. The root and chain probes are collected if the wait fails. |
| `core-*.log`, `fields.log`, `entities.log` | Core reports player position, terrain dimensions, tile paths, map projection, and entity/POI counts. Failed core checks trigger the field, entity, and map probes. |
| `overlay-baseline.json`, `map.log`, `area-watch.log` | The baseline confirms a published world and records counts. The map probe captures UI element properties. The watcher records changes as the player enters new areas. |
| `overlay.log`, `overlay-error.log` | Attach, startup, and rendering diagnostics. Reload preserves the previous build for rollback. |

After the world snapshot, inspect the actual game window with the Windows Computer Use skill.
Use the window returned by `list_windows` and capture the current view. When the full map is
open, compare walkable terrain, player position, and a known entity or waypoint with the game
map. Check a second area when the player gets there. If the window capture omits the separate
overlay layer, use the dashboard's entity and map readouts plus the player's view to confirm
alignment. Run `-Action Probe -Feature Map` while Tab is toggled if visibility or projection
needs investigation.

For an independent capture window while playing, run:

```powershell
& './recover-launch.ps1' -Action Watch -DurationSeconds 1800
```

### Feature checks

Run `& './recover-launch.ps1' -Action Probe -Feature <name>` in the relevant area or with the
panel open. Logs are grouped by run under `publish/1.0-candidate/logs/`.

| Name | Capture |
| --- | --- |
| Root | `--recover --root-only` works at login. Build `27312575` reports one structural root and `overlay signature: match`. |
| Fields | `--recover` and `--verify-fields` search for chain and field offsets by structure. |
| Map | `--map-probe` logs visibility flags, intrinsic sizes, shift, and zoom. Toggle Tab twice during the 15-second `--map-watch`. |
| Tiles / Entities | `--tiles` and `--validate` report tile paths, landmarks, and entity component samples. |
| Loot / Inventory | `--league`, `--groundlabels`, and `--inventory --itemmods`. |
| Atlas | `--atlas-probe` and `--atlas-graph` with the Atlas open. |
| Ritual / Monolith / Runeforge | Use with the corresponding reward panel visible. |
| Vitals | `--vitals` with known life, mana, and energy shield values. |

### Replacing the candidate

Use `-Action Stage` to build fresh binaries into a separate directory. Once the relevant probe
and core checks pass, run `-Action Launch` to activate that staged build. `-Action Reload` stages
then activates in one call. The runner stops the overlay instance it recorded and restores the
previous binary if the replacement fails its startup check. A successful reload also updates
the managed watcher. `-Action Status` reports the managed processes and health. `-Action Stop`
stops the managed overlay and watcher. `-Action Preflight` checks the staged files and captures
the signature at login.

### Automatic recovery

The overlay tries the configured signature first, then the shorter RIP-relative reference. Any
candidate needs a loaded chain ending at a character. Terrain recovery requires one plausible
match between tile dimensions, the byte stride, and the packed walkability vector. Entity-map
recovery requires the local player's ID and address in the same tree node. Map UI recovery
checks nearby self-referencing UI roots for a pair of map elements. These searches run at a
limited rate and do not edit the offset table.

If Steam installs another executable before first login, rerun the root check against the
running client and record the new build and hash before using these offsets.

### Campaign navigation validation (2026-12-19)

The v0.20.1 campaign marker work reuses the existing read-only AreaGraph and terrain readers.
In Ziggurat Encampment (`G3_town`), the live probe found three AreaGraphs with 33 rooms,
18 valid `.arm` room records and 16 of 25 sampled tile-detail names, including an area transition.
All 256 sampled sleeping-entity map keys matched their entity IDs. The town had no applicable
community objectives, so catalog precedence, marker snapping, completion and live-target handoff
were also checked with the campaign navigation regression fixtures in `tests/MarketAndAtlas`.

### Atlas and item panel follow-up (v0.20.2, PR #30)

The Atlas reader now bulk-reads canvas pointers and node fields, with a bounded full scan cadence
and deduplicated per-frame position reads. The Shrine component's `+0x24` consumed byte and
Targetable `+0x69` were reported by the contributor from before/after live interaction samples.
The Expedition counter discovery now checks visible HUD branches for the known detonator layout.
The live core probe in Shoreline Hideout passed all six core checks; the optional valuation scan
identified 17 backpack items, verified visible slot references and read stack counts, including a
36-stack of Scrolls of Wisdom. Stash valuation shares the existing bounded background panel scan.

## Community fork comparison

The inspected download points to `chickyd3v/POE2Radar`. Its main-chain layout precedes 1.0,
including GameState's `+08` vector and the November area maps at `+718` / `+728`. Steam 1.0
puts these at `+10` and `+750` / `+760`, respectively.

| Fork change | Launch candidate |
| --- | --- |
| Cached signature slots while waiting for a loaded area | Adopted in the launch watcher. It scans once per attached client and polls the chain. |
| Vitals on the render reader | Adopted. The render loop now uses its own reader and cache while the world loop reads independently. |
| Map size and visibility diagnostics | Adapted into `--map-probe` and the Tab toggle capture. Use the samples to verify the fork's corner widget and ultrawide layout behavior in 1.0. |
| Terrain height, corner minimap rendering, sleeping POIs | Useful follow-up candidates after a live baseline. Height sampling and sleeping entities each add an independent read path. |
| Atlas badge content and completion | Useful targeted probes after reaching the Atlas. The prior-season node fields and badge tree need live confirmation. |
