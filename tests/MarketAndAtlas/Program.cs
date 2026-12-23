using System.Globalization;
using POE2Radar.Core.Game;
using POE2Radar.Overlay;
using POE2Radar.Overlay.Pricing;
using POE2Radar.Overlay.Web;
using POE2Radar.Overlay.Navigation;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Localization;
using Entry = POE2Radar.Core.Game.Poe2CurrencyExchange.StockEntry;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
static void Check(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
}

// Steam 27464856, I Want Exalted / I Have Chaos. Unpriced remainder excluded.
var offers = ExchangeGuide.Ladder([
    new Entry(164, 1, 164), new Entry(324, 1, 2592), new Entry(163, 1, 652),
    new Entry(160, 1, 37920), new Entry(157, 1, 15700), new Entry(0, 0, 419371)
], false, 8);
Check(offers.Count == 5 && offers[1].CumStock == 2756, "Cumulative want stock");
Check(ExchangeGuide.Summary(offers, []) == "Best 324:1", "One-sided market");
Check(ExchangeGuide.Fill(offers, 1) == "Spend 1 → get 324", "Chaos to Exalted");
Check(ExchangeGuide.Fill(offers, 9) == "Spend 9 → get 2,756", "Depth across two tiers");
Check(ExchangeGuide.Fill(offers, 0) == "", "Blank quantity");
var expensive = ExchangeGuide.Ladder([new Entry(1, 487, 3)], false, 8);
Check(ExchangeGuide.Rate(expensive[0]) == "1:487", "Small rates retain exact units");
Check(ExchangeGuide.Fill(expensive, 1000) == "Spend 974 → get 2  ·  26 left", "Whole lots");
Check(ExchangeGuide.Fill(expensive, 486).StartsWith("No whole lot"), "Insufficient payment");
Check(ExchangeGuide.Fill(expensive, 2000) == "Spend 1,461 → get 3  ·  539 left", "Stock cap");
foreach (var suffix in new[] { "Ezomyte", "Maraketh", "Karui", "EzomytePvP", "MarakethPvP",
                              "KaruiPvP", "Vampire", "Vampire_Arena", "Unclaimed" })
    Check(Poe2Atlas.Classify("Conquerors_Castle_" + suffix) == "Castle", suffix);
foreach (var code in new[] { "MapStronghold", "MapFortress", "Conquerors_EstateSiege", "ChayulaLeague_Tower" })
    Check(Poe2Atlas.Classify(code) != "Castle", code);
Check(Poe2Atlas.Classify("MapUberBoss_JadeCitadel") == "Boss", "Jade Isles is an anomaly boss");
foreach (var metal in new[] { "Copper", "Iron", "Stone" })
    Check(Poe2Atlas.Classify("MapUberBoss_" + metal + "Citadel") == "Citadel", metal + " Citadel");
Check(Poe2Atlas.IsUsableRecruitmentOutpost(Poe2Atlas.RecruitmentOutpostCode, true, false), "Accessible outpost");
Check(!Poe2Atlas.IsUsableRecruitmentOutpost(Poe2Atlas.RecruitmentOutpostCode, false, false), "Locked outpost");
Check(!Poe2Atlas.IsUsableRecruitmentOutpost(Poe2Atlas.RecruitmentOutpostCode, true, true), "Consumed outpost");
Check(Poe2Atlas.Classify("PlayerAtlasHideout") == Poe2Atlas.PlayerHideoutKind, "Player hideout");
Check(Poe2Atlas.Classify("PlayerAtlasHideoutInert") == "Normal", "Inert hideout excluded");
var modResolver = MonsterModResolver.Shared;
var modEntries = modResolver.BuildCatalog(["MonsterManaSiphonAura1", "MonsterNewPatchMod2"]);
Check(modEntries.Any(m => m.Id == "MonsterManaSiphonAura1" && m.Label == "Mana Siphoner" && m.Seen),
    "Observed monster mod uses curated English label and original ID");
Check(modEntries.Any(m => m.Id == "MonsterNewPatchMod2" && m.Label == "New Patch Mod" && m.Seen),
    "Unknown live mod gets a readable fallback and retains its ID");
Check(modEntries.Any(m => m.Id == "MonsterDamageGainedAsFire1" && !m.Seen), "Unseen known monster mods are discoverable");
var monolith = RuneMonolithCatalog.Instance;
var power = monolith.Offers(32, 4, 6, false, 80);
Check(power.Count == 2 && power.Any(o => o.Name == "Sovereign Alloy") && power.Any(o => o.Name == "Void Flux"),
    "Power monolith, six holes, anchor at hole five");
Check(monolith.Offers(-1, 0, 6, false, 80).Count == 0, "Failed anchor must not predict unique offers");
Check(monolith.Offers(32, -1, 6, false, 80).Count == 0, "Invalid negative anchor position");
Check(monolith.Offers(32, 6, 6, false, 80).Count == 0, "Anchor outside hole count");
Check(monolith.Offers(-1, -1, 6, true, 80).Count > 0, "Actual unique monolith still predicts offers");
Check(monolith.TryFindRuneIndex("Power", out var powerIndex) && powerIndex == 32, "Rune name lookup");
var overCap = new VitalStruct { Max = 1952, Current = 2879, ReservedFraction = 0, ReservedFlat = 0 };
Check(overCap.LooksValidAtKnownOffset() && !overCap.LooksValid(), "Known vital offset tolerates transient over-cap life");
overCap.ReservedFraction = 10001;
Check(!overCap.LooksValidAtKnownOffset(), "Known vital offset rejects invalid reservation");

var undead = new Poe2Battlefield.TroopInfo("Ghoul", "Skulking Ghoul", "", [], ["Undead", "Melee"], []);
var knight = new Poe2Battlefield.TroopInfo("Knight", "Hedge Knight", "", ["EffectiveUndead"], ["Human", "Melee"], []);
var archer = new Poe2Battlefield.TroopInfo("Archer", "Archer", "", [], ["Ranged"], []);
var snapshot = new Poe2Battlefield.Snapshot(true, false, 100, 100,
    Enumerable.Range(1, 8).Select(i => new Poe2Battlefield.PlayerSlot(i, i == 8 ? 1 : 100,
        i == 1 ? knight : archer, 0, 0, 100, 100)).ToArray(),
    [new Poe2Battlefield.EnemySquad(0, true, 100, undead)]);
var plan = BattlefieldAdvisor.Solve(snapshot, false);
Check(plan.Cells.Count(c => c.Unit != null) == 8 && plan.Cells.Select(c => c.Unit!.SlotIndex).Distinct().Count() == 8,
    "All troops assigned to distinct slots");
