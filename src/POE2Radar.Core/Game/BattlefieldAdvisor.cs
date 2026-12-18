namespace POE2Radar.Core.Game;

/// <summary>
/// Pure tactical placement optimizer for the Conquerors of Wraeclast (1.0) 4-lane × 2-row battlefield.
/// Scores every (player unit, battlefield slot) pair using structured traits, tags, and resistances from
/// <c>ConquerorsTroopTypes.dat</c> and solves the assignment for the heuristic scores via bitmask DP.
/// Adapted from davidgao93/POE2Radar; the plan is advisory and never places troops.
/// </summary>
public static class BattlefieldAdvisor
{
    /// <summary>Siege weapon slot: Backline, Lane 3 (0-based lane 2, row 0 / col 1 in-game).</summary>
    public const int SiegeLane = 2;

    public enum Grade { Strong, Good, Neutral, Weak }

    public sealed record CellPlan(
        int Lane,       // 0..3 (L1 top-left -> L4 bottom-right)
        bool IsFront,   // true = Frontline (F1..F4), false = Backline (B1..B4)
        string Code,    // "F1".."F4" or "B1".."B4"
        bool IsSiege,   // reserved for Siege weapon
        Poe2Battlefield.PlayerSlot? Unit,
        double Score,
        Grade Grade,
        string Reason);

    public sealed record SlotBadge(
        Poe2Battlefield.PlayerSlot Slot,
        string TargetCode, // "F1".."F4", "B1".."B4", or "BENCH"
        Grade Grade,
        string Reason);

    public sealed record LaneEnemy(
        int Lane,
        Poe2Battlefield.EnemySquad? Front,
        Poe2Battlefield.EnemySquad? Back,
        string FrontTag,
        string BackTag);

    public sealed record Plan(
        bool SiegeReserved,
        int PlayerPower,
        int EnemyPower,
        IReadOnlyList<CellPlan> Cells,     // 8 cells: L0..L3 Back & Front
        IReadOnlyList<SlotBadge> Badges,   // 1 per player slot (1..8)
        IReadOnlyList<LaneEnemy> Enemies); // 4 lanes: L0..L3

