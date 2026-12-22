# PoE2 1.0 external tool review

Reviewed December 20, 2026. The focus is campaign navigation, terrain reads, reliability and useful overlay features. All third-party executables were examined offline.

## Campaign coverage

The most substantial new data came from `poe2-helper`. Its release executable contains the complete `important_tgt_files.txt` catalog from the source checkout, byte for byte after newline normalization. The GameHelper fork's released catalog is also identical to its source catalog.

| Act | Previous POE2Radar tile entries | Rust helper catalog entries | POE2Radar after import |
| --- | ---: | ---: | ---: |
| 1 | 57 | 63 | 61 |
| 2 | 51 | 57 | 55 |
| 3 | 50 | 58 | 53 |
| 4 | 48 | 52 | 49 |
| 5 | 0 | 68 | 68 |
| 6 | 0 | 25 | 25 |

The Rust catalog counts include entity and minimap-icon rules. POE2Radar's tile entry counts include tile variants, whose suffixes are stripped by our existing matcher. They do not count community room rules or live entities.

- Imported all 93 Act 5–6 tile paths, covering 17 Act 5 areas and seven Act 6 areas. Existing room geometry remains available as a complementary source.
- Added 12 default tile entries across Acts 1–4 for distinctive features, including Knight's Grave, Rite of Blood, the Werewolf Arena, Mangling Grounds, Corpse Pit, Entombed Acolyte, Ritual of the Lost and Ichor of Isolation.
- Added seven live objectives with 13 area-scoped entity-path rules. The Torture Chamber wall is an optional community rule with an expected count of one because its tile path may be reused.
- Corrected an inconsistent Keth stair label to The Lost City, as already indicated by our community catalog, and expanded the Jiquani's Sanctum corruption altar label with the Rust catalog's encounter name.
- Added the internal codes, names, levels, waypoint and town flags of 26 Act 5–6 areas, including The Hideaway and All That Remains, using the measured 1.0 area-code list and the game-data area tables. The existing friendly-name lookup now recognizes the new destinations as transitions. Return tiles are recognized when their label names a known area.
- Named boss tiles and overlapping room markers now merge when they describe the same boss, including room labels with a `Boss - ` prefix and tile labels with reward or phase annotations.