Check(plan.Cells.Any(c => c.Lane == 0 && c.IsFront && c.Unit?.SlotIndex == 1), "Anti-undead knight counters enemy front");
var siegePlan = BattlefieldAdvisor.Solve(snapshot, true);
Check(siegePlan.Cells.Single(c => c.Code == "B3").IsSiege && siegePlan.Badges.Count(b => b.TargetCode == "BENCH") == 1,
    "Siege reserves B3 and benches one troop");
var rooms = RoomLandmarkCatalog.ForArea("G1_2");
Check(rooms.Any(r => r.Label.Contains("Beira") && RoomLandmarkCatalog.Matches(r, "Metadata/Terrain/Rooms/boss_hagwitch.arm")),
    "AreaGraph area-specific room targets loaded");
Check(!rooms.Any(r => RoomLandmarkCatalog.Matches(r, "Metadata/Terrain/Rooms/Overlays/boss_hagwitch.arm")),
    "Decorative overlay rooms excluded");
Check(RadarTargetCatalog.Shared.TryMatchTile("G1_2", "Metadata/Terrain/Woods/AreaTransitions/Clearfell_OldForest_Transition_01.tdt") == "The Grelwood",
    "Community tile catalog loads the area-specific exit");
Check(RadarTargetCatalog.Shared.TryMatchTile("G1_1", "Metadata/Terrain/Unrelated.tdt", "EncampmentFront") == "Clearfell Encampment" &&
    RadarTargetCatalog.Shared.TryMatchTile("G1_1", "Metadata/Terrain/EncampmentFront_prop.tdt") == null,
    "Short tile alias matches the validated detail name, not unrelated terrain paths");
var laterCampaign = CustomLandmarkData.Load().Where(p => p.Key.StartsWith("G5_") || p.Key.StartsWith("G6_")).ToArray();
Check(laterCampaign.Count(p => p.Key.StartsWith("G5_")) >= 17 && laterCampaign.Count(p => p.Key.StartsWith("G6_")) >= 7 &&
    laterCampaign.Sum(p => p.Value.Count) >= 93 && laterCampaign.All(p => ZoneGuide.Shared.Area(p.Key)?.Act == p.Key[1] - '0'),
    "New campaign terrain catalog covers all 24 documented Act 5 and 6 combat areas");
Check(CustomLandmarkData.TryMatch("G5_1", "Metadata/Terrain/Oriath/Harbour/Features/Boss_Arena_01.tdt") == "Odyg, the Watch Sergeant" &&
    CustomLandmarkData.TryMatch("G6_6_2", "Metadata/Terrain/Nightmare/Nexus/Feature/Nexus_BeastArena_01.tdtx:12-y:8") == "The Beast (Phase 2)" &&
    CustomLandmarkData.TryMatch("G5_2", "Metadata/Terrain/Oriath/Harbour/Features/Boss_Arena_01.tdt") == null,
    "New named landmarks resolve from normalized paths in the correct area");
Check(ZoneGuide.Shared.FriendlyName("G5_town") == "The Hideaway" && ZoneGuide.Shared.FriendlyName("G6_town") == "All That Remains" &&
    ZoneGuide.Shared.Area("G6_6_2") is { Act: 6, Level: 64 }, "1.0 area codes, towns and level metadata resolve");
Check(ZoneGuide.Shared.Area("Conquerors_Docks") is { Name: "Twilight Watchtower", Act: 5, Level: 60 } &&
    ZoneGuide.Shared.Area("Conquerors_QuarryCamp") is { Name: "Enslavement Quarry", Act: 5 }, "Installed game data supplies omitted mission area codes");
Check(CustomLandmarkData.AnchorsFor("G6_2", "Metadata/Terrain/Nightmare/KethFort/Features/Arena_01.tdt")
    .Any(a => a.Anchor == new TileAnchor(10, 14)), "Imported terrain coordinates are retained alongside normalized paths");
Check(CampaignPoiCatalog.MatchRoom("G5_10", "Metadata/Terrain/Gallows/Act5/5_10/Rooms/Unique/WineCellar_Landmark.arm")?.Label == "Wine Cellar" &&
    CampaignPoiCatalog.MatchEntity("G5_10", "Metadata/Terrain/Gallows/Act5/5_1/Objects/BossRoomMinimapIcon") == null,
    "Installed room and live object rules are area-scoped");
var bell = CampaignPoiCatalog.TileTargets("G5_15", "Metadata/Terrain/Oriath/Domes/Feature/Bell_Feature_03.tdt");
Check(bell.Count == 1 && bell[0].Anchor == new TileAnchor(1, 1) && bell[0].Objective.Label == "Felicitous Toll",
    "Direct TMD object placement provides a precise tile anchor");
Check(CampaignPoiCatalog.MatchTileObjective("G5_11", "Metadata/Terrain/Oriath/Dominus/Feature/MapDevice.tdt", "Map device chest")?.Id == "G5_11_MapDeviceActive",
    "Matching asset and icon IDs reconcile a curated tile with its generated room marker");
Check(CampaignPoiCatalog.MatchLabel("G5_12", "Prison")?.Id == "G5_12_PrisonerActive" &&
    CampaignPoiCatalog.MatchLabel("G5_2", "Cellar") == null && CampaignPoiCatalog.IsKnownIcon("Checkpoint"),
    "Local icon aliases reconcile unique objectives without confusing the three cellar instances");
Check(CampaignPoiCatalog.MatchEntity("G5_1", "Metadata/Terrain/Gallows/Act5/5_1/Objects/BossRoomMinimapIcon")?.Label == "Odyg, the Watch Sergeant" &&
    CampaignPoiCatalog.MatchEntity("G5_1", "other", "G5_1_BossInactive", completed: true)?.Kind == CampaignPoiCatalog.TargetKind.Boss,
    "Installed OT and minimap icon data resolve active and completed campaign bosses");