    public static Plan Solve(Poe2Battlefield.Snapshot snap, bool reserveSiege)
    {
        var units = snap.PlayerSlots.Where(s => s.Count > 0 && s.SlotIndex is >= 1 and <= 8)
            .DistinctBy(s => s.SlotIndex).Take(8).ToList();
        var enemyFront = new Poe2Battlefield.EnemySquad?[4];
        var enemyBack = new Poe2Battlefield.EnemySquad?[4];
        foreach (var e in snap.EnemySquads)
        {
            if (e.Lane is < 0 or > 3) continue;
            if (e.IsFront) enemyFront[e.Lane] = e;
            else enemyBack[e.Lane] = e;
        }

        // Build the 8 battlefield cells (L0..L3, back + front).
        var allCells = new List<(int Lane, bool IsFront, string Code, bool IsSiege)>(8);
        for (int lane = 0; lane < 4; lane++)
        {
            bool siege = reserveSiege && lane == SiegeLane;
            allCells.Add((lane, false, $"B{lane + 1}", siege));
            allCells.Add((lane, true, $"F{lane + 1}", false));
        }

        var openCells = allCells.Where(c => !c.IsSiege).ToList();
        int m = openCells.Count; // 7 (with siege) or 8 (without siege)
        int n = units.Count;

        // Score matrix: score[cellIdx, unitIdx] + human-readable reason.
        var scores = new double[m, n];
        var reasons = new string[m, n];
        for (int ci = 0; ci < m; ci++)
        {
            var cell = openCells[ci];
            for (int ui = 0; ui < n; ui++)
            {
                var (sc, why) = ScorePlacement(units[ui], cell.Lane, cell.IsFront, enemyFront, enemyBack);
                scores[ci, ui] = sc;
                reasons[ci, ui] = why;
            }
        }

        // Exact optimal matching via bitmask DP over units (n <= 8 -> 2^8 = 256 states).
        // Each open cell can receive one unused unit or stay empty (if n < m).
        int states = 1 << n;
        var dp = new double[m + 1, states];
        var choice = new int[m + 1, states]; // -1 = leave cell empty, else unit index 0..n-1
        for (int ci = 0; ci <= m; ci++)
            for (int mask = 0; mask < states; mask++)
            {
                dp[ci, mask] = double.NegativeInfinity;
                choice[ci, mask] = -1;
            }
        dp[0, 0] = 0;

        for (int ci = 0; ci < m; ci++)
        {
            for (int mask = 0; mask < states; mask++)
            {
                double cur = dp[ci, mask];
                if (double.IsNegativeInfinity(cur)) continue;

                // Option A: leave cell empty (only needed when fewer units than cells, or strongly negative score)
                if (n < m && cur > dp[ci + 1, mask])
                {
                    dp[ci + 1, mask] = cur;
                    choice[ci + 1, mask] = -1;
                }

                // Option B: assign any unused unit ui to cell ci
                for (int ui = 0; ui < n; ui++)
                {
                    if ((mask & (1 << ui)) != 0) continue;
                    int nextMask = mask | (1 << ui);
                    double val = cur + scores[ci, ui];
                    if (val > dp[ci + 1, nextMask])
                    {
                        dp[ci + 1, nextMask] = val;
                        choice[ci + 1, nextMask] = ui;
                    }
                }
            }
        }

        // Pick best terminal mask (using min(m, n) units).
        int targetUsed = Math.Min(m, n);
        int bestMask = 0;
        double bestVal = double.NegativeInfinity;
        for (int mask = 0; mask < states; mask++)
        {
            if (System.Numerics.BitOperations.PopCount((uint)mask) != targetUsed) continue;
            if (dp[m, mask] > bestVal) { bestVal = dp[m, mask]; bestMask = mask; }
        }

        // Reconstruct assignments.
        var assignedUnit = new int[m];
        Array.Fill(assignedUnit, -1);
        int curMask = bestMask;
        for (int ci = m; ci >= 1; ci--)
        {
            int u = choice[ci, curMask];
            assignedUnit[ci - 1] = u;
            if (u >= 0) curMask &= ~(1 << u);
        }

        var unitToCell = new Dictionary<int, (string Code, Grade Grade, string Reason)>();
        var cellPlans = new List<CellPlan>(8);
        int openIdx = 0;
        foreach (var cell in allCells)
        {
            if (cell.IsSiege)
            {
                cellPlans.Add(new CellPlan(cell.Lane, cell.IsFront, cell.Code, true, null, 0, Grade.Good, "Siege slot"));
                continue;
            }
            int ui = assignedUnit[openIdx];
            if (ui >= 0)
            {
                var u = units[ui];
                var sc = scores[openIdx, ui];
                var why = reasons[openIdx, ui];
                var grade = ClassifyGrade(sc, u);
                cellPlans.Add(new CellPlan(cell.Lane, cell.IsFront, cell.Code, false, u, sc, grade, why));
                unitToCell[u.SlotIndex] = (cell.Code, grade, why);
            }
            else
            {
                cellPlans.Add(new CellPlan(cell.Lane, cell.IsFront, cell.Code, false, null, 0, Grade.Neutral, "Empty"));
            }
            openIdx++;
        }

        var badges = new List<SlotBadge>(snap.PlayerSlots.Count);
        foreach (var s in snap.PlayerSlots)
        {
            if (unitToCell.TryGetValue(s.SlotIndex, out var hit))
                badges.Add(new SlotBadge(s, hit.Code, hit.Grade, hit.Reason));
            else
                badges.Add(new SlotBadge(s, "BENCH", Grade.Weak, s.Count <= 1 ? "Low count" : "Benched"));
        }

        var enemies = new List<LaneEnemy>(4);
        for (int lane = 0; lane < 4; lane++)
            enemies.Add(new LaneEnemy(lane, enemyFront[lane], enemyBack[lane],
                ShortEnemyTag(enemyFront[lane]?.Troop), ShortEnemyTag(enemyBack[lane]?.Troop)));

        return new Plan(reserveSiege, snap.PlayerPower, snap.EnemyPower, cellPlans, badges, enemies);
    }

