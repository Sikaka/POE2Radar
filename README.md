# POE2Radar

An external, mostly read-only **map/radar overlay for Path of Exile 2**.

It attaches to the PoE2 client, reads game state directly out of process memory (no injection, no
hooks), and draws a terrain + entity overlay on top of the game's map — plus an optional auto-flask
quality-of-life feature.

> ⚠️ **Use at your own risk.** This reads another process's memory and can send keystrokes to the
> game. Automating input may violate Path of Exile's Terms of Service and could put your account at
> risk. This is a personal/educational tool — you are responsible for how you use it.

## Features

- **Map overlay** — when the in-game map is open, draws the walkable-terrain mask + entity dots,
  projected player-centered onto the game's map.
- **Entity radar** — alive enemies (red), NPCs, chests, area transitions, other players, and
  **POIs** (anything the game flags with a minimap icon) shown with a ring. Optional world-space
  **HP bars** over monsters. Enable **Distant entities** in Settings to experiment with the
  sleeping entity map for far monsters, chests and Abyss markers.
  **Remember Abyss markers** retains observed locations and completion for the current area.
- **Tile landmarks** — static features pulled from terrain tile data (boss arenas, area
  transitions, …), shown the moment you enter an area, with community-curated friendly names.
  Campaign coverage includes Acts 5–6 using data extracted from the installed game, with precise
  tile anchors, batched terrain reads and live minimap-icon matching.
  Optional **Room landmarks** uses AreaGraph room geometry for additional campaign targets.
  **Community landmarks** adds area-scoped tile aliases and live entity targets, with optional
  auto-selection on area entry. **Partial navigation routes** guide to the nearest reachable cell.
  Static markers snap to nearby walkable terrain, confirmed room targets take precedence over
  decorative alternatives, and objective markers update as their matching live entities are discovered or completed.
- **Atlas overlay** — highlights maps and content, including Deadly Map Boss, Citadels and
  Conquerors castles, usable Recruitment Outposts and the player hideout. Routes start from
  accessible maps. Castle and outpost matches use live area codes and state. Batched reads and
  bounded canvas scans reduce memory-read load during Atlas panning.
- **Currency Exchange** — shows stock and a whole-lot fill estimate in the game's
  **I Want / I Have** order. Empty reverse markets are supported.
- **Loot values** — prices dropped items from poe.ninja and draws the value on the drop / its loot
  tag, including revealing what **unidentified uniques** are. Unique variants use their base type
  when available; thin supply is flagged with `?`. Filter by category and value floor. Optional
  **Gear inspection** shows item level, socket count and explicit-mod count for hovered gear.
  The Item Value tab also offers optional vendor/stash highlights, local rare gear build-fit
  hints, and currency-relative colors. Traditional Chinese item names match English market entries.
  Optional **Stash & Inventory Value** shows per-stack estimated value, totals and top items for
  the visible open stash tab and backpack. Partial scans are indicated in the panel.
- **League reward values** — prices Ritual rewards, War Spoils and War Provisions by stack total,
  including Forgemarks and Bloodmarks through poe.ninja. Expedition monolith and Runeforge pricing
  uses the recovered 1.0 rune layout. The **Monolith Rewards** switch controls the feature;
  saved settings are respected. Unresolved anchors produce no recipe predictions.
- **Expedition planner** — enable the Expedition dashboard tab before placing explosives. Search for
  a route across runic markers, chests, remnants, Logbook caves/bosses and priced monoliths, using
  the detected explosive count and placement geometry. Select the remnant hazards your build must
  avoid. The overlay draws the resulting numbered suggestions and blast circles for manual placement.
  F5 calculates a route during an eligible encounter (configurable in the Expedition tab).
- **Battlefield advisor** — enable in Settings for experimental Conquerors placement suggestions
  based on troop traits and enemy resistances. The overlay displays suggested front/back lanes and
  siege reservation. Troop placement is performed manually in game.
- **Trial of the Sekhemas** — experimental floor-route suggestions based on the room graph, rewards,
  afflictions and observed honour. Choose Balanced, Preserve honour, Rewards or No-hit in Settings.
  Revealed room types are labelled directly on the trial map and recommended paths distinguish
  revealed rooms from the provisional route through unrevealed rooms. The radar labels crystals,
  levers, trial doors, portals and 134 confirmed reward caches, and draws a terrain route to a nearby
  crystal or lever when a complete route is available. Floor-map geometry and room data
  were verified in a live first-floor trial; later floors and resource counters still need validation.
- **Monster threat detection** — flags dangerous rare/magic monster mods and auras. Combine
  multiple mod terms with `+` (all required) and commas (any alternative). The Rules tab also has
  a visual AND/OR builder with searchable English names.
- **Navigation** — pick any landmark, POI, or entity as a destination and the overlay draws a
  smoothed A* route to it: on the in-game map when it's open, or as waypoints on the world ground
  when it's closed. Multi-select (each route its own color). Auto-nav patterns (e.g. the expedition
  encounter) re-acquire their target automatically in each new zone.
  Optional **Campaign Auto-Radar** selects routes to exits, bosses, waypoints, checkpoints,
  quest rewards and league mechanics by category. Configure it in the navigation widget or the
  dashboard. F7 pauses automatic route selection for the current instance; toggle Auto-Radar to resume.