var tileHeader = new byte[TerrainTileTable.HeaderSize];
var tileCount = 40 * 40;
var tileBase = (nint)0x100000;
System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(tileHeader.AsSpan(), 40);
System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(tileHeader.AsSpan(8), 40);
System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(tileHeader.AsSpan(16), tileBase);
System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(tileHeader.AsSpan(24), tileBase + tileCount * Poe2.TileStructureSize);
System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(tileHeader.AsSpan(32), tileBase + tileCount * Poe2.TileStructureSize);
Check(TerrainTileTable.TryParse(tileHeader, out var tileTable), "Terrain table validates both dimensions and vector length");
var tileReads = 0;
int SimulatedTiles(nint address, Span<byte> bytes)
{
    tileReads++;
    for (var i = 0; i < bytes.Length; i += Poe2.TileStructureSize)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes[(i + Poe2.TileStructure.TgtFilePtr)..], 0x200000);
        bytes[i + Poe2.TileStructure.LocalTileX] = 7;
        bytes[i + Poe2.TileStructure.LocalTileY] = 4;
        bytes[i + Poe2.TileStructure.RotationSelector] = 1;
    }
    return bytes.Length;
}
Check(tileTable.TryReadCells(SimulatedTiles, out var batchedTiles) && batchedTiles.Length == tileCount && tileReads == 2 &&
    batchedTiles[^1].Anchor == new TileAnchor(4, 7), "1600 terrain cells use two bounded reads and rotated coordinates");
Check(!tileTable.TryReadCells((_, bytes) => bytes.Length - 1, out var incompleteTiles) && incompleteTiles.Length == 0,
    "Partial terrain reads never publish an incomplete tile snapshot");
Check(CustomLandmarkData.TryMatch("G2_4_1", "Metadata/Terrain/Desert/BuriedCity/Features/Keth_Stairs_RuinEntrance.tdt") == "The Lost City" &&
    CustomLandmarkData.TryMatch("G4_5_2", "Metadata/Terrain/Islands/Tiles/Prison/Features/LowerPrison/VampireCavern_01.tdt") == "Ichor of Isolation",
    "Earlier campaign landmark corrections and additions resolve");
Check(RadarTargetCatalog.Shared.TryMatchEntity("G4_2_1", "Metadata/Terrain/Gallows/Act4/4_2_1/Objects/BathysphereMinimapIcon") == "Marooned Bathysphere" &&
    RadarTargetCatalog.Shared.TryMatchEntity("G4_3_1", "Metadata/Terrain/Gallows/Act4/4_2_1/Objects/BathysphereMinimapIcon") == null,
    "New live objective labels are scoped to their campaign area");
var routeGrid = new byte[12 * 12];
Array.Fill(routeGrid, (byte)1);
for (var y = 0; y < 12; y++) routeGrid[y * 12 + 5] = 0;
var routeTerrain = new Poe2Live.TerrainData(routeGrid, 12, 12);
var planner = new POE2Radar.Core.Pathfinding.PathPlanner();
Check(planner.Plan(routeTerrain, (1, 6), (10, 6)).Count == 0, "Full routes retain their existing unreachable behavior");
var partialRoute = planner.Plan(routeTerrain, (1, 6), (10, 6), allowPartialFallback: true);
Check(partialRoute.Count >= 2 && partialRoute[^1].x == 4 && partialRoute[^1].y == 6,
    "Optional partial route stops at the closest walkable point without crossing a wall");

// Campaign landmark snapping and room/tile precedence from PR #15.
var snapCells = new byte[46 * 46];
snapCells[12 * 46 + 24] = 1;
var snapTerrain = new Poe2Live.TerrainData(snapCells, 46, 46);
var snapped = LandmarkSnapper.ComputeClusterCenter([(0, 0)], 23, snapTerrain);
Check(snapped == new System.Numerics.Vector2(24, 12), "Blocked landmark snaps to nearest walkable cell");
var weightedCells = new byte[46 * 46];
weightedCells[12 * 46 + 35] = 1;
Check(LandmarkSnapper.ComputeClusterCenter([(0, 0), (1, 0)], 23, new(weightedCells, 46, 46)) ==
    new System.Numerics.Vector2(35, 12), "Walkable cluster tile is preferred over decorative blocked cells");
var stableMarker = new Poe2Live.Landmark("Exit", "exit.tdt", new(24, 12), 1, "Exit", StableCenter: new(0, 0));
Check(stableMarker.Key == "exit.tdt@0,0", "Snapping keeps the original terrain cluster identity");
var troubled = RadarTargetCatalog.Shared.TryMatchRoomDetails("G3_3", "Metadata/Terrain/Jungle/Rooms/landmark_01.arm");
var troubledFallback = RadarTargetCatalog.Shared.TryMatchTileRule("G3_3", "Metadata/Terrain/Jungle/JungleExterior/RuinedThinwall/JungleDepths_Cv_FootwallEnd_01.tdt");
Check(troubled is not null && troubledFallback is not null && troubled.EntryIndex == troubledFallback.EntryIndex && troubledFallback.IsAlternative,
    "Troubled Camp room and decorative fallback share one target entry");
var campRoom = new Poe2Live.Landmark("camp", "camp.arm", new(20, 20), 4, "Troubled Camp", true, troubled!.EntryIndex);
var campTile = new Poe2Live.Landmark("wall", "wall.tdt", new(24, 20), 1, "Troubled Camp", true, troubled.EntryIndex, true);
var otherTile = new Poe2Live.Landmark("exit", "exit.tdt", new(21, 20), 1, "Exit");
var explicitTile = campTile with { Path = "user-wall.tdt", CuratedName = "My Camp Marker", UserDefined = true };
var roomCandidates = new List<RoomLandmarkMerger.Candidate> { new(campRoom, 0, 0, 45, 45, "camp", 1) };
var mergedRooms = RoomLandmarkMerger.Merge([campTile, otherTile, explicitTile], roomCandidates);
Check(!mergedRooms.Contains(campTile) && mergedRooms.Contains(campRoom) && mergedRooms.Contains(otherTile) && mergedRooms.Contains(explicitTile),
    "Primary room suppresses its alternate wall only, preserving exits and user markers");
var exactUserTile = explicitTile with { CuratedName = "Troubled Camp" };
Check(RoomLandmarkMerger.Merge([campTile, exactUserTile], roomCandidates).SequenceEqual([exactUserTile]),
    "An explicit same-objective user marker takes precedence within the room");
Check(RoomLandmarkMerger.Merge([campTile], [roomCandidates[0] with { Marker = campRoom with { CatalogAlternative = true } }, roomCandidates[0]])
    .SequenceEqual([campRoom]), "Duplicate room bounds retain the primary catalog match");
Check(RoomLandmarkMerger.Merge([campTile], [roomCandidates[0], roomCandidates[0] with { Marker = campRoom with { Path = "second.arm" }, Left = 70, Right = 90 }])
    .SequenceEqual([campTile]), "Excessive room matches leave the valid tile fallback available");
