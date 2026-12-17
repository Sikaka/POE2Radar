using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

public static class ExchangeGuide
{
    // Normalize both sides to the game's left:right (want:have) convention.
    public static List<ExchangeRow> Ladder(IReadOnlyList<Poe2CurrencyExchange.StockEntry> entries, bool reverse, int limit)
    {
        var rows = new List<ExchangeRow>();
        long cumulative = 0;
        foreach (var e in entries.Where(e => e.Get > 0 && e.Give > 0 && e.ListedCount > 0)
                     .OrderByDescending(e => e.Ratio).Take(Math.Clamp(limit, 1, 64)))
        {
            var (want, have) = reverse ? (e.Give, e.Get) : (e.Get, e.Give);
            cumulative += e.ListedCount;
            rows.Add(new ExchangeRow((double)want / have, e.ListedCount, cumulative,
                !reverse && rows.Count == 0, Give: have, Get: want));
        }
        return rows;
    }

    public static string Rate(ExchangeRow row) => $"{row.Get}:{row.Give}";

    public static string Summary(IReadOnlyList<ExchangeRow> sales, IReadOnlyList<ExchangeRow> bids)
    {
        if (sales.Count == 0) return "";
        var best = $"Best {Rate(sales[0])}";
        if (bids.Count == 0) return best;
        var spread = Math.Abs(bids[0].Ratio / sales[0].Ratio - 1) * 100;
        return $"{best}  ·  reverse {Rate(bids[0])}  ·  spread {spread:0.#}%";
    }

    public static string Fill(IReadOnlyList<ExchangeRow> rows, int have)
    {
        if (have <= 0 || rows.Count == 0) return "";
        long left = have, received = 0;
        foreach (var row in rows)
        {
            // Stock is in WANT units. Never promise a fraction of an orb or price the rest bucket.
            var lots = Math.Min(left / row.Give, row.Stock / row.Get);
            left -= lots * row.Give;
            received += lots * row.Get;
            if (left == 0) break;
        }
        if (received == 0) return "No whole lot at the listed rates";
        var result = $"Spend {have - left:N0} → get {received:N0}";
        return left > 0 ? $"{result}  ·  {left:N0} left" : result;
    }
}
