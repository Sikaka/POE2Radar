using POE2Radar.Core.Game;
using POE2Radar.Overlay.Maps;

/// <summary>Map statistics: what counts as one map, what counts as one drop, and the correlation.</summary>
static class MapStatsChecks
{
    public static void Run(Action<bool, string> check)
    {
        check(Poe2Live.PlainText("增加50%此區域找到的物品[Rarity|稀有度]") == "增加50%此區域找到的物品稀有度", "Tag with a label");
        check(Poe2Live.PlainText("50% increased [Rarity] of [Item|Items] found") == "50% increased Rarity of Items found", "Tag without a label");
        check(MapStats.Parse("增加63%本區域中金幣的掉落量") == ("增加#%本區域中金幣的掉落量", 63), "Bonus template");
        check(MapStats.Parse("區域含有祭祀神壇").Value == 1, "Bonus without a number");
        check(Math.Abs(MapStats.Spearman([1, 2, 3, 4], [10, 20, 30, 9000])!.Value - 1) < 1e-9, "Rank correlation ignores outliers");
        check(MapStats.Spearman([1, 1, 1], [1, 2, 3]) == null, "No variation, no correlation");

        var dir = Path.Combine(Path.GetTempPath(), "poe2radar-maps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            MapRunTracker New() => new(dir, n => n == "Chaos Orb" ? new MapRunTracker.Priced(n, 2, "Currency") : null);
            var t = New();
            var now = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
            string[] modsA = ["增加50%此區域找到的物品稀有度", "此區域找到的物品擁有14%更多稀有度", "增加16%怪物群大小"], modsB = ["增加10%怪物群大小"];
            var monsters = new List<MapRunTracker.Monster>(); var drops = new List<MapRunTracker.Drop>();
            void Play(nint area, string code, string[] mods, int seconds, int rarity = 29, bool complete = false)
            {
                for (var i = 0; i < seconds; i++)
                { now = now.AddSeconds(1); t.Update(now, area, code, 79, "L", 300, new Poe2Live.MapPanel("x", mods, complete), rarity, drops, monsters); }
            }
            MapRunTracker.Drop D(uint id, string name, int n, float x = 0) => new(id, name, name == "Gold", new System.Numerics.Vector2(x, x), () => n);

            for (uint i = 0; i < 30; i++) monsters.Add(new(i, 0, true));
            Play(1, "MapOasis", modsB, 1);                                   // the last area's text is still up
            for (var i = 0; i < 30; i++) monsters[i] = monsters[i] with { Alive = false };
            monsters.Add(new(99, 3, false));                                 // was dead when first seen
            drops.AddRange([D(1, "Chaos Orb", 3, 100), D(2, "Gold", 500), D(3, "Unknown Thing", 1)]);
            Play(1, "MapOasis", modsA, 40);
            drops.RemoveAt(0); Play(1, "MapOasis", modsA, 1);                // picked up…
            drops.Add(D(4, "Chaos Orb", 3, 105)); Play(1, "MapOasis", modsA, 1);   // …and thrown back
            var cur = t.Runs.Current!;
            check(cur.Mods.SequenceEqual(modsA) && cur.KillCount == 30 && cur.Gold == 500, "Bonuses, kills and gold of the running map");
            check(cur.Value == 6 && cur.Drops.Single(d => d.Name == "Chaos Orb").Count == 3, "A stack thrown back counts once");

            // Hideout and back, with a restart in between: still one map, nothing counted twice.
            Play(2, "HideoutShrine", [], 30);
            check(t.Runs.Current == null && t.Runs.Done.Count == 0, "Not over while it can be re-entered");
            t = New();
            drops.Add(D(5, "Chaos Orb", 1, 300));
            Play(3, "MapOasis", modsA, 20, 49, true);
            check(t.Runs.Current!.Value == 8 && t.Runs.Current.KillCount == 30, "Coming back goes on with the same map");
            check(t.Runs.Current.RarityMin == 29 && t.Runs.Current.RarityMax == 49 && t.Runs.Current.Rarity is > 29 and < 49, "Rarity over the whole map");

            // The same area with other bonuses is another map.
            Play(2, "HideoutShrine", [], 30);
            drops.Clear(); Play(4, "MapOasis", modsB, 10);
            check(t.Runs.Done.Count == 1 && t.Runs.Done[0] is { Complete: true, Value: 8 }, "A new map ends the last one");
            // Looked in for ten seconds, then away for good: not worth a record.
            Play(2, "HideoutShrine", [], 5); now = now.AddHours(2); Play(2, "HideoutShrine", [], 1);
            check(t.Runs.Done.Count == 1, "A glance is not a map");
            check(New().Runs.Done.Count == 1, "Finished maps are read back");
            t.Delete(t.Runs.Done[0].Id);
            check(New().Runs.Done.Count == 0, "Deleted maps stay deleted");

            var f = MapStats.Factors(cur);
            check(f[MapStats.MapRarity] == 71 && f[MapStats.PackSize] == 16 && f[MapStats.PlayerRarity] == 29, "Increased and more rarity multiply");
            var runs = Enumerable.Range(1, 20).Select(i => cur with { Mods = [$"增加{i * 10}%此區域找到的物品稀有度"], Drops = [new MapDrop("Chaos Orb", i, 2, "Currency")] }).ToList();
            var rel = MapStats.Relations(runs, "value").Single(r => r.Factor == MapStats.MapRarity);
            check(rel is { Strength: 3, Rho: 1 }, "A clear link is found");
            check(MapStats.Relations(runs.Take(5).ToList(), "value").All(r => r.Strength == 0), "Five maps prove nothing");
        }
        finally { Directory.Delete(dir, true); }
    }
}