var genericBoss = new RoomLandmarkMerger.Candidate(new("boss", "boss.arm", new(12, 12), 4, "Boss Room"), 0, 0, 23, 23, "boss", 0);
Check(RoomLandmarkMerger.Merge([], [genericBoss, genericBoss with { Marker = genericBoss.Marker with { Path = "boss2.arm" }, Left = 70, Right = 93 }]).Count == 0,
    "Ambiguous generic boss room markers are suppressed");
var orianaTile = new Poe2Live.Landmark("Oriana", "CountessTempleArena_03.tdt", new(12, 12), 1,
    "Oriana, the Fractured (+2 Weapon Set Passive Skill Points)");
var orianaRoom = genericBoss with { Marker = genericBoss.Marker with { CuratedName = "Boss - Oriana, the Fractured" } };
Check(RoomLandmarkMerger.Merge([orianaTile], [orianaRoom]).SequenceEqual([orianaTile]) &&
    RoomLandmarkMerger.Merge([orianaTile], [genericBoss with { Marker = genericBoss.Marker with { CuratedName = "Boss Arena" } }]).SequenceEqual([orianaTile]),
    "Curated boss names and reward annotations prevent duplicate boss room markers");
Check(RadarTargetCatalog.Shared.TryMatchRoom("G2_8", "Metadata/Terrain/Rooms/Overlays/overlay_superman.arm") == null,
    "Speculative overlay rooms never become automatic targets");

// Category selection, deterministic live marker replacement, completion and manual overrides.
var exitsOnly = new AutoRadarSettings { Enabled = true, Transitions = true, Bosses = false, Waypoints = false,
    Checkpoints = false, Rewards = false, Mechanics = false };
var waypointTile = new NavTarget("t:wp", "Waypoint", new(10, 10), "Metadata/Terrain/Waypoint.tdt", false);
var waypointLive = new NavTarget("e:20", "Waypoint", new(12, 10), "Metadata/MiscellaneousObjects/Waypoint", true);
var exitTile = new NavTarget("t:exit", "Buried Shrines", new(80, 80), "Metadata/Terrain/AreaTransitions/exit.tdt", false);
var waygate = new NavTarget("t:waygate", "WaygateDevice", new(10, 20), "Metadata/Terrain/WaygateDevice.tdt", false, AutoPath: true);
var shrine = new NavTarget("e:40", "Shrine", new(80, 82), "Metadata/MiscellaneousObjects/Shrine", true);
var reward = new NavTarget("t:reward", "Fallen Dekhara (+2 Passive Skill Points)", new(50, 50), "dekhara.arm", false, IsCommunity: true);
var rewardLive = new NavTarget("e:51", reward.Name, new(51, 50), "Metadata/Chests/SpireCorpseChest", true, IsChest: true, IsCommunity: true);
Check(AutoRadarMatcher.ShouldAutoSelect(exitTile, exitsOnly) && !AutoRadarMatcher.ShouldAutoSelect(waygate, exitsOnly) &&
    !AutoRadarMatcher.ShouldAutoSelect(shrine, exitsOnly) && !AutoRadarMatcher.ShouldAutoSelect(reward, exitsOnly),
    "Exits-only mode ignores waygates, shrines, and quest rewards even with legacy auto-path flags");
Check(AutoRadarMatcher.ShouldAutoSelect(reward, exitsOnly with { Transitions = false, Rewards = true }), "Campaign rewards are independently selectable");
Check(AutoRadarMatcher.ShouldAutoSelect(new NavTarget("t:dream", "Asala's Dream", new(10, 20), "Transition_FromTrailOfWorship_01.tdt", false), exitsOnly) &&
    AutoRadarMatcher.ShouldAutoSelect(new NavTarget("t:return", "Return to Corrupted Expanse", new(10, 20), "MeatChamber_01.tdt", false), exitsOnly),
    "Act 6 dream destinations and return tiles are selectable as area transitions");
Check(!AutoRadarMatcher.ShouldAutoSelect(shrine with { AutoEligible = false }, exitsOnly with { Mechanics = true }), "Other feature gates remain authoritative");
var nav = new CampaignNavigationState();
var selection = new List<string>();
var wps = exitsOnly with { Transitions = false, Waypoints = true };
var active = nav.CleanTargets([waypointTile], [], true);
nav.Sync(selection, active, wps, default, 8, _ => false);
Check(selection.SequenceEqual([waypointTile.Id]), "Auto-radar selects the preloaded waypoint");
active = nav.CleanTargets([waypointTile, waypointLive], [], true);
nav.Reconcile(selection, active, new HashSet<uint>(), true);
nav.Sync(selection, active, wps, default, 8, _ => false);
Check(selection.SequenceEqual([waypointLive.Id]) && active.All(t => t.Id != waypointTile.Id), "Live waypoint replaces tile marker and route");
active = nav.CleanTargets([waypointTile], [], true);
nav.Reconcile(selection, active, new HashSet<uint>(), true);
Check(selection.SequenceEqual([waypointTile.Id]), "Out-of-range waypoint falls back to the static route");
selection.Clear(); nav.Dismiss(waypointTile.Id);
active = nav.CleanTargets([waypointTile, waypointLive], [], true);
nav.Sync(selection, active, wps, default, 8, _ => false);
Check(selection.Count == 0, "A manually dismissed waypoint remains dismissed when the live entity appears");
selection.Add(exitTile.Id); nav.MarkManual(exitTile.Id);
nav.Sync(selection, [waypointLive, exitTile], wps with { Enabled = false }, default, 8, _ => false);
Check(selection.SequenceEqual([exitTile.Id]), "Turning category auto-radar off preserves manual routes");
selection.Clear(); nav.ClearAutomatic(); nav.Sync(selection, [waypointLive], wps with { Enabled = false }, default, 8, _ => false);
nav.Sync(selection, [waypointLive], wps, default, 8, _ => false);
Check(selection.SequenceEqual([waypointLive.Id]), "Re-enabling auto-radar resumes after clearing routes");
var completionNav = new CampaignNavigationState();
var completedChest = new NavTarget("e:999", "Ordinary Chest", exitTile.Grid, "Metadata/Chests/Normal", true, IsChest: true);
Check(completionNav.CleanTargets([exitTile, reward], [completedChest], true).Count == 2,
    "Unrelated opened chest near an exit cannot retire the exit");
Check(completionNav.CleanTargets([reward, exitTile], [rewardLive], true).SequenceEqual([exitTile]), "Opened quest chest retires its matching static objective");
Check(completionNav.CleanTargets([exitTile, reward], [], true).SequenceEqual([exitTile]), "Completed marker stays retired when the entity leaves range");
var statueA = new NavTarget("e:2", "Zicoatl", new(10, 10), "boss", true, IsUniqueBoss: true);
var statueB = statueA with { Id = "e:100", Grid = new(40, 40) };
Check(AutoRadarMatcher.BossDuplicates([statueB, statueA]).GetValueOrDefault(statueB.Id) == statueA.Id, "Multi-statue bosses retain the lowest stable entity ID");

