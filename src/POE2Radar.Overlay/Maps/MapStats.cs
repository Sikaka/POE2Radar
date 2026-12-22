using System.Globalization;
using System.Text.RegularExpressions;

namespace POE2Radar.Overlay.Maps;

/// <summary>How map bonuses and the character's rarity go together with what dropped.</summary>
public static class MapStats
{
    public const string PlayerRarity = "@playerRarity", MapRarity = "@mapRarity", PackSize = "@packSize", AreaLevel = "@level";

    /// <summary>Fewer maps than this say nothing about a bonus.</summary>
    public const int MinRuns = 10;

    /// <summary><paramref name="Rho"/> = Spearman rank correlation over all maps (a map without the bonus counts as 0).
    /// Strength: 0 too few maps, 1 no visible link, 2 maybe, 3 clear.</summary>
    public sealed record Relation(string Factor, int With, int Without, double Min, double Max, double? AvgWith, double? AvgWithout, double? Rho, int Strength);

    private static readonly Regex Number = new(@"\d+(?:\.\d+)?", RegexOptions.Compiled);

    // The two lines for each: "increased" adds up, "more" multiplies.
    private static readonly string[] RarityInc = ["增加#%此區域找到的物品稀有度", "#% increased Rarity of Items found in this Area"];
    private static readonly string[] RarityMore = ["此區域找到的物品擁有#%更多稀有度", "#% more Rarity of Items found in this Area"];
    private static readonly string[] PackInc = ["增加#%怪物群大小", "#% increased Pack Size", "#% increased Pack size"];
    private static readonly string[] PackMore = ["#%更多怪物群大小", "#% more Pack Size", "#% more Pack size"];

    /// <summary>"增加63%本區域中金幣的掉落量" → ("增加#%本區域中金幣的掉落量", 63). A line without a number counts as 1.</summary>
    public static (string Template, double Value) Parse(string line)
    {
        var m = Number.Match(line);
        return m.Success ? (Number.Replace(line, "#"), double.Parse(m.Value, CultureInfo.InvariantCulture)) : (line, 1);
    }

