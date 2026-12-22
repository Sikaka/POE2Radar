# POE2Radar 繁中增強版

《流亡黯道 2》（Path of Exile 2）的外部地圖與雷達工具，以 [Sikaka/POE2Radar](https://github.com/Sikaka/POE2Radar) 為基礎，
由 [shanhq96](https://github.com/shanhq96/POE2Radar) 獨立維護和發布。

*An independently released edition of POE2Radar with a Traditional Chinese interface, rare-item pricing, stash
history and map statistics. The upstream documentation in English follows below.*

- **下載**：[本版本的 Releases](https://github.com/shanhq96/POE2Radar/releases)（只提供 Windows x64）
- **版本號**：從 v1.0.0 起獨立編號，與上游版本號無關。目前已合併上游 **v0.20.2**。
- **搭配使用**：稀有物品估價需要 [Exiled Exchange 2 繁中增強版](https://github.com/shanhq96/Exiled-Exchange-2)
  提供查價紀錄；其他功能可單獨使用。

> 這不是上游官方版本。使用本版本遇到問題時，請不要回報給上游作者。

## 與上游版本的區別

上游 v0.20.2 的功能都包含在內。以下是本版本增加或改變的部分：

| 功能 | 上游 POE2Radar | 繁中增強版 |
| --- | --- | --- |
| 介面語言 | 英文 | 英文、繁體中文，可在控制台切換；怪物、區域、地圖等名稱採用官方譯名 |
| 繁中客戶端 | 可對應物品名稱 | 另外支援輿圖、祭祀商店、倉庫與背包面板的中文標題 |
| 稀有與魔法裝備 | 依內建流派提示是否適合 | 依熱門流派評分（可線上更新），並從你用 EE2 查過的價格學習，顯示估價範圍與「值得留」 |
| 價格單位 | 崇高石，滿 1 神聖石改用神聖石 | 混沌石，滿 1 神聖石改用神聖石 |
| 價格來源 | poe.ninja | poe.ninja，並優先採用你在遊戲內通貨交易所看到的比例；成交量太低的價格會標「?」 |
| 高價值白底 | 無 | 物品等級 82 以上的高價值白底顯示價目表參考價 |
| 倉庫估值 | 估算目前開啟的倉庫頁與背包 | 另有「倉庫價值」分頁：加總所有開過的倉庫頁，記錄價值曲線，並分析變化來自數量還是價格 |
| 地圖統計 | 無 | 記錄每張地圖的加成、物品稀有度、擊殺與掉落，分析哪些加成和收益有關 |
| 祭祀獎勵 | 顯示價格 | 另外醒目標示高價獎勵，並避免標籤蓋住遊戲文字 |
| 自動藥劑 | 門檻最高 100% | 門檻可超過 100%（用於溢出的生命與魔力），在藏身處自動暫停 |
| 設定位置 | 程式旁的 `config` 資料夾 | `%APPDATA%\POE2Radar\config`，更新版本後設定不會遺失 |

稀有物品的估價是參考值。由相似物品推算的價格誤差可能很大，貴重物品請實際查價。

## 安裝與更新

1. 從 [Releases](https://github.com/shanhq96/POE2Radar/releases) 下載 `POE2Radar-vX.Y.Z-win-x64.zip` 並解壓縮。
2. 開啟遊戲，再以**系統管理員身分**執行 `POE2Radar.Overlay.exe`。
3. 按 **F12** 或開啟 `http://localhost:7777` 進入控制台。語言在「Settings → Radar Display → Language」切換。

更新時解壓縮新版本即可，設定會自動沿用。從上游版本改用本版本時，把新程式放在舊的 `config` 資料夾旁，第一次執行會自動複製設定。

---

# Upstream documentation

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
  Read endpoints: `GET /state`, `/entities`, `/landmarks`, `/api/icons`.

## Download (no build required)

This edition: grab the latest **`POE2Radar-vX.Y.Z-win-x64.zip`** from the
[Releases page](https://github.com/shanhq96/POE2Radar/releases), unzip, and run `POE2Radar.Overlay.exe`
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

Community contributions include davidgao93's [Expedition planner](https://github.com/Sikaka/POE2Radar/pull/27),
[Atlas performance, shrine, Expedition and stash valuation improvements](https://github.com/Sikaka/POE2Radar/pull/30),
Sunkyoku's [radar target catalog](https://github.com/Sikaka/POE2Radar/pull/15),
[mod rule builder](https://github.com/Sikaka/POE2Radar/pull/16) and [item highlights](https://github.com/Sikaka/POE2Radar/pull/17),
and xmrea / shanhq96's [Abyss, pricing and rare gear improvements](https://github.com/Sikaka/POE2Radar/pull/25).

## License

MIT — see [LICENSE](LICENSE).