var overrideFile = Path.GetTempFileName();
try
{
    File.WriteAllText(overrideFile, "{}");
    var store = new LandmarkStore(overrideFile);
    store.Set("*", "*exit*", "Global exit");
    store.Set("G3_*", "*exit*", "Act 3 exit");
    store.Set("G3_3", "Metadata/Terrain/exit.tdtx:1-y:2", null);
    var suppression = store.LookupOverride("G3_3", "Metadata/Terrain/exit.tdt");
    Check(suppression.Found && suppression.Label == null, "Exact normalized suppression overrides wildcard labels");
    Check(store.LookupOverride("G3_4", "Metadata/Terrain/exit.tdt") == (true, "Act 3 exit"), "Area wildcard wins over global override");
    store.Set("G3_4", "special_door", "Short alias");
    Check(store.LookupOverride("G3_4", "Metadata/Terrain/prop.tdt", "special_door") == (true, "Short alias"), "User short tile alias remains supported");
}
finally { File.Delete(overrideFile); }
Check(DisplayRules.ChestRarityRules(new RadarStyles()).All(r => !r.Enabled) &&
    DisplayRules.ChestRarityRules(new RadarStyles()).Count() == 2, "Normal and magic chest styles are independently opt-in");
Check(!DisplayRules.BuiltInTileRules().Single(r => r.Name == "WaygateDevice").Navigable, "Waygate is visible without a forced default path");
Check(!new PriceResult("Rune", 5, 0, "Runes", -1).LowConfidence(2), "Unknown supply retains existing confidence behavior");
Check(new PriceResult("Unique", 1000, 1, "UniqueWeapons", 1).LowConfidence(2), "Thin supply marked uncertain");

var cache = Path.GetTempFileName();
try
{
    File.WriteAllText(cache, """
        {"Version":2,"League":"Test","FetchedUtc":"2026-12-18T12:00:00Z","ByName":{"Tyranny's Grip":{"Name":"Tyranny's Grip","Exalted":4,"Quantity":100,"Category":"UniqueWeapons"},"Tyranny's Grip\u001fRunemastered Ironhead Spear":{"Name":"Tyranny's Grip","Exalted":200,"Quantity":1,"Category":"UniqueWeapons","Supply":1}},"ByArt":{"TyrannyGrip":{"Name":"Tyranny's Grip","Exalted":4,"Quantity":100,"Category":"UniqueWeapons"},"TyrannyGrip\u001fRunemastered Ironhead Spear":{"Name":"Tyranny's Grip","Exalted":200,"Quantity":1,"Category":"UniqueWeapons","Supply":1}}}
        """);
    var prices = new PriceBook(cache, "Test");
    Check(prices.LastFetchUtc == DateTime.MinValue, "Older pricing cache refreshes for newly supported types");
    Check(prices.TryByName("Tyranny's Grip")?.Exalted == 4, "Unique fallback retains common variant");
    Check(prices.TryByName("Tyranny's Grip", "Runemastered Ironhead Spear")?.Exalted == 200, "Unique variant by name");
    Check(prices.TryByArt("TyrannyGrip", "Runemastered Ironhead Spear")?.Exalted == 200, "Unique variant by art");
    Check(prices.TryByName("\u66b4\u653f\u4e4b\u63e1", "\u7b26\u7149\u9435\u6728\u9577\u77db")?.Exalted == 200,
        "Traditional Chinese item and base names join the correct English price variant");
    Check(prices.TryByArt("TyrannyGrip", "Other Base")?.Exalted == 4, "Unknown variant uses common price");
}
finally { File.Delete(cache); }
var rulesFile = Path.GetTempFileName();
try
{
    File.WriteAllText(rulesFile, "[]");
    var displayRules = new DisplayRules(rulesFile);
    Poe2Live.EntityDot Mob(params string[] mods) => new(1, 0, default, default, Poe2Live.EntityCategory.Monster,
        "Metadata/Monsters/Test", 100, 100, false, 0, Poe2Live.Rarity.Rare, false, Mods: mods);
    displayRules.Replace([new DisplayRule { Name = "Combo", Categories = ["Monster"], Mods = ["Fire+Projectiles", "ManaSiphon"] }]);
    Check(displayRules.Resolve(Mob("ExtraFire")) is null, "One AND term cannot match");
    Check(displayRules.Resolve(Mob("ExtraFire", "ExtraProjectiles")) is not null, "Both AND terms on one monster match");
    Check(displayRules.Resolve(Mob("ManaSiphonAura")) is not null, "Alternative OR clause matches");
    displayRules.Replace([new DisplayRule { Name = "Malformed", Categories = ["Monster"], Mods = ["+"] }]);
    Check(displayRules.Resolve(Mob("AnyMod")) is null, "Malformed mod filter must fail closed");
}
finally { File.Delete(rulesFile); }
// Classic Expedition marker classification, order-sensitive scoring, warning avoidance & high-value monolith pathing
Check(Poe2Expedition.ClassifyMarker("Metadata/Terrain/Doodads/Leagues/Expedition/elitemarker_02.ao") == Poe2Expedition.TargetKind.RunicMonster, "Runic marker");
Check(Poe2Expedition.ClassifyMarker("Metadata/Terrain/Doodads/Leagues/Expedition/ChestMarkers/ChestCurrency.ao") == Poe2Expedition.TargetKind.ChestCurrency, "Currency chest marker");
Check(Poe2Expedition.ClassifyMarker("Metadata/Terrain/Doodads/Leagues/Expedition/monstermarker.ao") == Poe2Expedition.TargetKind.NormalMonster, "Normal monster marker");