    private static (double score, string reason) ScorePlacement(
        Poe2Battlefield.PlayerSlot slot, int lane, bool isFront,
        Poe2Battlefield.EnemySquad?[] enemyFront, Poe2Battlefield.EnemySquad?[] enemyBack)
    {
        var t = slot.Troop;
        bool isMelee = Has(t.Tags, "Melee");
        bool isRanged = Has(t.Tags, "Ranged");
        bool isHealer = t.Description.Contains("Heals", StringComparison.OrdinalIgnoreCase)
            || Has(t.Properties, "BuffsAllies") || Has(t.Properties, "BuffAlliedLife")
            || Has(t.Properties, "MotivatingPercent") || Has(t.Properties, "AlliesIntangible");
        bool isTank = Has(t.Properties, "Sturdy") || Has(t.Properties, "BlocksRanged") || Has(t.Resistances, "PhysicalResistant");
        bool hasFire = Has(t.Properties, "DamageFire") || Has(t.Properties, "EmpowersMeleeWithFire");
        bool hasCold = Has(t.Properties, "DamageCold");
        bool hasLight = Has(t.Properties, "DamageLightning") || Has(t.Properties, "EmpowersWithLightning");
        bool hasElem = hasFire || hasCold || hasLight;
        bool breaksShield = Has(t.Properties, "ArmourBreaking");

        // Scale tactical impact modestly by unit count so a 1-unit stack doesn't steal a critical lane
        // from a 100+ unit stack, and naturally gets benched first when Siege reserves B3.
        double countWeight = Math.Clamp(Math.Log2(slot.Count + 1.0) / 6.0, 0.20, 1.35);

        double score = 0;
        var bestPos = (weight: 0.0, label: "");
        var bestNeg = (weight: 0.0, label: "");
        void Add(double delta, string label)
        {
            score += delta;
            if (delta > bestPos.weight && label.Length > 0) bestPos = (delta, label);
            if (delta < bestNeg.weight && label.Length > 0) bestNeg = (delta, label);
        }

        // 1. Role / Row placement (Frontline vs Backline)
        if (isFront)
        {
            if (isMelee && !isHealer) Add(24 * countWeight, isTank ? "Front tank" : "Front melee");
            else if (isRanged || isHealer) Add(-28, "Frail in front");
            if (isTank) Add(14 * countWeight, "Front tank");
            if (Has(t.Properties, "DazesFrontline") || Has(t.Properties, "Unstoppable")) Add(10 * countWeight, "Frontline");
        }
        else
        {
            if (isRanged || isHealer || Has(t.Properties, "TargetsBackLine")) Add(24 * countWeight, isHealer ? "Back healer" : "Back ranged");
            else if (isMelee && !Has(t.Properties, "ThrownWeapon")) Add(-18, "Melee in back");
            if (isHealer && lane is 1 or 2) Add(8 * countWeight, "Center heals"); // center lanes heal more adjacent allies
        }

        // 2. Lane matchup against Enemy Frontline & Enemy Backline
        var ef = enemyFront[lane];
        var eb = enemyBack[lane];

        void EvalEnemy(Poe2Battlefield.EnemySquad? es, double rowMult)
        {
            if (es is null || es.Count <= 0) return;
            var et = es.Troop;
            double threat = Math.Clamp(Math.Log2(es.Count + 1.0) / 8.0, 0.45, 1.5) * rowMult * countWeight;

            // Direct tag counters
            if (Has(t.Properties, "EffectiveUndead") && Has(et.Tags, "Undead")) Add(42 * threat, "vs Undead");
            if (Has(t.Properties, "EffectiveBeasts") && Has(et.Tags, "Beast")) Add(42 * threat, "vs Beasts");
            if (Has(t.Properties, "EffectiveHumans") && Has(et.Tags, "Human")) Add(34 * threat, "vs Humans");
            if (Has(t.Properties, "EffectiveLightweight") && Has(et.Tags, "Lightweight")) Add(34 * threat, "vs Light");
            if (Has(t.Properties, "EffectiveGargantuan") && Has(et.Tags, "Gargantuan")) Add(42 * threat, "vs Giant");

            // Shield / armor / magic counters
            bool eBlocksRanged = Has(et.Properties, "BlocksRanged");
            bool ePhysRes = Has(et.Resistances, "PhysicalResistant");
            bool eUnholy = Has(et.Properties, "UnholyMagic");
            bool eRanged = Has(et.Tags, "Ranged") || Has(et.Properties, "ThrownWeapon");

            if (breaksShield && (eBlocksRanged || ePhysRes)) Add(34 * threat, "Breaks armor");
            if (Has(t.Properties, "ImmunityUndeadMagic") && eUnholy) Add(36 * threat, "Anti-Unholy");
            if (Has(t.Properties, "TargetsBackLine") && !es.IsFront && (eUnholy || eRanged || Has(et.Properties, "BuffsAllies")))
                Add(28 * threat, "Snipes back");
            if (Has(t.Properties, "BlocksRanged") && isFront && eRanged) Add(24 * threat, "Blocks rng");
            if (Has(t.Properties, "DazeRanged") && eRanged) Add(24 * threat, "Dazes rng");

            // Elemental vs resistance/vulnerability
            if (hasFire && Has(et.Resistances, "FireVulnerable")) Add(28 * threat, "Fire vs weak");
            if (hasFire && Has(et.Resistances, "FireResistant")) Add(-22 * threat, "Fire resisted");
            if (hasCold && Has(et.Resistances, "ColdVulnerable")) Add(28 * threat, "Cold vs weak");
            if (hasLight && Has(et.Resistances, "LightningVulnerable")) Add(28 * threat, "Ltng vs weak");
            if (hasLight && Has(et.Resistances, "LightningResistant")) Add(-22 * threat, "Ltng resisted");
            if (hasElem && ePhysRes) Add(30 * threat, "Elem vs PhysR");

            // Physical ranged penalty into BlocksRanged / PhysicalResistant
            if (isRanged && !breaksShield && eBlocksRanged)
                Add((hasElem ? -10 : -24) * threat, "Blocked by shield");
            if (!hasElem && !breaksShield && ePhysRes)
                Add(-18 * threat, "Phys resisted");

            // Defensive tank value against heavy physical frontline
            if (isFront && Has(t.Resistances, "PhysicalResistant") && !Has(et.Properties, "DamageFire") && !Has(et.Properties, "DamageCold") && !Has(et.Properties, "DamageLightning"))
                Add(18 * threat, "Phys tank");

            // Defensive hazard: our vulnerability vs enemy elemental damage
            if (Has(t.Resistances, "FireVulnerable") && (Has(et.Properties, "DamageFire") || Has(et.Properties, "EmpowersMeleeWithFire")))
                Add(-28 * threat, "Weak to Fire!");
            if (Has(t.Resistances, "ColdVulnerable") && Has(et.Properties, "DamageCold"))
                Add(-28 * threat, "Weak to Cold!");
            if (Has(t.Resistances, "LightningVulnerable") && (Has(et.Properties, "DamageLightning") || Has(et.Properties, "EmpowersWithLightning")))
                Add(-28 * threat, "Weak to Ltng!");
        }

        // Frontline fights enemy front primarily (1.0) and faces enemy backline (0.55).
        // Backline shoots enemy front (0.75) and hits enemy backline (0.85, or 1.2 if TargetsBackLine).
        double frontMult = isFront ? 1.0 : 0.75;
        double backMult = isFront ? 0.55 : (Has(t.Properties, "TargetsBackLine") ? 1.2 : 0.85);
        EvalEnemy(ef, frontMult);
        EvalEnemy(eb, backMult);

        // Penalty for a wasted specialist counter trait (e.g. EffectiveBeasts when enemy has 0 Beasts anywhere)
        if (Has(t.Properties, "EffectiveBeasts") && !AnyEnemyTag(enemyFront, enemyBack, "Beast"))
            Add(-8, "No Beasts");

        // Slight tie-breaker for heavier stacks in higher-threat lanes
        double laneEnemyCount = (double)(ef?.Count ?? 0) + (eb?.Count ?? 0);
        if (laneEnemyCount > 0) score += Math.Log2(laneEnemyCount + 1) * countWeight * 0.8;

        string why = bestPos.weight >= 18 ? bestPos.label
                   : bestNeg.weight <= -16 ? bestNeg.label
                   : bestPos.label.Length > 0 ? bestPos.label
                   : isFront ? "Frontline" : "Backline";
        return (score, why);
    }

