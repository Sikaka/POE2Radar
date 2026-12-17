# PoE2 1.0 launch recovery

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
| Expedition | Verified live in a level 80 Sacred Reservoir encounter across 3 monoliths (`N=4/5/6`). `Expedition2Runes.dat` row stride moved from `68` to `7C` (`span = 1078` across 34 rows); `ReadMonolith` now uses `7C` and self-heals from the table span if a future patch shifts row width. Decoded anchors (`Moon=18 @ hole 1`, `Power=32 @ hole 5`, `Adaptive=7 @ hole 1`) matched row strings and `expedition2_recipes.json`. Device `N=6 Power @ hole 5` predicted `1x Sovereign Alloy` and `1x Void Flux`, matching `--runeforge`'s 2 live visible rows 1-to-1; poe.ninja prices (`Verisium`, `Expedition`, `Runes`) resolved cleanly. Monolith and Runeforge pricing re-enabled by default. |

### Castle identification

Match the internal prefix `Conquerors_Castle_` on a loaded node. Verified live on the
Conquerors Atlas on December 17 (`--atlas-live`, `--atlas-graph`, `--atlas-gates`, `/api/atlas`):
676/676 live nodes resolved, 956 connection edges (100% endpoint match), and 6 loaded
`Conquerors_Castle_*` nodes (`Rathmire Castle` at `(34, -4)`, `Lazarin Castle` at `(37, -19)`,
`Morukoa Castle` at `(22, -26)`, completed `The Last Bastion` at `(18, -6)`, and fogged
`Frozen Lake` at `(48, -28)` / `The Sanguar Sanctuary` at `(52, -26)`), plus one
`MapUberBoss_JadeCitadel` (`The Jade Isles`) at `(0, -26)`. All 6 uncompleted tracked targets
routed cleanly from the 67 accessible frontier nodes (hops `1, 2, 2, 3, 5, 6`), and on-screen
rings, routes, and off-screen arrows aligned visually.
Keep the Castle filter available at count zero. Ordinary `MapStronghold` (8), `MapFortress` (6),
`ChayulaLeague_Tower` / Hive Fortress (2), `Conquerors_FaridunGates_Endgame` / Impenetrable
Fortress (1), and `Conquerors_Endgame_Recruit` / Recruitment Outpost (88) all stayed out of
`Castle`.

| Code suffix | In-game area name |
| --- | --- |
| Ezomyte, Maraketh, Karui | Rathmire Castle, Lazarin Castle, Morukoa Castle |
| EzomytePvP, MarakethPvP, KaruiPvP | Ezomyte Castle, Maraketh Castle, Karui Castle |
| Unclaimed | The Last Bastion |
| Vampire, Vampire_Arena | Frozen Lake, The Sanguar Sanctuary |

Run `dotnet run --project tests/MarketAndAtlas -c Release` for offline checks.
For prices, compare `--exchange-read` against Market Ratio with populated reverse orders.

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