var expSnap = new Poe2Expedition.Snapshot(
    HasEncounter: true, Detonated: false, IsLogbook: true,
    DetonatorGrid: new(100, 100), DetonatorWorld: new() { X = 1087, Y = 1087, Z = 0 },
    TotalExplosives: 3, RemainingExplosives: 3, RadiusBonusPct: 0, RangeBonusPct: 0,
    AutoRadiusGrid: 30f, AutoRangeGrid: 87f,
    Remnants:
    [
        new(1, new(140, 100), new() { X = 1522, Y = 1087, Z = 0 }, ["ExpeditionRelicUpsidePackSize", "ExpeditionRelicUpsideItemRarityMonster"]),
        new(2, new(140, 160), new() { X = 1522, Y = 1739, Z = 0 }, ["ExpeditionRelicDownsideImmunePhysicalDamage", "ExpeditionRelicUpsideLogbookQuantity"]),
    ],
    Targets:
    [
        new(10, new(200, 100), new() { X = 2174, Y = 1087, Z = 0 }, Poe2Expedition.TargetKind.RunicMonster, "elitemarker.ao"),
        new(11, new(205, 105), new() { X = 2228, Y = 1141, Z = 0 }, Poe2Expedition.TargetKind.RunicMonster, "elitemarker.ao"),
        new(12, new(140, 162), new() { X = 1522, Y = 1761, Z = 0 }, Poe2Expedition.TargetKind.RunicMonster, "elitemarker.ao"),
    ],
    PlacedExplosives: []);

var expCfg = new ExpeditionPlanner.Config
{
    WarnKeys = new HashSet<string>(["ImmunePhysical"], StringComparer.OrdinalIgnoreCase),
    MaxSearchSeconds = 0.6f,
    SearchThreads = 2,
    PopulationSize = 40,
};
var orderRemnantFirst = ExpeditionPlanner.Evaluate(expSnap, null, expCfg, [new(140, 100), new(200, 100)]);
var orderLootFirst    = ExpeditionPlanner.Evaluate(expSnap, null, expCfg, [new(200, 100), new(140, 100)]);
Check(orderRemnantFirst.TotalScore > orderLootFirst.TotalScore, "Order-sensitive scoring: hitting upside remnant before runic loot scores higher");
var hitWarn = ExpeditionPlanner.Evaluate(expSnap, null, expCfg, [new(140, 160), new(200, 100)]);
Check(hitWarn.TotalWarningsHit == 1 && hitWarn.TotalScore == 0, "Warning remnant zeroes subsequent loot score");
var solvedExp = ExpeditionPlanner.SolveAsync(expSnap, null, expCfg).GetAwaiter().GetResult();
Check(solvedExp.Steps.Count == 3 && solvedExp.TotalWarningsHit == 0 && solvedExp.TotalScore >= orderRemnantFirst.TotalScore * 0.99,
    "Genetic solver avoids physical immune remnant and maximizes upside-boosted runic loot");

var monoSnap = expSnap with
{
    TotalExplosives = 5,
    RemainingExplosives = 5,
    Targets = [
        ..expSnap.Targets,
        new(0x7F000001u, new(320, 100), new() { X = 3478, Y = 1087, Z = 0 }, Poe2Expedition.TargetKind.Monolith, "Expedition2Encounter", 222.0, "Perfect Jeweller's Orb"),
    ],
};
var solvedMono = ExpeditionPlanner.SolveAsync(monoSnap, null, expCfg).GetAwaiter().GetResult();
Check(solvedMono.TotalWarningsHit == 0 && solvedMono.TotalMonolithEx >= 220.0,
    "High-value far Monolith (222 ex) pulls multi-explosive chain to capture it");
var blockedTerrain = new Poe2Live.TerrainData(new byte[300 * 300], 300, 300);
var blockedExp = ExpeditionPlanner.SolveAsync(expSnap, blockedTerrain, expCfg).GetAwaiter().GetResult();
Check(blockedExp.Steps.Count == 0, "Impossible terrain never produces a fabricated placement");
var onlyRelic = expSnap with { Targets = [], Remnants = [expSnap.Remnants[0]] };
Check(ExpeditionPlanner.SolveAsync(onlyRelic, null, expCfg).GetAwaiter().GetResult().TotalWarningsHit == 0,
    "Remnants without loot are handled safely");
Check(ExpeditionPlanner.MatchWarningReason([], new HashSet<string>()) == "Unresolved remnant",
    "Unknown remnant mods are avoided until read");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Check(ExpeditionPlanner.SolveAsync(expSnap, null, expCfg, ct: cancelled.Token).GetAwaiter().GetResult().Steps.Count == 0,
        "Cancelled search does not fabricate a route");
}
Check(!new POE2Radar.Overlay.Config.ExpeditionSettings().Enabled &&
    !new POE2Radar.Overlay.Config.ExpeditionSettings().HideNavPathsInExpedition, "Planner and navigation suppression are opt-in");
Check(ExpeditionSettings.CalculateHotkeyVk(new ExpeditionSettings().CalculateHotkey) == 0x74 &&
    ExpeditionSettings.CalculateHotkeyVk("F7") == 0 && ExpeditionSettings.CalculateHotkeyVk("F8") == 0 &&
    ExpeditionSettings.CalculateHotkeyVk("F9") == 0 && ExpeditionSettings.CalculateHotkeyVk("Numpad6") == 0x66,
    "Expedition calculate hotkey is configurable without overriding established radar hotkeys");
Check(UiItemPanelClassifier.Classify(["Purchase Items"], 40, 50, 400, 500, 30, 1920, 1080) == UiItemPanelKind.Npc,
    "Vendor panel geometry and title");
Check(UiItemPanelClassifier.Classify(["Guild Stash"], 40, 50, 400, 500, 30, 1920, 1080) == UiItemPanelKind.Stash,
    "Stash panel geometry and title");
Check(UiItemPanelClassifier.Classify(["Stash"], 1200, 50, 400, 500, 30, 1920, 1080) == UiItemPanelKind.Unknown,
    "Player inventory is excluded even if the stash is visible");
Check(UiItemPanelClassifier.Classify(["Purchase Items", "Tribute:"], 40, 50, 400, 500, 30, 1920, 1080) == UiItemPanelKind.Unknown,
    "Ritual reward window is excluded");
Check(UiItemPanelClassifier.Classify(["Inventory"], 1250, 850, 40, 40, 1, 1920, 1080, inventoryGrid: true) == UiItemPanelKind.Inventory &&
    UiItemPanelClassifier.Classify(["Inventory"], 1250, 250, 40, 40, 1, 1920, 1080) == UiItemPanelKind.Unknown,
    "A sparse backpack grid counts for valuation while equipped item sockets do not");
var valuationCfg = new StashValueSettings { Enabled = true, MinLabelEx = 1, HighlightMinEx = 5 };
var currency = new Poe2Live.ItemDetails(11, Poe2Live.Rarity.Normal, true, "Metadata/Items/Currency/Stack", "Stack", 0, [], Stack: 3);
var slot = new Poe2Live.UiItemSlot(UiItemPanelKind.Stash, 51, currency, 100, 100, 40, 40);
var invSlot = slot with { Panel = UiItemPanelKind.Inventory, Item = currency with { ItemAddr = 12, Stack = 2 } };
var panelScan = new Poe2Live.ItemPanelScan([slot, slot with { Element = 52, W = 60 }, invSlot,
    slot with { Item = currency with { ItemAddr = 13 }, InViewport = false }, slot with { Panel = UiItemPanelKind.Npc, Item = currency with { ItemAddr = 14 } }], false);