- **Customizable icons & display rules** — per-rule icon shape/color/size/opacity, editable live in
  the dashboard; drop your own `*.svg` into the `icons/` folder next to the exe to add or override
  any icon. Normal and magic chest icons have optional individual styles.
- **Auto-flask** defaults to on for normal launches. It presses the life or mana flask key below the
  configured threshold while PoE2 is in the foreground and respects each flask's cooldown. **F8**
  toggles it and saves your choice. Launch with `--no-input` for a read-only session.
- **Web dashboard** (`http://localhost:7777`, or **F12** in-game) — a local control panel: a
  searchable list of every entity/landmark you can click to navigate to, plus settings tabs (radar
  display + icon styling, monster HP bars, atlas tracking, loot-value pricing/league, monster-mod
  rules, auto-flask tuning). Served same-origin only; setting/navigation writes are loopback-gated.
  Read endpoints: `GET /state`, `/entities`, `/landmarks`, `/api/icons`, `/api/i18n`.
- **Localization (`en` / `zh-CN` / `zh-TW`)** — English is the default display language; switch live
  between **English**, **简体中文** (Simplified Chinese, PoE2DB `cn` terminology), and **繁體中文**
  (Traditional Chinese) from the dashboard header or **Settings → Radar Display → Language** with no
  restart required (persisted in `config/radar_settings.json`). Chinese client item names (`zh-TW`
  and `zh-CN`) resolve to English market entries regardless of the selected display language.

## Download (no build required)

Grab the latest **`POE2Radar-vX.Y.Z-win-x64.zip`** from the
[Releases page](https://github.com/Sikaka/POE2Radar/releases), unzip, and run `POE2Radar.Overlay.exe`
**as Administrator** (reading another process's memory requires it) with PoE2 already running.
The build is self-contained — no .NET install needed.

Notes:
- Windows SmartScreen may warn about an unsigned exe (expected for a community tool) — "More info →
  Run anyway".
- Antivirus may flag it because it reads game memory and (optionally) sends keystrokes; that's
  inherent to what the tool does.

## Build from source

Requires the **.NET 10 SDK**, Windows x64.

```
dotnet build POE2Radar.slnx
# launch with PoE2 already running and you in a zone:
src\POE2Radar.Overlay\bin\Debug\net10.0-windows\POE2Radar.Overlay.exe
```

Reading another process generally requires running the overlay **as Administrator**.

To **exit**: right-click the **POE2Radar system-tray icon → Exit**, or press **F9** (or close the
console window).

Hotkeys: **F8** toggles auto-flask; **F9** quits; **F12** opens the web dashboard; **F6** routes to
the nearest landmark/POI and **F7** clears routes; **F10** (with the Atlas open) inspects the
hovered tile and sets a route start/end. All other settings live in the dashboard (no calibration
hotkeys, to avoid accidental presses).

## Architecture

Three projects:

- `src/POE2Radar.Core` — memory plumbing (`OpenProcess` + `ReadProcessMemory`), the PoE2 offset
  table (`Game/Poe2Offsets.cs`), and the live read layer (`Game/Poe2Live.cs`).
- `src/POE2Radar.Overlay` — the radar `.exe`: attaches, AOB-resolves the game roots, runs the tick
  loop, renders the Direct2D overlay, serves the API, and handles auto-flask input.
- `src/POE2Radar.Research` — dev-time offset discovery/validation tools (AOB scan, HP value-scan,
  entity/tile/UI probes, an area-change watcher). Never linked into the overlay binary.

## Offsets & patches

See the [patch notes](docs/poe2-1.0-recovery.md) for Steam build `27464856`, including live
Atlas, exchange and hover checks, plus the original launch recovery procedure.

PoE2 memory offsets drift with game patches. Validated offsets live in `Game/Poe2Offsets.cs`
(each marked `✓` when confirmed live). After a patch that breaks reads, use the `POE2Radar.Research`
probes to re-discover them. There is no live oracle for PoE2, so validation is value-scan / manual.

## Credits

Memory-layout research and the AOB approach draw heavily on the open-source **GameHelper2** project
(its `GameOffsets` were the starting reference for PoE2's struct shapes). GameHelper2 is not
redistributed here; only independently re-validated offset values are recorded in this repo.

The 1.0 campaign tile additions draw on [mooltik's poe2-helper](https://github.com/mooltik/poe2-helper)
(MIT). The [external-tool review](docs/external-tool-review-2026-12-20.md) records catalog sources,
release verification, coverage gaps and follow-up research.

The [local campaign data pipeline](docs/campaign-data-pipeline.md) documents extraction from the
installed game, exact terrain anchors, generated POIs and regeneration after a client patch.

Community contributions include davidgao93's [Expedition planner](https://github.com/Sikaka/POE2Radar/pull/27),
[Atlas performance, shrine, Expedition and stash valuation improvements](https://github.com/Sikaka/POE2Radar/pull/30),
Sunkyoku's [radar target catalog](https://github.com/Sikaka/POE2Radar/pull/15),
[mod rule builder](https://github.com/Sikaka/POE2Radar/pull/16) and [item highlights](https://github.com/Sikaka/POE2Radar/pull/17),
and xmrea / shanhq96's [Abyss, pricing and rare gear improvements](https://github.com/Sikaka/POE2Radar/pull/25).

## License

MIT — see [LICENSE](LICENSE).
