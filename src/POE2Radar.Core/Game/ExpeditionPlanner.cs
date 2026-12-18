using System.Diagnostics;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>
/// Pure-C# multi-threaded genetic path planner for PoE2 Expedition explosive placement, ported from
/// <c>exApiTools/ExpeditionIcons</c> and extended for PoE2 1.0:
/// - <c>ExpeditionRelicUpside*</c> / <c>ExpeditionRelicDownside*</c> remnant modifiers
/// - Value-weighted Runeshape Monolith targets (<c>ValueEx * MonolithExWeight</c>) inside Grand Expeditions
/// - Obstacle- and warning-avoiding multi-target chain seeding so far high-value rewards (e.g. 200+ ex)
///   are actively reached before polishing the full explosive chain via genetic mutations.
/// </summary>
public static class ExpeditionPlanner
{
    public sealed record RemnantWeight(float Multiplier = 1f, float Increase = 0f);

    public sealed record DangerDef(string Key, string Label, string[] ModSubstrings, bool DefaultWarn);
    public sealed record UpsideDef(string Key, string Label, string[] ModSubstrings, bool AppliesToMonsters, bool AppliesToChests, float DefaultMult, float DefaultInc);

    /// <summary>PoE2 downside remnant modifiers that can brick builds or severely spike lethality.</summary>
    public static readonly IReadOnlyList<DangerDef> DangerCatalog = new DangerDef[]
    {
        new("ImmunePhysical",  "Physical Immune",     ["ImmunePhysicalDamage"],                     false),
        new("ImmuneFire",      "Fire Immune",         ["ImmuneFireDamage"],                         false),
        new("ImmuneCold",      "Cold Immune",         ["ImmuneColdDamage"],                         false),
        new("ImmuneLightning", "Lightning Immune",    ["ImmuneLightningDamage"],                    false),
        new("ImmuneChaos",     "Chaos Immune",        ["ImmuneChaosDamage"],                        false),
        new("CritImmune",      "Crit Immune",         ["CannotBeCrit"],                             false),
        new("AilmentImmune",   "Ailment Immune",      ["ImmuneStatusAilments"],                     false),
        new("CurseImmune",     "Curse Immune",        ["ImmuneToCurses"],                           false),
        new("NoLeech",         "No Leech",            ["CannotBeLeechedFrom"],                      true),
        new("NoFlask",         "No Flask Charges",    ["GrantNoFlaskCharges"],                      false),
        new("Cull20",          "20% Cull",            ["CullingStrikeTwentyPercent", "CullingStrike"], true),
        new("AlwaysCrit",      "Always Crit",         ["AlwaysCrit"],                               false),
        new("CannotEvade",     "Hits Can't Be Evaded",["HitsCannotBeEvaded"],                       false),
        new("OverwhelmArmour", "Ignore Armour",       ["IgnoreArmour"],                             false),
        new("ElemPen",         "Elem Penetration",    ["ColdPenetration", "FirePenetration", "LightningPenetration"], false),
        new("ElemAilments",    "Elem Ailments",       ["ElementalAilmentChance"],                   false),
        new("Bleed",           "Bleed on Hit",        ["BleedOnHit"],                               false),
        new("Poison",          "Poison on Hit",       ["AllDamagePoisons", "PoisonOnHit"],          false),
        new("Block",           "Monster Block",       ["BlockChance"],                              false),
        new("Regen",           "Monster Regen",       ["RegenerateLife"],                           false),
        new("ReducedDmgTaken", "Reduced Dmg Taken",   ["ReducedDamageTaken"],                       false),
        new("IncreasedSpeed",  "Increased Speed",     ["IncreasedSpeed"],                           false),
        new("Petrify",         "Petrify on Hit",      ["PetrifyOnHit"],                             false),
    };

    /// <summary>PoE2 upside remnant reward modifiers (order-sensitive: apply to loot on same or later explosive).</summary>
    public static readonly IReadOnlyList<UpsideDef> UpsideCatalog = new UpsideDef[]
    {
        new("Logbooks",       "Logbooks",           ["LogbookQuantity", "Logbook"],                 true,  true,  1.50f, 0.00f),
        new("PackSize",       "Pack Size",          ["PackSize"],                                   true,  false, 1.25f, 0.00f),
        new("Artifacts",      "Artifacts",          ["ExpeditionCurrencyQuantity", "Artifact"],     true,  true,  1.00f, 0.45f),
        new("Quantity",       "Item Quantity",      ["ItemQuantity"],                               true,  true,  1.00f, 0.40f),
        new("Rarity",         "Item Rarity",        ["ItemRarity"],                                 true,  true,  1.00f, 0.35f),
        new("Currency",       "Currency Drops",     ["BasicCurrency", "Currency"],                  true,  true,  1.00f, 0.45f),
        new("RareMagic",      "Rare/Magic Chance",  ["RareMonsterChance", "MagicMonsterChance"],    true,  false, 1.00f, 0.25f),
        new("Uniques",        "Unique Drops",       ["Unique"],                                     true,  true,  1.00f, 0.20f),
        new("Waystones",      "Waystones / Maps",   ["Waystone", "ExpeditionMaps"],                 true,  true,  1.00f, 0.25f),
        new("Experience",     "Experience",         ["Experience"],                                 true,  false, 1.00f, 0.15f),
        new("MissingLife",    "Missing Life",       ["MissingLife"],                                true,  false, 1.00f, 0.10f),
        new("Other",          "Other Upsides",      Array.Empty<string>(),                          true,  true,  1.00f, 0.10f),
    };

