using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Result of a price lookup. <see cref="Exalted"/> is the item's value in Exalted Orbs (PoE2's base
/// economy unit). <see cref="Quantity"/> is the listing count / trade volume — a confidence signal:
/// low-volume rows are often mislisted (a 2-listing leveling unique priced at 5000 div).
/// <see cref="Supply"/> = how many are for sale (uniques) or recently changed hands (currency-like);
/// -1 = unknown.
/// </summary>
public readonly record struct PriceResult(string Name, double Exalted, int Quantity, string Category, int Supply = -1)
{
    public bool LowConfidence(int minQty) => minQty > 0 &&
        (Supply >= 0 ? Supply < minQty : Quantity > 0 && Quantity < minQty);
    /// <summary>An asking price hardly anyone pays: fewer than <paramref name="min"/> for sale or traded.</summary>
    public bool Thin(int min) => Supply >= 0 && Supply < min;
}

/// <summary>
/// Centralized price source, ported in spirit from the user's PoE1 NinjaPriceService and built around
/// the live <b>poe.ninja</b> PoE2 economy API (the gold-standard source, estimated off the official trade
/// API). Fetches the current league's currency-like + unique prices, converts everything to Exalted, and
/// indexes them by normalized name AND by 2D-art basename (the bridge to in-game item reads: a dropped
/// item's RenderItem .dds basename equals poe.ninja's icon basename), caches to disk, and refreshes on a
/// TTL. Reads are lock-free off volatile snapshots; the whole index is swapped atomically.
///
/// <para>Two poe.ninja endpoints, both returning all rows in one (un-paginated) response:</para>
/// <list type="bullet">
///   <item><b>exchange</b> (<c>.../exchange/current/overview?type=…</c>) — fungible/currency-like rows.
///   <c>items[]</c> maps id→name/image, <c>lines[]</c> carries the price; joined by id.</item>
///   <item><b>stash item</b> (<c>.../stash/current/item/overview?type=Unique…</c>) — uniques, with
///   name/icon/price/listingCount all inline on each <c>lines[]</c> row.</item>
/// </list>
///
/// <para>Each overview expresses <c>primaryValue</c> in its own <c>core.primary</c> currency. The
/// exchange rates give units of each listed currency per primary unit. The primary itself has rate 1.</para>
///
/// <para>Resolve the game's league name against poe.ninja's economy league list, and use that
/// endpoint's league ID for overviews.</para>
///
/// <para>This is the recyclable data source: ground-loot valuation, runeforge rewards, expedition choices,
/// ritual/vendor overlays all consume <see cref="TryByArt"/> / <see cref="TryByName"/>.</para>
/// </summary>
public sealed class PriceBook
{
    // poe.ninja "stash item" overview types (icon → art basename + price inline per line). Mostly
    // uniques, plus PrecursorTablets (the atlas/tower tablets — Overseer/Breach/Ritual/… Tablet), which
    // share this endpoint's shape rather than the exchange one.
    private static readonly string[] UniqueTypes =
        { "UniqueWeapons", "UniqueArmours", "UniqueAccessories", "UniqueFlasks", "UniqueJewels",
          "UniqueCharms", "UniqueSanctumRelics", "UniqueTablets", "PrecursorTablets" };

    // poe.ninja "exchange" currency-like types. Superset of the old poe2scout set — includes
    // SoulCores (poe2scout's "ultimatum"), UncutGems (Uncut Skill/Spirit/Support Gem by level) and
    // LineageSupportGems (named, tradeable). NOTE: individual CUT active skill gems (e.g. "Rain of
    // Blades") are not a traded market on poe.ninja or anywhere — only UncutGems carry a value.
    // "Verisium" is the Expedition-2 / rune-crafting currency family (Runes of Aldur): the Alloys
    // (Mystic/Prismatic/Swift/Runic/… Alloy), Verisium, Starlit Ores, and Crests — the runeforge reward
    // pool. Without it those rewards have no price and draw no overlay label.
    private static readonly string[] ExchangeTypes =
        { "Currency", "Forgemarks", "Runes", "Fragments", "Essences", "Expedition", "Verisium", "Breach", "Ritual",
          "Delirium", "UncutGems", "Abyss", "SoulCores", "LineageSupportGems", "Idols" };

