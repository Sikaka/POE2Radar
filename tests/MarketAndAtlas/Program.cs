using System.Globalization;
using POE2Radar.Core.Game;
using POE2Radar.Overlay;
using POE2Radar.Overlay.Pricing;
using POE2Radar.Overlay.Web;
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

Console.WriteLine("Exchange, Atlas, Monolith, vital, Battlefield, room, price, mod-filter and Expedition regression checks passed.");