    public sealed class Config
    {
        public HashSet<string> WarnKeys { get; init; } = new(
            DangerCatalog.Where(d => d.DefaultWarn).Select(d => d.Key), StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, RemnantWeight> RemnantWeights { get; init; } =
            UpsideCatalog.ToDictionary(u => u.Key, u => new RemnantWeight(u.DefaultMult, u.DefaultInc), StringComparer.OrdinalIgnoreCase);

        public float RunicMonsterWeight { get; init; } = 3.0f;
        public float RunicMonsterLogbookWeight { get; init; } = 3.0f;
        public float NormalMonsterWeight { get; init; } = 0.2f;
        public float ChestCurrencyWeight { get; init; } = 2.0f;
        public float ChestLeagueWeight { get; init; } = 2.0f;
        public float ChestMapsWeight { get; init; } = 1.2f;
        public float ChestUniquesWeight { get; init; } = 1.0f;
        public float ChestOtherWeight { get; init; } = 0.8f;
        public float MonolithExWeight { get; init; } = 0.5f;
        public int LogbookCaveRunicMul { get; init; } = 3;
        public int LogbookCaveArtifactMul { get; init; } = 3;
        public int LogbookBossRunicMul { get; init; } = 10;

        public float MaxSearchSeconds { get; init; } = 5f;
        public int SearchThreads { get; init; } = 4;
        public int PopulationSize { get; init; } = 100;
        public float MutateChance { get; init; } = 0.5f;
        public float NewRandomPathRate { get; init; } = 1.0f;
        public int ValidatedIntermediatePoints { get; init; } = 1;
    }

    public sealed record PlannedStep(
        int Index,
        NumVec2 Grid,
        Vector3 World,
        double ScoreDiff,
        double RunningScore,
        int NewRemnants,
        int NewLoot,
        int WarningHits,
        double MonolithEx = 0,
        string Note = "");

    public sealed record PlanResult(
        IReadOnlyList<PlannedStep> Steps,
        double TotalScore,
        int TotalWarningsHit,
        int Iterations,
        double ElapsedMs,
        bool Running,
        IReadOnlyList<WarningPin> WarningRemnants,
        double TotalMonolithEx = 0);

    public sealed record WarningPin(uint Id, NumVec2 Grid, Vector3 World, string Reason);

    // ── compiled internal model for tight inner-loop scoring ─────────────────────────────────────

    private readonly record struct CompiledRelic(
        int Idx,
        float X,
        float Y,
        bool IsWarning,
        bool DuplicatesRunic,
        double MonsterMult,
        double MonsterInc,
        double ChestMult,
        double ChestInc);

    private readonly record struct CompiledLoot(
        int Idx,
        float X,
        float Y,
        bool IsMonster,
        bool IsRunic,
        bool IsMonolith,
        double BaseWeight,
        double ValueEx,
        string Label);

    private readonly record struct HighValueGoal(NumVec2 Grid, double Weight, int LootIdx);

    private sealed class Env
    {
        public required CompiledRelic[] Relics;
        public required CompiledRelic[] WarnRelics;
        public required CompiledLoot[] Loot;
        public required HighValueGoal[] HighValueGoals;
        public required WarningPin[] Warnings;
        public required (NumVec2 Grid, float Z)[] ZSamples;
        public required float Radius;
        public required float RadiusSq;
        public required float Range;
        public required float RangeSq;
        public required int MaxExplosions;
        public required NumVec2 Start;
        public required float DefaultZ;
        public required NumVec2 ExclMin;
        public required NumVec2 ExclMax;
        public required Poe2Live.TerrainData? Terrain;
        public required int ValidatedSegments;

        public bool IsWalkable(NumVec2 p)
        {
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || p.X < 0 || p.Y < 0) return false;
            if (Terrain is not { } t) return true;
            int gx = (int)p.X, gy = (int)p.Y;
            if (gx < 0 || gy < 0 || gx >= t.Width || gy >= t.Height) return false;
            var index = (long)gy * t.Width + gx;
            return index < t.Walkable.Length && t.Walkable[(int)index] > 0;
        }

        public bool HitsWarning(NumVec2 pos)
        {
            float padR = Radius + 1.5f;
            float padRSq = padR * padR;
            foreach (var w in WarnRelics)
            {
                float dx = w.X - pos.X, dy = w.Y - pos.Y;
                if (dx * dx + dy * dy <= padRSq) return true;
            }
            return false;
        }

        public bool IsValidPlacement(NumVec2 prev, NumVec2 pos)
        {
            float dx = pos.X - prev.X, dy = pos.Y - prev.Y;
            float distanceSq = dx * dx + dy * dy;
            if (!float.IsFinite(distanceSq) || distanceSq < 1f || distanceSq > RangeSq) return false;
            if (pos.X >= ExclMin.X && pos.X <= ExclMax.X && pos.Y >= ExclMin.Y && pos.Y <= ExclMax.Y) return false;
            for (int i = 1; i <= ValidatedSegments; i++)
            {
                float t = i / (float)ValidatedSegments;
                var sample = new NumVec2(prev.X + dx * t, prev.Y + dy * t);
                if (!IsWalkable(sample)) return false;
            }
            return true;
        }