var valuePanels = POE2Radar.Overlay.Items.StashValuation.Build(panelScan, valuationCfg,
    _ => new PriceResult("Stack", 2, 100, "Currency", 100), ex => $"{ex} ex", 2);
Check(valuePanels.Count == 2 && valuePanels.Single(p => p.Panel.Panel == UiItemPanelKind.Stash).Panel.Exalted == 6 &&
    valuePanels.Single(p => p.Panel.Panel == UiItemPanelKind.Inventory).Panel.Exalted == 4 &&
    valuePanels.All(p => !p.Panel.Complete && p.Panel.Items == 1) && valuePanels.Sum(p => p.Labels.Count) == 2,
    "Visible-slot valuation uses stack totals and separates panels, skips duplicates, vendor and clipped slots, flags partial scans");
var itemHighlights = POE2Radar.Overlay.Config.ItemHighlightSettings.CreateDefault();
Check(!itemHighlights.Enabled, "Vendor/stash scanner is opt-in");
itemHighlights.Enabled = true;
var boots = new Poe2Live.ItemDetails(1, Poe2Live.Rarity.Magic, true, "Metadata/Items/Armours/Boots/Boots1", "Boots", 0,
    [new("MovementVelocity1", [15], ["15% increased Movement Speed"])]);
Check(POE2Radar.Overlay.Items.ItemHighlightEvaluator.Evaluate(boots, UiItemPanelKind.Npc, itemHighlights)?.Rule.Id == "ms-boots",
    "Movement speed vendor preset matches actual rolled values");
var slowBoots = boots with { Mods = [new("MovementVelocity1", [5], ["5% increased Movement Speed"])] };
Check(POE2Radar.Overlay.Items.ItemHighlightEvaluator.Evaluate(slowBoots, UiItemPanelKind.Npc, itemHighlights) == null,
    "Numeric condition rejects low-roll boots");
var abyssMemory = new AbyssMarkerMemory();
var pit = new Poe2Live.EntityDot(101, (nint)0x1234, new(10, 20), default, Poe2Live.EntityCategory.Other,
    "Metadata/MiscellaneousObjects/Abyss/AbyssFinalNodeBase", 0, 0, true, 0, Poe2Live.Rarity.NonMonster, false);
var abyssDots = new List<Poe2Live.EntityDot> { pit };
abyssMemory.Update(abyssDots, 1, 1, true);
abyssDots.Clear(); abyssMemory.Update(abyssDots, 1, 1, true);
Check(abyssDots.Count == 1 && abyssDots[0].Address == 0, "Remembered Abyss markers never retain a live address");
abyssDots = [pit with { Id = 102, Metadata = "Metadata/MiscellaneousObjects/Abyss/AbyssSubAreaTransition" }];
abyssMemory.Update(abyssDots, 1, 1, true);
Check(abyssDots.Single(d => d.Id == 101).IconComplete, "Depths entrance retires the nearby pit");
abyssDots = [pit with { Id = 103 }]; abyssMemory.Update(abyssDots, 1, 1, true);
Check(abyssDots.Single(d => d.Id == 103).IconComplete && !abyssDots.Any(d => d.Id == 101), "Recreated pit preserves completion and location deduplication");
abyssDots.Clear(); abyssMemory.Update(abyssDots, 2, 2, true);
Check(abyssDots.Count == 0, "Abyss memory clears on area transition");
Check(PriceTierColors.Color(3, 5, 100) == 0xFF8C8C8Cu && PriceTierColors.Color(5, 5, 100) == 0xFF5BB86Au &&
    PriceTierColors.Color(20, 5, 100) == 0xFFFFD43Bu && PriceTierColors.Color(100, 5, 100) == 0xFF00F0FFu &&
    PriceTierColors.Color(2000, 5, 100) == 0xFFFF4DFFu, "All five currency-indexed tiers");
Check(PriceTierColors.Color(2000, 5, 100, true) == 0xFF8C8C8Cu && PriceTierColors.Color(100, 1, 1) == 0,
    "Thin prices stay muted and unavailable rates preserve the normal palette");
RareItemScorer.PrepareAsync().GetAwaiter().GetResult();
const string dexBootBase = "Metadata/Items/Armours/Boots/FourBootsDex6Endgame";
Check(ItemTierTable.Shared.IsLoaded && ItemTierTable.Shared.Tier(dexBootBase, "MovementVelocity6")?.Tier == 1,
    "Embedded item tiers correctly rank the top movement-speed roll for a known base");
var rareSettings = new POE2Radar.Overlay.Config.RareScoringSettings { Enabled = true };
var strongBoots = RareItemScorer.Score(dexBootBase,
    [new("MovementVelocity6", [35]), new("IncreasedLife9", [95]), new("FireResist8", [45]), new("ChaosResist6", [35])], rareSettings);
var weakBoots = RareItemScorer.Score(dexBootBase, [new("MovementVelocity1", [5])], rareSettings);
Check(strongBoots is { Score: > 0 } && weakBoots is { } weak && strongBoots.Value.Score > weak.Score && !weak.Worth,
    "Bundled build-fit scoring favors higher-tier useful affixes on compatible gear");

// Trial graph: the high-reward dead end must never outrank a complete route, and only a
// currently selectable edge can start a recommendation. Exercise the bundled afflictions too.
var trialStart = new SekhemasAdvisor.RoomId(0, 0);
var trialSafe = new SekhemasAdvisor.RoomId(1, 0);
var trialDeadEnd = new SekhemasAdvisor.RoomId(1, 1);
var trialDanger = new SekhemasAdvisor.RoomId(1, 2);
var trialFinish = new SekhemasAdvisor.RoomId(2, 0);
var trialFloor = new SekhemasAdvisor.Floor([
    new(trialStart, "Escape", "", "", default, null),
    new(trialSafe, "Escape", "Fountain", "", default, null),
    new(trialDeadEnd, "Escape", "Gold Cache", "", default, null),
    new(trialDanger, "Gauntlet", "Gold Key", "Ghastly Scythe", default, null),
    new(trialFinish, "Boss", "", "", default, null)
], [new(trialStart, trialSafe, 1), new(trialStart, trialDeadEnd, 1), new(trialStart, trialDanger, 1),
    new(trialSafe, trialFinish, 2), new(trialDanger, trialFinish, 2)], trialStart, new(100, 1, 0, 0, 25));