    private static Grade ClassifyGrade(double score, Poe2Battlefield.PlayerSlot slot)
    {
        if (slot.Count <= 1) return Grade.Weak;
        if (score >= 42) return Grade.Strong;
        if (score >= 18) return Grade.Good;
        if (score >= 0) return Grade.Neutral;
        return Grade.Weak;
    }

    private static bool AnyEnemyTag(Poe2Battlefield.EnemySquad?[] ef, Poe2Battlefield.EnemySquad?[] eb, string tag)
    {
        foreach (var e in ef) if (e != null && Has(e.Troop.Tags, tag)) return true;
        foreach (var e in eb) if (e != null && Has(e.Troop.Tags, tag)) return true;
        return false;
    }

    private static string ShortEnemyTag(Poe2Battlefield.TroopInfo? t)
    {
        if (t is null) return "";
        var parts = new List<string>(2);
        if (Has(t.Tags, "Undead")) parts.Add("Undead");
        else if (Has(t.Tags, "Beast")) parts.Add("Beast");
        else if (Has(t.Tags, "Gargantuan")) parts.Add("Giant");
        if (Has(t.Properties, "UnholyMagic")) parts.Add("Unholy");
        if (Has(t.Properties, "BlocksRanged")) parts.Add("BlkRng");
        if (Has(t.Resistances, "PhysicalResistant")) parts.Add("PhysR");
        if (Has(t.Properties, "DamageFire")) parts.Add("Fire");
        else if (Has(t.Properties, "DamageCold")) parts.Add("Cold");
        else if (Has(t.Properties, "DamageLightning")) parts.Add("Ltng");
        if (parts.Count < 2 && Has(t.Resistances, "FireVulnerable")) parts.Add("FireV");
        if (parts.Count == 0 && Has(t.Properties, "ThrownWeapon")) parts.Add("Thrown");
        if (parts.Count == 0 && Has(t.Tags, "Ranged")) parts.Add("Ranged");
        return string.Join("·", parts.Take(2));
    }

    private static bool Has(IReadOnlyList<string> list, string id)
    {
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i], id, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