        public Vector3 ToWorld(NumVec2 grid)
        {
            float bestD = float.MaxValue, z = DefaultZ;
            foreach (var s in ZSamples)
            {
                float dx = s.Grid.X - grid.X, dy = s.Grid.Y - grid.Y;
                float d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; z = s.Z; }
            }
            return new Vector3 { X = grid.X * Poe2.WorldToGridRatio, Y = grid.Y * Poe2.WorldToGridRatio, Z = z };
        }
    }

    // ── public classification helpers (also used by Web UI & tests) ──────────────────────────────

    public static string? MatchWarningReason(IReadOnlyList<string> mods, HashSet<string> enabledWarnKeys)
    {
        if (mods.Count == 0) return "Unresolved remnant";
        if (enabledWarnKeys.Count == 0) return null;
        foreach (var d in DangerCatalog)
        {
            if (!enabledWarnKeys.Contains(d.Key)) continue;
            foreach (var m in mods)
                foreach (var sub in d.ModSubstrings)
                    if (m.Contains(sub, StringComparison.OrdinalIgnoreCase))
                        return d.Label;
        }
        return null;
    }

    public static List<WarningPin> FindWarningRemnants(IReadOnlyList<Poe2Expedition.Remnant> remnants, HashSet<string> enabledWarnKeys)
    {
        var list = new List<WarningPin>();
        foreach (var r in remnants)
        {
            var reason = MatchWarningReason(r.Mods, enabledWarnKeys);
            if (reason != null)
                list.Add(new WarningPin(r.Id, r.Grid, r.World, reason));
        }
        return list;
    }

    private static Env BuildEnv(
        Poe2Expedition.Snapshot snap,
        Poe2Live.TerrainData? terrain,
        Config cfg,
        int explosivesOverride,
        float radiusOverride,
        float rangeOverride)
    {
        var radius = float.IsFinite(radiusOverride) && radiusOverride > 1f ? Math.Min(radiusOverride, 200) : snap.AutoRadiusGrid;
        var range  = float.IsFinite(rangeOverride) && rangeOverride > 1f ? Math.Min(rangeOverride, 300) : snap.AutoRangeGrid;
        var maxExp = explosivesOverride > 0 ? explosivesOverride : snap.TotalExplosives;

        var relics = new List<CompiledRelic>(snap.Remnants.Count);
        var warnings = new List<WarningPin>();
        var zSamples = new List<(NumVec2, float)>(snap.Remnants.Count + snap.Targets.Count + 1)
        {
            (snap.DetonatorGrid, snap.DetonatorWorld.Z)
        };

        var defW = cfg.RemnantWeights.TryGetValue("Other", out var dw) ? dw : new RemnantWeight(1f, 0.1f);

        foreach (var r in snap.Remnants)
        {
            zSamples.Add((r.Grid, r.World.Z));
            var warn = MatchWarningReason(r.Mods, cfg.WarnKeys);
            if (warn != null)
            {
                warnings.Add(new WarningPin(r.Id, r.Grid, r.World, warn));
                relics.Add(new CompiledRelic(relics.Count, r.Grid.X, r.Grid.Y, IsWarning: true, false, 0, 0, 0, 0));
                continue;
            }

            bool dupRunic = false;
            double mMult = 1.0, mInc = 0.0, cMult = 1.0, cInc = 0.0;
            bool anyUpside = false;

            foreach (var mod in r.Mods)
            {
                if (mod.Contains("ElitesDuplicated", StringComparison.OrdinalIgnoreCase))
                {
                    dupRunic = true;
                    anyUpside = true;
                    continue;
                }
                if (!mod.Contains("Upside", StringComparison.OrdinalIgnoreCase) &&
                    !mod.Contains("ExpeditionRelicModifier", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (mod.Contains("Downside", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool matched = false;
                foreach (var u in UpsideCatalog)
                {
                    if (u.ModSubstrings.Length == 0) continue;
                    if (u.ModSubstrings.Any(s => mod.Contains(s, StringComparison.OrdinalIgnoreCase)))
                    {
                        var w = cfg.RemnantWeights.TryGetValue(u.Key, out var rw) ? rw : new RemnantWeight(u.DefaultMult, u.DefaultInc);
                        bool explicitChest = mod.Contains("Chest", StringComparison.OrdinalIgnoreCase);
                        bool explicitMon   = mod.Contains("Monster", StringComparison.OrdinalIgnoreCase) || mod.Contains("Elite", StringComparison.OrdinalIgnoreCase);
                        bool toMon   = explicitMon || (!explicitChest && u.AppliesToMonsters);
                        bool toChest = explicitChest || (!explicitMon && u.AppliesToChests);
                        if (toMon)   { mMult *= w.Multiplier; mInc += w.Increase; }
                        if (toChest) { cMult *= w.Multiplier; cInc += w.Increase; }
                        matched = true;
                        anyUpside = true;
                        break;
                    }
                }
                if (!matched)
                {
                    bool toChest = mod.Contains("Chest", StringComparison.OrdinalIgnoreCase);
                    if (toChest) { cMult *= defW.Multiplier; cInc += defW.Increase; }
                    else         { mMult *= defW.Multiplier; mInc += defW.Increase; }
                    anyUpside = true;
                }
            }

            if (anyUpside)
                relics.Add(new CompiledRelic(relics.Count, r.Grid.X, r.Grid.Y, false, dupRunic, mMult, mInc, cMult, cInc));
        }

        var loot = new List<CompiledLoot>(snap.Targets.Count + 16);
        var highGoals = new List<HighValueGoal>();
        foreach (var t in snap.Targets)
        {
            zSamples.Add((t.Grid, t.World.Z));
            switch (t.Kind)
            {
                case Poe2Expedition.TargetKind.Monolith:
                {
                    double w = t.ValueEx * Math.Max(0f, cfg.MonolithExWeight);
                    if (w > 0.01)
                    {
                        int idx = loot.Count;
                        loot.Add(new CompiledLoot(idx, t.Grid.X, t.Grid.Y, false, false, true, w, t.ValueEx, t.Label));
                        if (t.ValueEx >= 8.0) highGoals.Add(new HighValueGoal(t.Grid, w, idx));
                    }
                    break;
                }
                case Poe2Expedition.TargetKind.RunicMonster:
                    loot.Add(new CompiledLoot(loot.Count, t.Grid.X, t.Grid.Y, true, true, false,
                        snap.IsLogbook ? cfg.RunicMonsterLogbookWeight : cfg.RunicMonsterWeight, 0, ""));
                    break;
                case Poe2Expedition.TargetKind.NormalMonster:
                    if (cfg.NormalMonsterWeight > 0f)
                        loot.Add(new CompiledLoot(loot.Count, t.Grid.X, t.Grid.Y, true, false, false, cfg.NormalMonsterWeight, 0, ""));
                    break;
                case Poe2Expedition.TargetKind.Cave:
                {
                    int firstIdx = loot.Count;
                    double caveW = cfg.LogbookCaveRunicMul * cfg.RunicMonsterLogbookWeight + cfg.LogbookCaveArtifactMul * cfg.ChestLeagueWeight;
                    for (int k = 0; k < cfg.LogbookCaveRunicMul; k++)
                        loot.Add(new CompiledLoot(loot.Count, t.Grid.X, t.Grid.Y, true, true, false, cfg.RunicMonsterLogbookWeight, 0, ""));
                    for (int k = 0; k < cfg.LogbookCaveArtifactMul; k++)
                        loot.Add(new CompiledLoot(loot.Count, t.Grid.X, t.Grid.Y, false, false, false, cfg.ChestLeagueWeight, 0, ""));
                    if (caveW >= 6.0) highGoals.Add(new HighValueGoal(t.Grid, caveW, firstIdx));
                    break;
                }
                case Poe2Expedition.TargetKind.Boss:
                {
                    int firstIdx = loot.Count;
                    double bossW = cfg.LogbookBossRunicMul * cfg.RunicMonsterLogbookWeight;
                    for (int k = 0; k < cfg.LogbookBossRunicMul; k++)
                        loot.Add(new CompiledLoot(loot.Count, t.Grid.X, t.Grid.Y, true, true, false, cfg.RunicMonsterLogbookWeight, 0, ""));
                    if (bossW >= 6.0) highGoals.Add(new HighValueGoal(t.Grid, bossW, firstIdx));
                    break;
                }
                default:
                    float cw = t.Kind switch
                    {
                        Poe2Expedition.TargetKind.ChestCurrency => cfg.ChestCurrencyWeight,
                        Poe2Expedition.TargetKind.ChestLeague   => cfg.ChestLeagueWeight,
                        Poe2Expedition.TargetKind.ChestMaps     => cfg.ChestMapsWeight,
                        Poe2Expedition.TargetKind.ChestUniques  => cfg.ChestUniquesWeight,
                        _                                       => cfg.ChestOtherWeight,
                    };
                    if (cw > 0f)
                        loot.Add(new CompiledLoot(loot.Count, t.Grid.X, t.Grid.Y, false, false, false, cw, 0, ""));
                    break;
            }
        }

        highGoals.Sort((a, b) => b.Weight.CompareTo(a.Weight));
        var exclMin = new NumVec2(snap.DetonatorGrid.X - 6f, snap.DetonatorGrid.Y - 6f);
        var exclMax = new NumVec2(snap.DetonatorGrid.X + 6f, snap.DetonatorGrid.Y + 6f);

        return new Env
        {
            Relics = relics.ToArray(),
            WarnRelics = relics.Where(r => r.IsWarning).ToArray(),
            Loot = loot.ToArray(),
            HighValueGoals = highGoals.ToArray(),
            Warnings = warnings.ToArray(),
            ZSamples = zSamples.ToArray(),
            Radius = radius,
            RadiusSq = radius * radius,
            Range = range,
            RangeSq = range * range,
            MaxExplosions = Math.Clamp(maxExp, 0, 40),
            Start = snap.DetonatorGrid,
            DefaultZ = snap.DetonatorWorld.Z,
            ExclMin = exclMin,
            ExclMax = exclMax,
            Terrain = terrain,
            ValidatedSegments = Math.Clamp(cfg.ValidatedIntermediatePoints, 0, 5) + 1,
        };
    }

    // ── fast allocation-free scoring ─────────────────────────────────────────────────────────────

    private static double ScoreFast(List<NumVec2> path, Env env, bool[] relicHit, bool[] lootHit)
    {
        var previous = env.Start;
        for (var i = 0; i < path.Count; i++)
        {
            var point = path[i];
            if (!env.IsValidPlacement(previous, point) || env.HitsWarning(point)) return double.NegativeInfinity;
            for (var p = 0; p < i; p++)
                if (NumVec2.DistanceSquared(path[p], point) < 1f) return double.NegativeInfinity;
            previous = point;
        }
        Array.Clear(relicHit);
        Array.Clear(lootHit);
        double score = 0.0;
        bool poisoned = false;
        int warningsHit = 0;
        double mMult = 1.0, mInc = 0.0, cMult = 1.0, cInc = 0.0, runicDup = 1.0;

        var relics = env.Relics;
        var loot = env.Loot;
        float rSq = env.RadiusSq;

        for (int p = 0; p < path.Count; p++)
        {
            var pt = path[p];
            for (int i = 0; i < relics.Length; i++)
            {
                if (relicHit[i]) continue;
                float dx = relics[i].X - pt.X, dy = relics[i].Y - pt.Y;
                if (dx * dx + dy * dy <= rSq)
                {
                    relicHit[i] = true;
                    if (relics[i].IsWarning) { poisoned = true; warningsHit++; }
                    else
                    {
                        if (relics[i].DuplicatesRunic) runicDup *= 2.0;
                        mMult *= relics[i].MonsterMult; mInc += relics[i].MonsterInc;
                        cMult *= relics[i].ChestMult;   cInc += relics[i].ChestInc;
                    }
                }
            }

            if (poisoned) continue;

            double monFactor = mMult * (1.0 + mInc);
            double chestFactor = cMult * (1.0 + cInc);
            for (int i = 0; i < loot.Length; i++)
            {
                if (lootHit[i]) continue;
                float dx = loot[i].X - pt.X, dy = loot[i].Y - pt.Y;
                if (dx * dx + dy * dy <= rSq)
                {
                    lootHit[i] = true;
                    var item = loot[i];
                    if (item.IsMonolith)
                        score += item.BaseWeight; // Fixed ex-valued reward (not distorted by monster/chest remnant multipliers)
                    else if (item.IsMonster)
                        score += item.BaseWeight * monFactor * (item.IsRunic ? runicDup : 1.0);
                    else
                        score += item.BaseWeight * chestFactor;
                }
            }
        }

        if (warningsHit > 0) score -= warningsHit * 1000.0;
        return score;
    }

    private static PlanResult BuildDetailed(List<NumVec2> path, Env env, int iterations, double elapsedMs, bool running)
    {
        var relicHit = new bool[env.Relics.Length];
        var lootHit = new bool[env.Loot.Length];
        var steps = new List<PlannedStep>(path.Count);
        double runningScore = 0.0, totalMonoEx = 0.0;
        bool poisoned = false;
        int totalWarn = 0;
        double mMult = 1.0, mInc = 0.0, cMult = 1.0, cInc = 0.0, runicDup = 1.0;

        for (int p = 0; p < path.Count; p++)
        {
            var pt = path[p];
            int newRel = 0, newLoot = 0, stepWarn = 0;
            double stepMonoEx = 0.0;
            var notes = new List<string>(2);

            for (int i = 0; i < env.Relics.Length; i++)
            {
                if (relicHit[i]) continue;
                float dx = env.Relics[i].X - pt.X, dy = env.Relics[i].Y - pt.Y;
                if (dx * dx + dy * dy <= env.RadiusSq)
                {
                    relicHit[i] = true;
                    if (env.Relics[i].IsWarning) { poisoned = true; stepWarn++; totalWarn++; }
                    else
                    {
                        newRel++;
                        if (env.Relics[i].DuplicatesRunic) runicDup *= 2.0;
                        mMult *= env.Relics[i].MonsterMult; mInc += env.Relics[i].MonsterInc;
                        cMult *= env.Relics[i].ChestMult;   cInc += env.Relics[i].ChestInc;
                    }
                }
            }

            double local = 0.0;
            if (!poisoned)
            {
                double monFactor = mMult * (1.0 + mInc);
                double chestFactor = cMult * (1.0 + cInc);
                for (int i = 0; i < env.Loot.Length; i++)
                {
                    if (lootHit[i]) continue;
                    float dx = env.Loot[i].X - pt.X, dy = env.Loot[i].Y - pt.Y;
                    if (dx * dx + dy * dy <= env.RadiusSq)
                    {
                        lootHit[i] = true;
                        newLoot++;
                        var item = env.Loot[i];
                        if (item.IsMonolith)
                        {
                            local += item.BaseWeight;
                            stepMonoEx += item.ValueEx;
                            totalMonoEx += item.ValueEx;
                            notes.Add(string.IsNullOrEmpty(item.Label)
                                ? $"{Math.Round(item.ValueEx)} ex Monolith"
                                : $"{Math.Round(item.ValueEx)} ex {item.Label}");
                        }
                        else if (item.IsMonster)
                            local += item.BaseWeight * monFactor * (item.IsRunic ? runicDup : 1.0);
                        else
                            local += item.BaseWeight * chestFactor;
                    }
                }
            }

            runningScore += local;
            steps.Add(new PlannedStep(p + 1, pt, env.ToWorld(pt), local, runningScore, newRel, newLoot, stepWarn,
                stepMonoEx, notes.Count > 0 ? string.Join(" + ", notes) : ""));
        }

        return new PlanResult(steps, runningScore, totalWarn, iterations, elapsedMs, running, env.Warnings, totalMonoEx);
    }

    // ── obstacle- & warning-avoiding steering + multi-goal chain seeding ─────────────────────────

    private static readonly float[] DetourAnglesDeg = { 0f, 15f, -15f, 30f, -30f, 48f, -48f, 68f, -68f, 90f, -90f };
    private static readonly float[] StepScales = { 0.94f, 0.78f, 0.62f, 0.45f };

    private static bool TryStepToward(NumVec2 cur, NumVec2 goal, Env env, out NumVec2 next)
    {
        next = cur;
        var diff = goal - cur;
        float dist = diff.Length();
        if (dist < 1f) return false;

        // If goal is directly reachable within range, try landing cleanly on or near it (avoiding warnings/walls).
        if (dist <= env.Range)
        {
            var direct = RoundPt(goal);
            if (env.IsValidPlacement(cur, direct) && !env.HitsWarning(direct))
            { next = direct; return true; }
            // Try offsetting slightly within blast radius of goal (e.g. if goal itself sits on an unwalkable prop or near a warning).
            for (int deg = 0; deg < 360; deg += 30)
            {
                var (sin, cos) = MathF.SinCos(deg * MathF.PI / 180f);
                var cand = RoundPt(new NumVec2(goal.X + cos * (env.Radius * 0.65f), goal.Y + sin * (env.Radius * 0.65f)));
                if (env.IsValidPlacement(cur, cand) && !env.HitsWarning(cand))
                { next = cand; return true; }
            }
        }

        float baseAngle = MathF.Atan2(diff.Y, diff.X);
        foreach (var scale in StepScales)
        {
            float step = MathF.Min(dist, env.Range * scale);
            if (step < 8f) continue;
            foreach (var deg in DetourAnglesDeg)
            {
                float a = baseAngle + deg * (MathF.PI / 180f);
                var (sin, cos) = MathF.SinCos(a);
                var cand = RoundPt(new NumVec2(cur.X + cos * step, cur.Y + sin * step));
                if (env.IsValidPlacement(cur, cand) && !env.HitsWarning(cand))
                {
                    next = cand;
                    return true;
                }
            }
        }
        return false;
    }

    private static List<NumVec2> BuildHighValueChainPath(Env env, Random? rng, bool randomizedOrder)
    {
        var path = new List<NumVec2>(env.MaxExplosions);
        var visited = new bool[env.HighValueGoals.Length];
        var cur = env.Start;

        int maxChains = Math.Min(env.HighValueGoals.Length, 8);
        for (int chain = 0; chain < maxChains && path.Count < env.MaxExplosions; chain++)
        {
            int rem = env.MaxExplosions - path.Count;
            // Pick next unvisited high-value goal that is realistically reachable in remaining explosives.
            int chosen = -1;
            double bestMetric = double.NegativeInfinity;
            var candidates = new List<(int idx, double metric)>();

            for (int i = 0; i < env.HighValueGoals.Length; i++)
            {
                if (visited[i]) continue;
                var g = env.HighValueGoals[i];
                // Skip if already covered by an existing point in path
                bool covered = false;
                for (int p = 0; p < path.Count; p++)
                    if (NumVec2.DistanceSquared(path[p], g.Grid) <= env.RadiusSq) { covered = true; break; }
                if (covered) { visited[i] = true; continue; }

                float dist = NumVec2.Distance(cur, g.Grid);
                int minHops = Math.Max(1, (int)MathF.Ceiling(MathF.Max(0f, dist - env.Radius) / (env.Range * 0.85f)));
                if (minHops > rem) continue;

                double metric = g.Weight / Math.Pow(minHops, 0.75);
                if (randomizedOrder && rng != null) metric *= 0.4 + rng.NextDouble() * 1.2;
                candidates.Add((i, metric));
                if (metric > bestMetric) { bestMetric = metric; chosen = i; }
            }

            if (chosen < 0) break;
            visited[chosen] = true;
            var goal = env.HighValueGoals[chosen].Grid;

            int guard = 0;
            while (path.Count < env.MaxExplosions && guard++ < rem &&
                   NumVec2.DistanceSquared(cur, goal) > env.RadiusSq)
            {
                if (!TryStepToward(cur, goal, env, out var next)) break;
                path.Add(next);
                cur = next;
            }
        }

        // Fill any remaining explosives with safe random walk steps
        var fillRng = rng ?? Random.Shared;
        while (path.Count < env.MaxExplosions)
        {
            var next = NextValidPosition(cur, cur, env.Range, env, fillRng);
            if (next is not { } point || path.Contains(point)) break;
            cur = point;
            path.Add(point);
        }
        return path;
    }

    // ── genetic operators (ported from ExpeditionIcons PathPlanner) ──────────────────────────────

    private static NumVec2 RoundPt(NumVec2 v) => new(MathF.Round(v.X), MathF.Round(v.Y));

    private static NumVec2 RandomPointInCircle(NumVec2 center, float radius, Random rng)
    {
        radius = MathF.Max(1f, radius);
        float len = MathF.Max(1f, rng.Next(2) == 0 ? radius : MathF.Max(rng.NextSingle(), rng.NextSingle()) * radius);
        float angle = rng.NextSingle() * MathF.PI * 2f;
        var (sin, cos) = MathF.SinCos(angle);
        var pt = RoundPt(new NumVec2(center.X + cos * len, center.Y + sin * len));
        while (NumVec2.DistanceSquared(pt, center) > radius * radius)
        {
            float dx = pt.X - center.X, dy = pt.Y - center.Y;
            pt = MathF.Abs(dx) > MathF.Abs(dy)
                ? new NumVec2(pt.X - MathF.Sign(dx), pt.Y)
                : new NumVec2(pt.X, pt.Y - MathF.Sign(dy));
        }
        return pt;
    }

    private static NumVec2? NextValidPosition(NumVec2 origin, NumVec2 prev, float radius, Env env, Random rng)
    {
        float r = radius;
        for (int i = 0; i < 64; i++)
        {
            var cand = RandomPointInCircle(origin, r, rng);
            if (env.IsValidPlacement(prev, cand) && !env.HitsWarning(cand)) return cand;
            r *= 0.96f;
        }
        return null;
    }

    private static List<NumVec2> BuildInitialPath(Env env, Random rng)
    {
        // When high-value goals (priced monoliths, caves, bosses) exist, seed 60% of paths via multi-goal value chains!
        if (env.HighValueGoals.Length > 0 && rng.Next(10) < 6)
            return BuildHighValueChainPath(env, rng, randomizedOrder: rng.Next(5) != 0);

        var path = new List<NumVec2>(env.MaxExplosions);
        var goodRelics = env.Relics.Where(r => !r.IsWarning).ToArray();
        if (rng.Next(2) != 0 && (goodRelics.Length > 0 || env.Loot.Length > 0))
        {
            NumVec2 goal;
            if (goodRelics.Length > 0 && (env.Loot.Length == 0 || rng.Next(3) != 0))
            {
                var r = goodRelics[rng.Next(goodRelics.Length)];
                goal = new NumVec2(r.X, r.Y);
            }
            else
            {
                var l = env.Loot[rng.Next(env.Loot.Length)];
                goal = new NumVec2(l.X, l.Y);
            }

            var cur = env.Start;
            int guard = 0;
            while (path.Count < env.MaxExplosions && guard++ < env.MaxExplosions &&
                   NumVec2.DistanceSquared(cur, goal) > env.RadiusSq)
            {
                if (!TryStepToward(cur, goal, env, out var next)) break;
                path.Add(next);
                cur = next;
            }
        }

        var pt = path.Count > 0 ? path[^1] : env.Start;
        while (path.Count < env.MaxExplosions)
        {
            var next = NextValidPosition(pt, pt, env.Range, env, rng);
            if (next is not { } point || path.Contains(point)) break;
            pt = point;
            path.Add(point);
        }
        return path;
    }

    private static List<NumVec2> Mutate(List<NumVec2> original, Env env, Random rng)
    {
        if (original.Count == 0) return BuildInitialPath(env, rng);
        var path = new List<NumVec2>(original);
        int muts = rng.Next(1, 4);
        for (int m = 0; m < muts; m++)
        {
            if (rng.Next(2) == 0 && TrySkipOrInsert(path, env, rng)) continue;
            if (rng.Next(2) == 0 && TrySwap(path, env, rng)) continue;

            int idx = rng.Next(path.Count);
            var prev = idx == 0 ? env.Start : path[idx - 1];
            var cur = path[idx];
            bool ok = false;
            NumVec2 cand = cur;
            for (int t = 0; t < 10; t++)
            {
                if (rng.Next(2) == 0)
                    cand = NextValidPosition(prev, prev, env.Range, env, rng) ?? cur;
                else
                {
                    float moveR = MathF.Max(env.Range - NumVec2.Distance(prev, cur), env.Range * 0.2f);
                    cand = NextValidPosition(cur, prev, moveR, env, rng) ?? cur;
                }
                ok = env.IsValidPlacement(prev, cand) &&
                     (idx == path.Count - 1 || env.IsValidPlacement(cand, path[idx + 1]));
                if (ok) break;
            }
            if (ok) path[idx] = cand;
        }
        return path;
    }

    private static bool TrySkipOrInsert(List<NumVec2> path, Env env, Random rng)
    {
        int inner = path.Count - 2;
        if (inner <= 0) return false;
        int offset = rng.Next(0, inner + 1);
        if (offset == inner)
        {
            int ins = rng.Next(0, inner);
            var mid = RoundPt((path[ins] + path[ins + 1]) * 0.5f);
            if (env.IsValidPlacement(path[ins], mid) && env.IsValidPlacement(mid, path[ins + 1]))
            {
                path.RemoveAt(path.Count - 1);
                path.Insert(ins + 1, mid);
                return true;
            }
            offset = 0;
        }
        for (int i = 0; i < inner; i++)
        {
            int idx = 1 + (i + offset) % inner;
            if (env.IsValidPlacement(path[idx - 1], path[idx + 1]))
            {
                path.RemoveAt(idx);
                if (NextValidPosition(path[^1], path[^1], env.Range, env, rng) is { } next) path.Add(next);
                return true;
            }
        }
        return false;
    }

    private static bool TrySwap(List<NumVec2> path, Env env, Random rng)
    {
        int inner = path.Count - 3;
        if (inner <= 0) return false;
        int offset = rng.Next(0, inner);
        for (int i = 0; i < inner; i++)
        {
            int idx = 1 + (i + offset) % inner;
            if (env.IsValidPlacement(path[idx - 1], path[idx + 1]) &&
                env.IsValidPlacement(path[idx], path[idx + 2]))
            {
                (path[idx + 1], path[idx]) = (path[idx], path[idx + 1]);
                return true;
            }
        }
        return false;
    }

    // ── public runner API ────────────────────────────────────────────────────────────────────────

    /// <summary>Evaluate a fixed sequence of explosive grid points (used by tests and manual inspection).</summary>
    public static PlanResult Evaluate(
        Poe2Expedition.Snapshot snap,
        Poe2Live.TerrainData? terrain,
        Config cfg,
        IReadOnlyList<NumVec2> points,
        float radiusOverride = 0f,
        float rangeOverride = 0f)
    {
        var env = BuildEnv(snap, terrain, cfg, points.Count, radiusOverride, rangeOverride);
        return BuildDetailed(points.ToList(), env, 0, 0, false);
    }

    /// <summary>Run the multi-threaded genetic path search asynchronously, invoking <paramref name="onBest"/>
    /// whenever a better path is discovered, and returning the final best <see cref="PlanResult"/>.</summary>
    public static async Task<PlanResult> SolveAsync(
        Poe2Expedition.Snapshot snap,
        Poe2Live.TerrainData? terrain,
        Config cfg,
        int explosivesOverride = 0,
        float radiusOverride = 0f,
        float rangeOverride = 0f,
        Action<PlanResult>? onBest = null,
        CancellationToken ct = default)
    {
        var env = BuildEnv(snap, terrain, cfg, explosivesOverride, radiusOverride, rangeOverride);
        var sw = Stopwatch.StartNew();
        int threads = Math.Clamp(cfg.SearchThreads, 1, Math.Clamp(Environment.ProcessorCount - 2, 1, 4));
        int popSize = Math.Clamp(cfg.PopulationSize, 16, 200);
        double maxSec = Math.Clamp(cfg.MaxSearchSeconds, 0.2f, 30f);

        var gate = new object();
        double globalBestScore = 0;
        List<NumVec2> globalBestPath = new();
        int totalIters = 0;
        var lastPublishMs = 0.0;

        var tasks = new Task[threads];
        for (int t = 0; t < threads; t++)
        {
            int threadIdx = t;
            int seed = HashCode.Combine(Environment.TickCount, t, snap.Targets.Count, snap.Remnants.Count);
            tasks[t] = Task.Run(() =>
            {
                var rng = new Random(seed);
                var relicHit = new bool[env.Relics.Length];
                var lootHit = new bool[env.Loot.Length];

                var batch = new List<List<NumVec2>>(popSize * 2);
                // Seed deterministic greedy high-value chain on thread 0 so top monoliths are targeted from iteration 0.
                if (threadIdx == 0 && env.HighValueGoals.Length > 0 && !ct.IsCancellationRequested)
                    batch.Add(BuildHighValueChainPath(env, rng, randomizedOrder: false));
                while (batch.Count < popSize * 2 && !ct.IsCancellationRequested && sw.Elapsed.TotalSeconds < maxSec)
                    batch.Add(BuildInitialPath(env, rng));
                if (batch.Count == 0) return;

                List<NumVec2> bestPath = batch[0];
                double bestScore = ScoreFast(bestPath, env, relicHit, lootHit);

                while (!ct.IsCancellationRequested)
                {
                    var scored = new List<(double score, List<NumVec2> path)>(batch.Count);
                    foreach (var p in batch)
                    {
                        if (ct.IsCancellationRequested) return;
                        scored.Add((ScoreFast(p, env, relicHit, lootHit), p));
                    }
                    scored.Sort((a, b) => b.score.CompareTo(a.score));

                    if (scored[0].score > bestScore)
                    {
                        bestScore = scored[0].score;
                        bestPath = scored[0].path;
                    }

                    int iters = Interlocked.Increment(ref totalIters);
                    bool shouldPublish = false;
                    List<NumVec2>? toPublish = null;
                    lock (gate)
                    {
                        if (bestScore > globalBestScore)
                        {
                            globalBestScore = bestScore;
                            globalBestPath = new List<NumVec2>(bestPath);
                            if (sw.Elapsed.TotalMilliseconds - lastPublishMs >= 150.0)
                            {
                                lastPublishMs = sw.Elapsed.TotalMilliseconds;
                                shouldPublish = true;
                                toPublish = globalBestPath;
                            }
                        }
                    }
                    if (shouldPublish && toPublish != null && onBest != null && !ct.IsCancellationRequested)
                        onBest(BuildDetailed(toPublish, env, iters, sw.Elapsed.TotalMilliseconds, running: true));
                    if (sw.Elapsed.TotalSeconds >= maxSec) break;

                    int keep = Math.Min(popSize, scored.Count);
                    int injectCount = (int)(popSize * Math.Clamp(cfg.NewRandomPathRate, 0f, 2f));
                    var nextBatch = new List<List<NumVec2>>(keep * 2 + injectCount + 1);
                    for (int pass = 0; pass < 2; pass++)
                    {
                        for (int i = 0; i < keep; i++)
                        {
                            if (ct.IsCancellationRequested || sw.Elapsed.TotalSeconds >= maxSec) break;
                            var src = scored[i].path;
                            nextBatch.Add(rng.NextDouble() <= cfg.MutateChance ? Mutate(src, env, rng) : src);
                        }
                    }
                    nextBatch.Add(bestPath);
                    for (int i = 0; i < injectCount && !ct.IsCancellationRequested && sw.Elapsed.TotalSeconds < maxSec; i++)
                        nextBatch.Add(BuildInitialPath(env, rng));
                    batch = nextBatch;
                }
            }, ct);
        }

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }

        var finalPlan = BuildDetailed(globalBestPath, env, totalIters, sw.Elapsed.TotalMilliseconds, running: false);
        if (!ct.IsCancellationRequested) onBest?.Invoke(finalPlan);
        return finalPlan;
    }
}