var trialPlan = SekhemasAdvisor.Solve(trialFloor, SekhemasAdvisor.Profile.PreserveHonour);
Check(trialPlan != null && trialPlan.Route.SequenceEqual(new[] { trialSafe, trialFinish }) &&
    trialPlan.Choices.All(c => c.Room.Id != trialDeadEnd), "Sekhemas picks a complete safer floor route");
Check(SekhemasAdvisor.Solve(trialFloor with { Links = [new(trialStart, trialDeadEnd, 1)] },
    SekhemasAdvisor.Profile.Rewards) == null, "Sekhemas rejects an incomplete floor graph");
Check(SekhemasAdvisor.RoomType("Caverns_Arena_01") == "Hourglass" &&
    SekhemasAdvisor.RewardName("Abyss_TreasureKeySilver") == "Silver Key" &&
    SekhemasAdvisor.Classify("Metadata/Terrain/MarakethSanctum/HourglassLethal") == SekhemasAdvisor.MarkerKind.Crystal,
    "Sekhemas game IDs and crystal classification");
var crystalDot = new Poe2Live.EntityDot(42, 0, default, default, Poe2Live.EntityCategory.Other,
    "Metadata/Terrain/MarakethSanctum/HourglassLethal", 0, 0, true, 0, Poe2Live.Rarity.NonMonster, false);
Check(SekhemasAdvisor.EntityMarker(crystalDot) is { Label: "Crystal" } &&
    SekhemasAdvisor.EntityMarker(crystalDot with { IconComplete = true }) == null,
    "Sekhemas completed crystals retire from guidance");
var rewardCache = crystalDot with { Category = Poe2Live.EntityCategory.Chest,
    Metadata = "Metadata/Chests/MarakethSanctum/GoldChestCurrency3" };
Check(SekhemasAdvisor.EntityMarker(rewardCache) is { Kind: SekhemasAdvisor.MarkerKind.Chest, Label: "Prime Gold Arcanist's Cache" },
    "Sekhemas uses the actual reward cache name from the game data");
Check(SekhemasAdvisor.EntityMarker(rewardCache with { Opened = true }) == null,
    "Sekhemas opened reward caches retire from guidance");
foreach (var smallChest in new[] { "BurialChamberPot_01", "BurialChamberUrn_07", "BurialChamberSmallChest_01" })
    Check(SekhemasAdvisor.EntityMarker(rewardCache with { Metadata = "Metadata/Chests/MarakethSanctum/SmallChests/" + smallChest }) == null,
        "Sekhemas ordinary breakable containers are excluded from reward cache guidance");

// Localization (en default, live zh-CN & zh-TW switching, PoE2DB terminology differences, reverse market lookup).
Check(new RadarSettings().Language == GameLocale.English && GameLocale.Language == GameLocale.English && GameLocale.IsEnglish,
    "English remains the default display language");
Check(GameLocale.Normalize("zh-CN") == "zh-CN" && GameLocale.Normalize("zh-Hans") == "zh-CN" &&
    GameLocale.Normalize("zh-TW") == "zh-TW" && GameLocale.Normalize("zh-Hant") == "zh-TW" &&
    GameLocale.Normalize("unknown") == "en", "Locale tag normalization");
Check(LocalizedItemNames.ToEnglish("神聖石") == "Divine Orb" && LocalizedItemNames.ToEnglish("神圣石") == "Divine Orb" &&
    LocalizedItemNames.ToEnglish("獨創") == "Ingenuity" && LocalizedItemNames.ToEnglish("奇思妙想") == "Ingenuity",
    "Client-language-independent market lookup handles both zh-TW and PoE2DB zh-CN item names");
Check(AtlasMapData.Shared.CanonicalContent("裂痕") == "Breach" && AtlasMapData.Shared.CanonicalContent("裂隙") == "Breach",
    "Atlas content canonicalization accepts both zh-TW and zh-CN client strings");

try
{
    GameLocale.Language = "zh-TW";
    Check(UiText.T("Atlas") == "輿圖" && UiText.T("Expedition") == "死境探險" && UiText.T("Delirium") == "譫妄" &&
        UiText.T("Waystones") == "換界石", "zh-TW UI terminology");
    Check(GameLocale.Landmark("Honed Claws") == "磨礪之爪" && GameLocale.Landmark("Branded Balbalakh") == "被烙印的芭芭拉卡" &&
        GameLocale.Landmark("Prime Gold Arcanist's Cache") == "頂級黃金奧術師寶箱", "zh-TW Sekhemas trial labels");
    Check(GameLocale.ItemName("Ingenuity") == "獨創" && AtlasMapData.Shared.DisplayContent("Breach") == "裂痕",
        "zh-TW item and Atlas content display");

    GameLocale.Language = "zh-CN";
    Check(UiText.T("Atlas") == "异界图鉴" && UiText.T("Expedition") == "先祖秘藏" && UiText.T("Delirium") == "惊悸迷雾" &&
        UiText.T("Waystones") == "引路石", "zh-CN PoE2DB UI terminology differs from zh-TW");
    Check(GameLocale.Landmark("Honed Claws") == "牙尖爪利" && GameLocale.Landmark("Branded Balbalakh") == "刺面的叛逃者" &&
        GameLocale.Landmark("Prime Gold Arcanist's Cache") == "至尊黄金奥术师宝箱", "zh-CN PoE2DB Sekhemas trial labels");
    Check(GameLocale.ItemName("Ingenuity") == "奇思妙想" && AtlasMapData.Shared.DisplayContent("Breach") == "裂隙",
        "zh-CN PoE2DB item and Atlas content display");
    Check(GameLocale.Landmark("Boss - Oriana, the Fractured (+2 Weapon Set Passive Skill Points)").StartsWith("首领 - ") &&
        GameLocale.Landmark("Boss - Oriana, the Fractured (+2 Weapon Set Passive Skill Points)").Contains("+2 武器套装天赋点"),
        "Composite campaign boss and passive-point annotation localization");
}
finally
{
    GameLocale.Language = GameLocale.English;
}
Check(UiText.T("Expedition") == "Expedition" && ZoneGuide.Shared.FriendlyName("G5_town") == "The Hideaway",
    "Switching back to English restores canonical English strings immediately");

Console.WriteLine("Exchange, Atlas, Monolith, vital, Battlefield, room, campaign navigation, stash valuation, price, mod-filter, Expedition, Sekhemas and i18n regression checks passed.");