Sources: [Rust catalog, pinned checkout](https://github.com/mooltik/poe2-helper/blob/4f4f4ebbaac82b4d23857d24f7881e3d0c44e060/assets/important_tgt_files.txt), [measured 1.0 area codes](https://github.com/S-Borkowski/ExilePact2/blob/main/docs/quest-tracker/quest-tracker-research.md), [Act 5 game-data table](https://poe2db.tw/Act_5), [Act 6 game-data table](https://poe2db.tw/Act_6), [Act 6 reward guide](https://pathofexile.gg/path-of-exile-2-act-6-walkthrough/).

### Coverage gaps

- The Act 5 side areas Garrisoned Estate, Twilight Watchtower, Enslavement Quarry and Heretical Temple have no confirmed tile catalog here. Recover their internal area IDs and terrain paths from the installed game data or instance captures.
- The Rust helper has two minimap-name-only rules for Parasite's Lair (Drowned City) and Bloated Whale Carcass (Whakapanu Island). The existing POE2Radar entity catalog requires metadata paths. A validated minimap icon-name reader would unlock those and other new campaign objectives.
- The Rust and GameHelper catalogs point to reusable jungle wall pieces for armour-vendor and Mighty Silverfist landmarks. Existing community room and entity rules provide better context. Confirm the original tile anchors in live zones before adding these wall pieces to the default catalog.
- Variant suffixes such as `:10-y:14` identify the intended cell of a larger terrain feature. POE2Radar currently normalizes them away and snaps feature clusters to walkable terrain. Imported labels remain feature-level markers until anchor-aware reads are validated.
- The current client was at an inactive game state during the review. The catalog has been verified against the release assets and offline regression checks. Marker positions, alternate layouts, objective completion and reachability in the later acts still require in-game captures.

## Source and release comparison

### mooltik/poe2-helper

Source commit `4f4f4ebbaac82b4d23857d24f7881e3d0c44e060`, release `v0.2.2`, Windows executable SHA-256 `8CF6587E30D431A9158E4AACBCA78786454D179416900BE5FEB7D7AC39D71627`.

- Rust native executable, with source available and an MIT license. The published binary contains the full expanded campaign catalog at file offset `0x390694` (decimal 3737236). ILSpy cannot recover IL from this native executable.
- `src/game/terrain.rs` reads the contiguous tile vector in one bulk call, validates its length against both tile dimensions, and reads rotation-adjusted tile-cell coordinates. It also caches subtile height data.
- `src/plugins/radar.rs` resolves exact terrain anchors, entity-path aliases and minimap-icon names, combines near and distant entities, and deduplicates an objective's alternative entity identities. It also contains the generic campaign runestone terrain rule.
- `src/plugins/alerts.rs` provides a potentially useful debuff timer HUD with audio alerts, a resource HUD, and nearby rare/unique threat direction indicators. The timer merging logic prefers finite durations and avoids repeating sounds until a condition changes.
- Client detection and background A* cursor advancement already have equivalents in our codebase.

[Source and license](https://github.com/mooltik/poe2-helper/tree/4f4f4ebbaac82b4d23857d24f7881e3d0c44e060) · [Release](https://github.com/mooltik/poe2-helper/releases/tag/v0.2.2).

### gahehe/GameHelper2Fork

Source commit `2935129e15956ff7938d4eca233f83cf504bb0c8`, release `1.0-v1.0.5`, release ZIP SHA-256 `F8C59EDD44C485020CF83D651F794442BF1E27F48A44247CE67E7E62A1F040E6`.

- The managed `GameHelper.dll`, `GameOffsets.dll` and `Radar.dll` were extracted from the release ZIP. ILSpy 9.1 recovered the actual `AreaInstance` and `Radar` method bodies. The published `GetTgtFileData` loads the tile vector in bulk, adjusts coordinates for rotation and builds TGT-location dictionaries with thread-local batches. The released offset assembly also contains the tile structure.
- The shipped `important_tgt_files.txt` contains 272 entries but zero Act 5–6 entries. Its world-area names still contain the legacy interludes and lack the new campaign codes.
- Its `MinimapIcon` reader follows component `+0x20` to a data row and then the first pointer to a UTF-16 name. This is a concrete candidate for POE2Radar's missing icon-name mapping and needs independent 1.0 validation.
- Terrain height reconstruction, runestone socket-count labels, per-method timing and read-failure diagnostics are other relevant features. The `MonsterCategories.tsv` data and entity categorization can help recognize important objectives from metadata when terrain markers are absent.
- The latest fork commit explicitly ports POE2Radar v0.20.2's own rune stride, Atlas connection-vector, Targetable and Animated offset fixes. These are circular evidence for our existing offsets. The commit also describes its changes as unverified in game.

[Pinned source](https://github.com/gahehe/GameHelper2Fork/tree/2935129e15956ff7938d4eca233f83cf504bb0c8) · [Released build](https://github.com/gahehe/GameHelper2Fork/releases/tag/1.0-v1.0.5).

### captainkopeikin35-ui/PoE2-Agent

Source commit `07c9ddf2a2f527e8b8eec4c840307dad8af3f347`, release `v1.1.3`, `POAG.exe` SHA-256 `2A4F6A9B961339795B5E6EA127A73DB1318FDA811D40F80DBB715725311B2FAE`.

- The public repository contains a README. The release is a native x64 PE with NativeAOT runtime and Avalonia metadata. It has no CLR metadata header or ILSpy-recoverable managed assembly.
- Readable metadata includes `ReadAreaId`, `ReadAreaName`, `ReadTerrain`, `RefreshTerrain`, `BlockCells`, `OpenDoorCells`, `ClearanceAt` and `TerrainChanged`. They suggest dynamic walkability updates and local obstacle handling. The executable also contains references to LibGGPK3 and LibBundle3, which suggests it may use the installed game's asset data.
- No plaintext `Metadata/Terrain` paths or Act 5–6 catalog were recovered in ASCII or UTF-16. The internal method implementations and stated features have not been independently verified. Further native disassembly would be needed to establish their algorithms.
- The useful feature ideas for our overlay are a map/session timer, encounter and currency counters, and refreshing the manual route when doors or dynamic obstacles change walkability.

[Repository](https://github.com/captainkopeikin35-ui/PoE2-Agent) · [Release](https://github.com/captainkopeikin35-ui/PoE2-Agent/releases/tag/v1.1.3).

## Follow-up priorities

| Priority | Change | Evidence and acceptance criteria |
| --- | --- | --- |
| 1 | Bulk tile reads and exact feature anchors | Both source projects batch the vector and retain tile coordinates. POE2Radar currently reads a TGT pointer per tile separately in `ScanLandmarks` and `ScanTilePaths`. Share a bounded vector snapshot between both consumers, validate `tilesX × tilesY × stride` and reject partial results. Confirm anchor fields at `+0x34` and `+0x35` and rotation at `+0x36`. Preserve clustering and snap-to-walkable fallback for legacy data. Compare marker positions, zone-entry latency and read counts before and after. |
| 2 | Repeatable campaign catalog generation | Extract `WorldAreas.datc64`, campaign objective/icon tables, room and terrain definitions from the installed game bundles using a versioned data extraction pass. Record source patch, area code, label, anchor, evidence and expected count. Use instance captures for layouts and objective completion. This will make the catalog maintainable for upcoming patches. |
| 3 | Icon names and objective reconciliation | Validate the MinimapIcon name pointer chain, expose the string alongside our existing completion flag, support area-scoped icon aliases, and coalesce nearby alternate entity paths for a shared objective. Measure false positives and completion behavior in Acts 1–6. |
| 4 | Terrain revision and dynamic routes | Refresh walkability when the area becomes stable or relevant terrain changes, invalidate affected routes and retain the current background routing worker. Confirm that doors, crossings and changing obstacles recover without route flicker. |
| 5 | Campaign and encounter HUD | Add optional player debuff countdowns and audio cues, runestone counts and session/encounter statistics. Reuse existing pricing, vitals and threat data where available. Reset counters on instance change and ensure one-shot alerts do not replay every tick. |
| 6 | Read diagnostics and patch recovery | Break existing world/render aggregate timing and `MemoryReader` counters down by feature. Record failed reads, stale snapshot age, attach state, area-transition retries and current game build. Keep captures bounded and use the research probes to confirm any newly inferred offsets. |

For example, with 10,000 tiles and a 56-byte structure, bulk-reading in aligned chunks around 64 KiB could reduce the initial tile-pointer reads from 10,000 individual calls to roughly nine calls, plus the existing distinct metadata reads. This is a theoretical syscall count, with actual latency and behavior still to be measured.

## Verification

The Release solution build succeeded with zero warnings and errors. The `MarketAndAtlas` regression harness passed after the imports, including area-scoped tile/metadata matching, Act 5–6 area resolution, return-path classification and tile/room boss deduplication. The running overlay and game session were left as they were. No third-party executable was launched.

Imported campaign catalog data is credited to mooltik under the MIT license in the repository's `LICENSE`.