    private const string NinjaExchange = "https://poe.ninja/poe2/api/economy/exchange/current/overview";
    private const string NinjaStashItem = "https://poe.ninja/poe2/api/economy/stash/current/item/overview";
    private const int CacheVersion = 3;

    private static readonly HttpClient Http = CreateHttp();
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _cachePath;
    private readonly object _gate = new();

    // Atomically-swapped snapshots (volatile; lock-free reads on the tick/render thread).
    private volatile Dictionary<string, PricedItem> _byArt = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, PricedItem> _byName = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _fetching;
    private DateTime _lastFetchUtc = DateTime.MinValue;
    private DateTime _lastAttemptUtc = DateTime.MinValue;
    private string _league = "";
    private string? _leagueOverride;
    private volatile string? _detectedLeague; // league name read from game memory (Poe2Live.LeagueName)

    public double ExPerDivine { get; private set; } = 1;
    public double ExPerChaos { get; private set; } = 1;
    public bool IsLoaded => _byName.Count > 0 || _byArt.Count > 0;
    public int ItemCount => _byArt.Count + _byName.Count;
    public string League => _league;
    public string Status { get; private set; } = "not started";
    public DateTime LastFetchUtc => _lastFetchUtc;
    public int RefreshIntervalMinutes { get; set; } = 30;

    private sealed record PricedItem(string Name, double Exalted, int Quantity, string Category, int Supply = -1);

