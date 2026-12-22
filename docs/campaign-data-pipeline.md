# Local campaign data and terrain anchors

The campaign catalog is generated from the installed Steam client (build `27491293`, December 20, 2026). The overlay loads the embedded `CampaignPoiData.json` alongside the community catalogs and uses the extracted campaign area metadata in priority to older area records.

## Coverage from the installed game

| Source | Records |
| --- | ---: |
| WorldAreas | 558 |
| MapPins | 803 |
| MinimapIcons | 1,244 |
| Topologies | 1,468 |
| ExtraTerrainFeatures | 55 |
| Campaign area definitions embedded | 282 |
| Act 5–6 objective definitions | 80 |
| Act 5–6 exact object metadata paths | 73 |
| Act 5–6 room path associations | 110 |
| Additional local tile placements | 4 |

The latter groups are derived from the actual later-act terrain objects (`.ot` files), room files (`.arm`), tile decorations (`.tmd`), named minimap icons and monster data. They include named objectives that the earlier third-party tile catalog lacked, such as Madam's Quarters, Bedchamber, Gemcutting Device, Flaunted Wealth and the Noble Terraces toll bells. The four former unknown Act 5 side-zone names now have their actual internal IDs, including `Conquerors_EstateSiege`, `Conquerors_Docks`, `Conquerors_QuarryCamp` and `Conquerors_Temples`. The three Twilight Watchtower variants have their own topology associations.

The map-pin metadata describes entities on the world map, so it serves as a cross-reference for the campaign objectives. The live map matcher uses the extracted minimap-icon IDs and the exact entity metadata paths from the object definitions.

The same local extraction exports `SanctumRooms` (204 IDs), `SanctumPersistentEffects` (61 named effects with curse descriptions), and 134 genuine Sekhemas reward caches from `Chests`. The reward cache catalog includes the exact metadata IDs and in-game names of the chests inheriting `MarakethChestBase`; the 16 ordinary pots, urns and small breakable chests are excluded. Pass `--sekhemas-out src/POE2Radar.Core/Game/SekhemasData.json` to `build_campaign_catalog.py` to refresh the trial catalog. The installed bundle paths confirm `HourglassLethal`, `PortalPlatform`, `SanctumGenericLever`, `SanctumLogicDoor`, `FloorTransitionDoor`, `SanctumAirlockBlocker`, `KethDoor` and Maraketh chest metadata. The floor-widget and StateMachine layout candidates were informed by the [GameHelper2Fork SekhemaHelper](https://github.com/gahehe/GameHelper2Fork/tree/2935129e15956ff7938d4eca233f83cf504bb0c8/Plugins/SekhemaHelper). On December 22, live first-floor validation confirmed the floor pointer and connection vector, with the room/reward/affliction row pointers shifted to `0x508`, `0x518`, and `0x528`. A partially revealed floor with 26 rooms, 43 links and eight layers produced a complete seven-room route and 26 screen rectangles.

## Runtime behavior

- Terrain dimensions and the complete tile vector header are validated together. The vector is copied in bounded chunks, with one read per chunk of up to 1,170 tile records. A short read or changed vector/instance discards the snapshot. The landmark scanner and the dashboard tile picker share the same snapshot, so opening the tile picker does not trigger a second terrain scan.
- Local tile coordinates at offsets `0x34` and `0x35` are adjusted for rotation using `0x36`. When a documented coordinate occurs, the overlay locates the marker on that actual tile, then snaps to nearby walkable ground. Existing curated paths retain the feature-cluster fallback if their coordinate cannot be found in the layout. New explicitly anchored community and extracted tile rules require their coordinate.
- `/landmarks` exposes `exactAnchor` and the extracted objective ID when available. A room position uses its observed AreaGraph bounds and a walkable center. Live campaign objects use their own entity positions, and recognized objective IDs reconcile matching tile, room and live markers.
- Exact room associations from the installed game are active by default in the covered areas. The existing optional community room and entity rules remain available through their settings. The icon data row pointer is accepted for campaign labels only when its ID matches the extracted catalog; exact object metadata is the fallback.

## Regenerating after a game update

Use Node.js 22 or later and Python 3. Install the pinned bundle-reading dependency into a scratch directory. The extraction script reads the local installation and writes its intermediate tables outside the game directory. The external schema describes the DAT column layout and is cached in the extraction directory for repeatable runs.

```powershell
$dependencyDir = Join-Path $env:TEMP 'poe2radar-campaign-deps'
$extractionDir = Join-Path $env:TEMP 'poe2radar-campaign-extract'
$gameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Path of Exile 2'
npm install --prefix $dependencyDir --no-audit --no-fund pathofexile-dat@16.1.1
node tools/campaign/extract_campaign.mjs $gameDir $extractionDir $dependencyDir
$manifest = Join-Path (Split-Path (Split-Path $gameDir)) 'appmanifest_2694490.acf'
$build = [regex]::Match((Get-Content $manifest -Raw), '"buildid"\s+"(\d+)"').Groups[1].Value
python tools/campaign/build_campaign_catalog.py $extractionDir --build $build
dotnet build POE2Radar.slnx -c Release
dotnet run --project tests/MarketAndAtlas/MarketAndAtlas.csproj -c Release
```

For a different installer, provide its actual game directory and build identifier. The extractor expects the `Bundles2` storage used by the current PC client. No game file is modified. Review changes to the generated JSON before accepting a new build, especially missing or renamed areas, icons and rooms.

The extractor uses [pathofexile-dat](https://github.com/SnosMe/poe-dat-viewer/tree/master/lib) for bundle decoding and [poe-tool-dev/dat-schema](https://github.com/poe-tool-dev/dat-schema) for table column definitions. The output contains names, IDs, asset paths and terrain/room associations derived from the local install.

## Live verification

The Release solution and regression harness passed. The extractor was run a second time against the installation and regenerated byte-identical JSON (SHA-256 `8ee1336c557c8ad2c47b16d72c8e3c963b8b595d51d1ba1fd50663b887f0c4a3`).

- Fallen Estates and Estate of the High Templar were probed while the player progressed through the campaign. The latter resolved exact tile anchors for Siro and the map device, plus generated room objectives.
- Den of Pleasure resolved the three original curated tile anchors and a new room target for Madam's Quarters. The default landmark build measured 70.0 ms and 889 memory reads including tile-path metadata and room geometry. This is a live sample, with no comparable timing from the previous implementation.
- The restarted overlay published four landmarks in Den of Pleasure, including three exact anchors, and returned 44 distinct paths from the shared `/api/tiles` snapshot. The running process used the existing overlay settings.
- In The Undercroft, the final alias-aware probe published six default landmarks, five exact anchors and a single Prison marker. It also resolved live NPC and Conquerors minimap icon IDs through the validated row reader.
- The final candidate published seven landmarks in Cradle of the Nine, including four exact anchors, the Headmaster's Office, Library and Private Study. The dashboard returned 92 shared tile paths and the entity endpoint reported real `StoryGlyph`, `QuestObject`, `CheckpointNotActive` and `Entrance` icon IDs.

Act 6 data was extracted and exercised by the regression suite. Its terrain positions and completion transitions still need live samples as those instances are encountered. Generated room markers are kept at room-feature granularity until the live entity provides its precise position.
