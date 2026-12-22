using POE2Radar.Overlay.Pricing;

/// <summary>In-game exchange ratios on top of poe.ninja's prices.</summary>
static class PriceBookChecks
{
    public static void Run(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "poe2radar-prices-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cache = Path.Combine(dir, "price_cache.json");
            void Ninja(double div, double chaos) => File.WriteAllText(cache, FormattableString.Invariant($$$"""
                {"Version":3,"League":"Test","FetchedUtc":"2026-12-18T12:00:00Z","ExPerDivine":{{{div}}},"ExPerChaos":{{{chaos}}},"ByArt":{},"ByName":{
                "Divine Orb":{"Name":"Divine Orb","Exalted":{{{div}}},"Quantity":9000,"Category":"Currency"},
                "Chaos Orb":{"Name":"Chaos Orb","Exalted":{{{chaos}}},"Quantity":9000,"Category":"Currency"},
                "Exalted Orb":{"Name":"Exalted Orb","Exalted":1.0001,"Quantity":9000,"Category":"Currency"},
                "Orb of Annulment":{"Name":"Orb of Annulment","Exalted":100,"Quantity":500,"Category":"Currency"},
                "Thin Rune":{"Name":"Thin Rune","Exalted":9,"Quantity":1,"Category":"Runes"},
                "Greater Exalted Orb":{"Name":"Greater Exalted Orb","Exalted":17.6,"Quantity":600,"Category":"Currency"} } }
                """));
            Ninja(300, 12);
            // What older versions saved: prices, also of the units.
            File.WriteAllText(Path.Combine(dir, "market_ratios.json"), FormattableString.Invariant($$$"""
                {"Divine Orb":{"Exalted":356,"Utc":"{{{DateTime.UtcNow:O}}}","Via":"Chaos Orb"},"Orb of Annulment":{"Ratio":0.5,"Utc":"{{{DateTime.UtcNow:O}}}","Via":"Divine Orb"}}
                """));
            var b = new PriceBook(cache, "Test");
            double Ex(string n) => b.TryByName(n)!.Value.Exalted;
            bool Near(double x, double y) => Math.Abs(x - y) < 1e-6 * y;
            check(Ex("Divine Orb") == 300 && Near(Ex("Orb of Annulment"), 150), "A saved price of a unit is dropped, a saved ratio kept");

            // Looking at the same pairs again and again must not move the units.
            for (var i = 0; i < 5; i++)
            {
                check(b.ObserveMarket("Divine Orb", "Chaos Orb", 1, 30) == null && b.ObserveMarket("Chaos Orb", "Divine Orb", 30, 1) == null
                    && b.ObserveMarket("Divine Orb", "Exalted Orb", 1, 356) == null, "A pair of units prices nothing");
                check(b.ObserveMarket("Divine Orb", "Orb of Annulment", 1, 4) == "Orb of Annulment", "The other side of a unit is priced");
            }
            check(b.Format(Ex("Divine Orb")) == "1 div" && b.Format(Ex("Chaos Orb")) == "1 c" && Near(Ex("Orb of Annulment"), 75), "One Divine is 1 div, one Chaos 1 c");

            check(b.ObserveMarket("Greater Exalted Orb", "Exalted Orb", 1, 13) != null && Near(Ex("Greater Exalted Orb"), 13), "The in-game ratio wins over poe.ninja");
            check(b.ObserveMarket("Greater Exalted Orb", "Thin Rune", 1, 2) == "Thin Rune" && Near(Ex("Greater Exalted Orb"), 13) && Near(Ex("Thin Rune"), 8.8),
                "The thin side is priced, at poe.ninja's price of the other");

            Ninja(330, 13);   // the rate moves: what was seen against Divine moves with it
            File.WriteAllText(Path.Combine(dir, "market_ratios.json"), FormattableString.Invariant($$$"""{"Orb of Annulment":{"Ratio":0.25,"Utc":"{{{DateTime.UtcNow:O}}}","Via":"Divine Orb"}}"""));
            b = new PriceBook(cache, "Test");
            check(Near(Ex("Orb of Annulment"), 82.5) && b.Format(Ex("Divine Orb")) == "1 div", "Ratios follow the current rate");
        }
        finally { Directory.Delete(dir, true); }
    }
}