    /// <summary>Everything about a map that could matter, by name.</summary>
    public static Dictionary<string, double> Factors(MapRun run)
    {
        var f = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var line in run.Mods)
        {
            var (t, v) = Parse(line);
            f[t] = f.GetValueOrDefault(t) + v;
        }
        double Total(string[] inc, string[] more)
            => Math.Round(((1 + inc.Sum(k => f.GetValueOrDefault(k)) / 100) * (1 + more.Sum(k => f.GetValueOrDefault(k)) / 100) - 1) * 100, 1);
        var (rarity, pack) = (Total(RarityInc, RarityMore), Total(PackInc, PackMore));
        if (run.Mods.Length > 0) { f[MapRarity] = rarity; f[PackSize] = pack; }
        if (run.Rarity is { } r) f[PlayerRarity] = r;
        f[AreaLevel] = run.Level;
        return f;
    }

    /// <summary>The figure drops are measured by; null when the map can't tell.</summary>
    public static double? Metric(MapRun run, string metric) => metric switch
    {
        "count" => run.Drops.Sum(d => d.Count),
        "gold" => run.Gold,
        "perMin" => run.ActiveSec >= 30 ? run.Value / (run.ActiveSec / 60) : null,
        "perKill" => run.KillCount > 0 ? run.Value / run.KillCount * 100 : null,
        _ => run.Value,
    };

    public static List<Relation> Relations(IReadOnlyList<MapRun> runs, string metric)
    {
        // A map whose bonuses were never read would pass for one without any.
        var rows = runs.Where(r => r.Mods.Length > 0).Select(r => (F: Factors(r), Y: Metric(r, metric))).Where(r => r.Y != null)
            .Select(r => (r.F, Y: r.Y!.Value)).ToList();
        var result = new List<Relation>();
        foreach (var key in rows.SelectMany(r => r.F.Keys).Distinct())
        {
            // The rarity may be unread in some maps: that is unknown, not 0.
            var use = key == PlayerRarity ? rows.Where(r => r.F.ContainsKey(key)).ToList() : rows;
            var x = use.Select(r => r.F.GetValueOrDefault(key)).ToArray();
            var with = use.Where(r => r.F.GetValueOrDefault(key) != 0).ToList();
            var without = use.Where(r => r.F.GetValueOrDefault(key) == 0).ToList();
            var rho = use.Count >= MinRuns ? Spearman(x, use.Select(r => r.Y).ToArray()) : null;
            var strength = 0;
            if (rho is { } q)
            {
                var t = Math.Abs(q) >= 0.9999 ? 99 : Math.Abs(q) * Math.Sqrt((use.Count - 2) / (1 - q * q));
                // Dozens of bonuses are compared at once, so a weak link is often chance.
                strength = t >= 3.5 ? 3 : t >= 2.2 ? 2 : 1;
            }
            result.Add(new Relation(key, with.Count, without.Count, with.Count > 0 ? with.Min(r => r.F[key]) : 0, with.Count > 0 ? with.Max(r => r.F[key]) : 0,
                with.Count > 0 ? with.Average(r => r.Y) : null, without.Count > 0 ? without.Average(r => r.Y) : null, rho is { } z ? Math.Round(z, 2) : null, strength));
        }
        return result.OrderByDescending(r => r.Factor[0] == '@').ThenByDescending(r => r.Strength).ThenByDescending(r => Math.Abs(r.Rho ?? 0)).ThenByDescending(r => r.With).ToList();
    }

    /// <summary>What the dashboard shows.</summary>
    public static object View(IReadOnlyList<MapRun> runs, MapRun? current, string metric,
        Func<string, string> itemName, Func<string, string> areaName)
    {
        object One(MapRun r) => new
        {
            id = r.Id, start = r.StartUtc, minutes = Math.Round(r.ActiveSec / 60, 1), name = areaName(r.Code), level = r.Level,
            complete = r.Complete, rarity = r.Rarity, rarityMin = r.RarityMin, rarityMax = r.RarityMax, kills = r.Kills, gold = r.Gold,
            valueEx = Math.Round(r.Value, 2), valueDiv = r.ExPerDivine > 1 ? Math.Round(r.Value / r.ExPerDivine, 3) : 0,
            y = Metric(r, metric), factors = Factors(r), mods = r.Mods,
            drops = r.Drops.Select(d => new { name = itemName(d.Name), count = d.Count, ex = Math.Round(d.Ex * d.Count, 2) }),
        };
        return new { minRuns = MinRuns, current = current == null ? null : One(current), runs = runs.Select(One), relations = Relations(runs, metric) };
    }

    /// <summary>Rank correlation: one lucky divine can't decide it. Null when either side never varies.</summary>
    public static double? Spearman(double[] a, double[] b)
    {
        double[] x = Ranks(a), y = Ranks(b);
        double mx = x.Average(), my = y.Average(), sxy = 0, sxx = 0, syy = 0;
        for (var i = 0; i < x.Length; i++) { sxy += (x[i] - mx) * (y[i] - my); sxx += (x[i] - mx) * (x[i] - mx); syy += (y[i] - my) * (y[i] - my); }
        return sxx < 1e-9 || syy < 1e-9 ? null : sxy / Math.Sqrt(sxx * syy);
    }

    private static double[] Ranks(double[] v)
    {
        var order = Enumerable.Range(0, v.Length).OrderBy(i => v[i]).ToArray();
        var r = new double[v.Length];
        for (var i = 0; i < order.Length;)
        {
            var j = i;
            while (j + 1 < order.Length && v[order[j + 1]] == v[order[i]]) j++;
            for (var k = i; k <= j; k++) r[order[k]] = (i + j) / 2.0;
            i = j + 1;
        }
        return r;
    }
}