    public PriceBook(string cachePath, string? leagueOverride = null)
    {
        _cachePath = cachePath;
        _leagueOverride = string.IsNullOrWhiteSpace(leagueOverride) ? null : leagueOverride.Trim();
        TryLoadCache();
        LoadMarket();
    }

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("POE2Radar-PriceBook");
        return c;
    }

    /// <summary>Set/clear a manual league (e.g. from settings); triggers a refresh if it changed.</summary>
    public void SetLeagueOverride(string? league)
    {
        var v = string.IsNullOrWhiteSpace(league) ? null : league.Trim();
        if (v == _leagueOverride) return;
        _leagueOverride = v;
        _lastFetchUtc = DateTime.MinValue; // force the next RefreshIfDue to re-fetch
        _lastAttemptUtc = DateTime.MinValue;
    }

    /// <summary>Report the league read from game memory (Poe2Live.LeagueName, e.g. "HC Runes of Aldur").
    /// When no manual override is set, this is what we price against — it disambiguates the softcore vs
    /// hardcore league that poe2scout reports both as current. Triggers a re-fetch when it changes.</summary>
    public void SetDetectedLeague(string? league)
    {
        var v = string.IsNullOrWhiteSpace(league) ? null : league.Trim();
        if (v == _detectedLeague) return;
        _detectedLeague = v;
        if (_leagueOverride == null)
        {
            _lastFetchUtc = DateTime.MinValue;
            _lastAttemptUtc = DateTime.MinValue;
        }
    }

    /// <summary>Call periodically (cheap when not due). Kicks a background fetch when stale and not already running.</summary>
    public void RefreshIfDue()
    {
        StartFetch(force: false);
    }

    public void ForceRefresh()
    {
        StartFetch(force: true);
    }

    private void StartFetch(bool force)
    {
        lock (_gate)
        {
            if (_fetching) return;
            var now = DateTime.UtcNow;
            if (!force && (now - _lastFetchUtc < TimeSpan.FromMinutes(RefreshIntervalMinutes) ||
                           now - _lastAttemptUtc < TimeSpan.FromMinutes(5))) return;
            _lastAttemptUtc = now;
            _fetching = true;
        }
        _ = Task.Run(FetchAsync);
    }

    /// <summary>Look up a unique by its 2D-art basename (e.g. "Earthbound") — the in-game item read key.</summary>
    public PriceResult? TryByArt(string? artBasename, string? baseType = null)
    {
        if (string.IsNullOrWhiteSpace(artBasename)) return null;
        return Lookup(_byArt, artBasename.Trim(), baseType);
    }

    /// <summary>Look up any priced item (unique or currency) by display name. A fresh in-game market ratio
    /// (<see cref="ObserveMarket"/>) wins over poe.ninja's value for the same item.</summary>
    public PriceResult? TryByName(string? name, string? baseType = null)
    {
        if (ResolveKey(name) is not { } key || Lookup(_byName, key, baseType) is not { } r) return null;
        return _market.TryGetValue(key, out var m) && DateTime.UtcNow - m.Utc < MarketTtl && NinjaValue(m.Via) is > 0 and var via
            ? r with { Exalted = m.Ratio * via } : r;
    }

    /// <summary>The <see cref="_byName"/> key for a display name. poe.ninja names are English; a Traditional-
    /// Chinese client reads zh-TW item names from memory, so fall back to the official zh-TW → English name
    /// map (GameLocale; independent of the display language).</summary>
    private string? ResolveKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var k = Normalize(ToEnglish(name));
        return _byName.ContainsKey(k) ? k : null;
    }

    // poe.ninja names are English. A Traditional-Chinese client reads zh-TW names from memory: the bundled
    // alias table first, then the official zh-TW → English client data (GameLocale; independent of the
    // display language).
    private static string ToEnglish(string name)
    {
        var en = LocalizedItemNames.ToEnglish(name);
        return en != name.Trim() ? en : GameLocale.ItemNameToEnglish(name) ?? en;
    }

    // Entries for known base variants live in the same immutable index as their ordinary keys.
    // A separator outside item names avoids collisions and keeps cache serialization straightforward.
    private static string VariantKey(string key, string baseType) => key + '\u001f' + ToEnglish(baseType);

    private static PriceResult? Lookup(Dictionary<string, PricedItem> index, string key, string? baseType)
    {
        if (!string.IsNullOrWhiteSpace(baseType) && index.TryGetValue(VariantKey(key, baseType), out var exact))
            return new PriceResult(exact.Name, exact.Exalted, exact.Quantity, exact.Category, exact.Supply);
        return index.TryGetValue(key, out var item)
            ? new PriceResult(item.Name, item.Exalted, item.Quantity, item.Category, item.Supply) : null;
    }

    // ── in-game market ratios ─────────────────────────────────────────────────
    // poe.ninja lags the in-game Currency Exchange (seen: Greater Exalted 17.6 ex on ninja vs 1:13 in game).
    // Every pair the player opens in the exchange gives the game's own market ratio; it overrides ninja for
    // MarketTtl. Persisted next to the price cache so it survives restarts.
    // Only the ratio is kept: it is turned into Exalted at the other item's poe.ninja price when asked for, never at
    // another observed price. Divine and Chaos are the units prices are shown in, so they are never observed: they once
    // repriced each other on every look, and one Divine ended up worth 1.13 div.
    private static readonly TimeSpan MarketTtl = TimeSpan.FromHours(12);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MarketObs> _market = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>One item trades for <c>Ratio</c> of <c>Via</c>. Entries of older files have no ratio and are dropped on load.</summary>
    private sealed record MarketObs(double Ratio, DateTime Utc, string? Via = null);
    private string MarketPath => Path.Combine(Path.GetDirectoryName(_cachePath) ?? ".", "market_ratios.json");
    private DateTime _marketSavedUtc;

    /// <summary>Record the exchange's market ratio for a pair: <paramref name="wantQty"/> of the WANT item
    /// trades for <paramref name="haveQty"/> of the HAVE item. Returns the name of the item it prices, or null
    /// when it prices none (both sides are Exalted, Divine or Chaos, or a side is unknown).</summary>
    public string? ObserveMarket(string wantName, string haveName, double wantQty, double haveQty)
    {
        if (!(wantQty > 0) || !(haveQty > 0)) return null;
        var wantKey = ResolveKey(wantName);
        var haveKey = ResolveKey(haveName);
        if (wantKey == null || haveKey == null || string.Equals(wantKey, haveKey, StringComparison.OrdinalIgnoreCase)) return null;

        // The unit side is the anchor; otherwise the more traded side is: its price is the reliable one
        // (a thin Greater Chaos price once made Chaos 3.5 ex, not 5.8).
        bool wantUnit = IsUnit(wantKey), haveUnit = IsUnit(haveKey);
        if (wantUnit && haveUnit) return null;
        var priceWant = haveUnit || !wantUnit && _byName[haveKey].Quantity >= _byName[wantKey].Quantity;
        var (target, via, ratio) = priceWant ? (wantKey, haveKey, haveQty / wantQty) : (haveKey, wantKey, wantQty / haveQty);
        if (!double.IsFinite(ratio) || ratio <= 0) return null;

        var now = DateTime.UtcNow;
        _market[target] = new MarketObs(ratio, now, via);
        if (now - _marketSavedUtc > TimeSpan.FromSeconds(30)) { _marketSavedUtc = now; SaveMarket(); }
        return _byName.TryGetValue(target, out var p) ? p.Name : target;
    }

    private static bool IsExalted(string key) => string.Equals(key, "Exalted Orb", StringComparison.OrdinalIgnoreCase);
    private static bool IsUnit(string key) => IsExalted(key) || string.Equals(key, "Divine Orb", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "Chaos Orb", StringComparison.OrdinalIgnoreCase);

    private double NinjaValue(string? key) => key == null ? 0 : IsExalted(key) ? 1 : _byName.TryGetValue(key, out var p) ? p.Exalted : 0;

    private void LoadMarket()
    {
        try
        {
            if (!File.Exists(MarketPath)) return;
            var d = JsonSerializer.Deserialize<Dictionary<string, MarketObs>>(File.ReadAllText(MarketPath), Json);
            if (d == null) return;
            foreach (var (k, v) in d)
                if (v.Via != null && v.Ratio > 0 && !IsUnit(k) && DateTime.UtcNow - v.Utc < MarketTtl) _market[k] = v;
        }
        catch { }
    }

    private void SaveMarket()
    {
        try
        {
            var dir = Path.GetDirectoryName(MarketPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(MarketPath, JsonSerializer.Serialize(new Dictionary<string, MarketObs>(_market), Json));
        }
        catch { }
    }

    /// <summary>Convert an Exalted value to a short display string: Divine from one Divine up, Chaos below
    /// (Exalted are too cheap to count in). Exalted only until the market rates are known.</summary>
    public string Format(double ex) => Format(ex, ExPerDivine, ExPerChaos);

    public static string Format(double ex, double exPerDivine, double exPerChaos)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (exPerDivine > 1 && ex >= exPerDivine) return (ex / exPerDivine).ToString("0.##", inv) + " div";
        if (exPerChaos > 1)
        {
            var c = ex / exPerChaos;
            // under a hundredth of a Chaos the Exalted figure still says something
            if (c >= 0.005) return c.ToString(c >= 10 ? "0" : c >= 1 ? "0.#" : "0.##", inv) + " c";
        }
        return ex.ToString("0.##", inv) + " ex";
    }

    // ── fetch ────────────────────────────────────────────────────────────────

    private async Task FetchAsync()
    {
        try
        {
            Status = "fetching…";
            var league = await ResolveLeagueAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(league)) { Status = "no league"; return; }
            var lg = Uri.EscapeDataString(league);

            var byArt = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);
            var byName = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);

            double? exPerDivine = null;
            double? exPerChaos = null;
            foreach (var type in ExchangeTypes)
            {
                var core = await FetchExchangeAsync(lg, type, byArt, byName).ConfigureAwait(false);
                exPerDivine ??= core?.ExaltedPer("divine");
                exPerChaos ??= core?.ExaltedPer("chaos");
            }
            foreach (var type in UniqueTypes)
            {
                var core = await FetchUniquesAsync(lg, type, byArt, byName).ConfigureAwait(false);
                exPerDivine ??= core?.ExaltedPer("divine");
                exPerChaos ??= core?.ExaltedPer("chaos");
            }

            if (byArt.Count == 0 && byName.Count == 0) { Status = "fetch returned no rows"; return; }

            _byArt = byArt;
            _byName = byName;
            _league = league;
            ExPerDivine = exPerDivine ?? 1;
            ExPerChaos = exPerChaos ?? 1;
            _lastFetchUtc = DateTime.UtcNow;
            Status = $"loaded {byName.Count} by name + {byArt.Count} by art for '{league}'";
            SaveCache();
        }
        catch (Exception ex) { Status = $"fetch failed: {ex.Message}"; }
        finally { _fetching = false; }
    }

    /// <summary>Resolve the configured or detected league to an economy ID. If the game has
    /// supplied neither, poe.ninja lists the active challenge league first.</summary>
    private async Task<string> ResolveLeagueAsync()
    {
        if (_leagueOverride != null) return _leagueOverride;
        var detected = _detectedLeague;
        List<NinjaLeague> leagues;
        try
        {
            var json = await Http.GetStringAsync("https://poe.ninja/poe2/api/economy/leagues").ConfigureAwait(false);
            leagues = JsonSerializer.Deserialize<List<NinjaLeague>>(json, Json) ?? new();
        }
        catch
        {
            return detected ?? ""; // list unreachable — trust the in-game string (already poe.ninja-shaped)
        }

        if (detected != null)
        {
            var match = leagues.FirstOrDefault(l => string.Equals(l.Id, detected, StringComparison.OrdinalIgnoreCase) ||
                                                     string.Equals(l.Name, detected, StringComparison.OrdinalIgnoreCase));
            return match?.Id ?? detected;
        }

        return leagues.FirstOrDefault()?.Id ?? "";
    }

    private async Task<NinjaCore?> FetchExchangeAsync(string leagueEscaped, string type,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName)
    {
        try
        {
            var url = $"{NinjaExchange}?league={leagueEscaped}&type={type}";
            var data = JsonSerializer.Deserialize<NinjaOverview>(await Http.GetStringAsync(url).ConfigureAwait(false), Json);
            if (data?.Lines == null || data.Core?.ExaltedPerPrimary is not double rate) return null;

            // items[] maps id → name/image; join the priced lines[] to it by id.
            var meta = new Dictionary<string, NinjaItem>(StringComparer.Ordinal);
            if (data.Items != null)
                foreach (var it in data.Items)
                    if (!string.IsNullOrEmpty(it.Id)) meta[it.Id] = it;

            foreach (var ln in data.Lines)
            {
                if (ln.Id.ValueKind != JsonValueKind.String) continue; // exchange ids are strings
                var id = ln.Id.GetString();
                if (string.IsNullOrEmpty(id) || !meta.TryGetValue(id, out var m)) continue;
                if (string.IsNullOrWhiteSpace(m.Name) || ln.PrimaryValue <= 0) continue;
                var ex = ln.PrimaryValue * rate;
                var qty = (int)Math.Clamp(ln.VolumePrimaryValue ?? 0, 0, int.MaxValue);
                // Volume is a value in Divines, so a cheap rune's rounds to 0: units traded is the real signal.
                var units = ln.VolumePrimaryValue is { } vol ? (int)Math.Clamp(Math.Round(vol / ln.PrimaryValue), 0, int.MaxValue) : -1;
                var item = new PricedItem(m.Name.Trim(), ex, qty, type, units);
                Upsert(byName, Normalize(m.Name), item);
                var art = ArtBasenameFromIcon(m.Image);
                if (art != null) Upsert(byArt, art, item, preferVolume: true);
            }
            return data.Core;
        }
        catch { return null; } // Categories can be unavailable in some leagues.
    }

    private async Task<NinjaCore?> FetchUniquesAsync(string leagueEscaped, string type,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName)
    {
        try
        {
            var url = $"{NinjaStashItem}?league={leagueEscaped}&type={type}";
            var data = JsonSerializer.Deserialize<NinjaOverview>(await Http.GetStringAsync(url).ConfigureAwait(false), Json);
            if (data?.Lines == null || data.Core?.ExaltedPerPrimary is not double rate) return null;

            foreach (var ln in data.Lines)
            {
                if (string.IsNullOrWhiteSpace(ln.Name) || ln.PrimaryValue <= 0) continue;
                var ex = ln.PrimaryValue * rate;
                var item = new PricedItem(ln.Name.Trim(), ex, ln.ListingCount ?? 0, type, ln.ListingCount ?? -1);
                // Variants share a name (rolls, corruption): the one most people sell is the likely one, not the dearest.
                var key = Normalize(ln.Name);
                Upsert(byName, key, item, preferVolume: true);
                if (!string.IsNullOrWhiteSpace(ln.BaseType)) Upsert(byName, VariantKey(key, ln.BaseType), item, preferVolume: true);
                var art = ArtBasenameFromIcon(ln.Icon);
                if (art != null)
                {
                    Upsert(byArt, art, item, preferVolume: true);
                    if (!string.IsNullOrWhiteSpace(ln.BaseType)) Upsert(byArt, VariantKey(art, ln.BaseType), item, preferVolume: true);
                }
            }
            return data.Core;
        }
        catch { return null; }
    }

    /// <summary>Insert/replace on a key collision. For uniques the common listing wins. By ART,
    /// currency TIERS share one icon (Exalted/Greater/Perfect Exalted → same "CurrencyAddModToRare" art),
    /// so keeping the most VALUABLE made every plain Exalted inherit Perfect Exalted's price — instead keep
    /// the MOST-TRADED listing (<paramref name="preferVolume"/>), which is the common drop.</summary>
    private static void Upsert(Dictionary<string, PricedItem> map, string key, PricedItem item, bool preferVolume = false)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (!map.TryGetValue(key, out var cur)) { map[key] = item; return; }
        var replace = preferVolume
            ? item.Quantity > cur.Quantity || (item.Quantity == cur.Quantity && item.Exalted > cur.Exalted)
            : item.Exalted > cur.Exalted;
        if (replace) map[key] = item;
    }

    /// <summary>poe.ninja icon → basename. ".../<hash>/Earthbound.png" → "Earthbound" (handles both the
    /// absolute web.poecdn.com unique icons and the relative "/gen/image/.../X.png" currency images).</summary>
    private static string? ArtBasenameFromIcon(string? iconUrl)
    {
        if (string.IsNullOrWhiteSpace(iconUrl)) return null;
        var noQuery = iconUrl.Split('?')[0];
        var seg = noQuery.Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(seg)) return null;
        var dot = seg.LastIndexOf('.');
        var name = dot > 0 ? seg[..dot] : seg;
        return name.Length >= 2 ? name : null;
    }

    private static string Normalize(string s) => s.Trim();

    // ── disk cache ─────────────────────────────────────────────────────────────

    private sealed class CacheDto
    {
        public int Version { get; set; }
        public string League { get; set; } = "";
        public DateTime FetchedUtc { get; set; }
        public double ExPerDivine { get; set; }
        public double ExPerChaos { get; set; }
        public Dictionary<string, PricedItem> ByArt { get; set; } = new();
        public Dictionary<string, PricedItem> ByName { get; set; } = new();
    }

    private void TryLoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) { Status = "no cache; will fetch"; return; }
            var dto = JsonSerializer.Deserialize<CacheDto>(File.ReadAllText(_cachePath), Json);
            if (dto is null || dto.Version is < 1 or > CacheVersion)
            {
                Status = "outdated price cache; will fetch";
                return;
            }
            // Honor a configured league: a cache for a different league shouldn't be used.
            if (_leagueOverride != null && !string.Equals(dto.League, _leagueOverride, StringComparison.OrdinalIgnoreCase)) return;
            _byArt = new Dictionary<string, PricedItem>(dto.ByArt, StringComparer.OrdinalIgnoreCase);
            _byName = new Dictionary<string, PricedItem>(dto.ByName, StringComparer.OrdinalIgnoreCase);
            _league = dto.League;
            _lastFetchUtc = dto.Version == CacheVersion ? dto.FetchedUtc : DateTime.MinValue;
            if (dto.ExPerDivine > 0) ExPerDivine = dto.ExPerDivine;
            if (dto.ExPerChaos > 0) ExPerChaos = dto.ExPerChaos;
            Status = $"cache: {ItemCount} entries for '{_league}'";
        }
        catch (Exception ex) { Status = $"cache load failed: {ex.Message}"; }
    }

    private void SaveCache()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new CacheDto
            {
                Version = CacheVersion, League = _league, FetchedUtc = _lastFetchUtc,
                ExPerDivine = ExPerDivine, ExPerChaos = ExPerChaos,
                ByArt = new(_byArt), ByName = new(_byName),
            };
            File.WriteAllText(_cachePath, JsonSerializer.Serialize(dto, Json));
        }
        catch { }
    }

    // ── DTOs ─────────────────────────────────────────────────────────────────────

    private sealed class NinjaLeague
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    // poe.ninja overview (both exchange + stash item share this shape).
    private sealed class NinjaOverview
    {
        public NinjaCore? Core { get; set; }
        public List<NinjaLine>? Lines { get; set; }
        public List<NinjaItem>? Items { get; set; }   // exchange only (id→name/image); empty for uniques
    }
    private sealed class NinjaCore
    {
        public Dictionary<string, double>? Rates { get; set; }   // Units per primary currency.
        public string? Primary { get; set; }
        public double? ExaltedPerPrimary => UnitsPerPrimary("exalted");

        public double? ExaltedPer(string currency) => ExaltedPerPrimary / UnitsPerPrimary(currency);

        private double? UnitsPerPrimary(string currency)
        {
            if (string.IsNullOrWhiteSpace(Primary)) return null;
            if (string.Equals(Primary, currency, StringComparison.OrdinalIgnoreCase)) return 1;
            return Rates != null && Rates.TryGetValue(currency, out var rate) && double.IsFinite(rate) && rate > 0
                ? rate : null;
        }
    }
    private sealed class NinjaItem
    {
        public string Id { get; set; } = "";       // string id ("exalted", "divine", …) on exchange
        public string Name { get; set; } = "";
        public string? Image { get; set; }
    }
    private sealed class NinjaLine
    {
        // id is a string on the exchange endpoint and a number on the uniques endpoint — read raw and
        // branch on ValueKind (uniques carry name/icon inline so their id is unused).
        public JsonElement Id { get; set; }
        public string? Name { get; set; }            // uniques: display name
        public string? BaseType { get; set; }        // uniques: base item variant
        public string? Icon { get; set; }            // uniques: absolute art url
        public double PrimaryValue { get; set; }     // Value in the overview's primary currency.
        public double? VolumePrimaryValue { get; set; } // exchange: trade volume (confidence)
        public int? ListingCount { get; set; }       // uniques: listing count (confidence)
    }
}
