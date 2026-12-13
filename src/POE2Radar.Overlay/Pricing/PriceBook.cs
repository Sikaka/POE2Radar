using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Result of a price lookup. <see cref="Exalted"/> is the item's value in Exalted Orbs (PoE2's base
/// economy unit). <see cref="Quantity"/> is the listing count / trade volume — a confidence signal:
/// low-volume rows are often mislisted (a 2-listing leveling unique priced at 5000 div).
/// </summary>
public readonly record struct PriceResult(string Name, double Exalted, int Quantity, string Category, string? BaseType = null)
{
    public bool LowConfidence(int minQty) => Quantity < minQty;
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
/// <para>Price unit: every line's <c>primaryValue</c> is in <b>Divine Orbs</b> (validated against known
/// anchors — Divine=1, Exalted≈0.0066, and the dirt-cheap unique floor ≈0.0017 div), and
/// <c>core.rates.exalted</c> is Exalted-per-Divine, so <c>ex = primaryValue × rates.exalted</c> uniformly.</para>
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
          "UniqueTablets", "PrecursorTablets" };

    // poe.ninja "exchange" currency-like types. Superset of the old poe2scout set — includes
    // SoulCores (poe2scout's "ultimatum"), UncutGems (Uncut Skill/Spirit/Support Gem by level) and
    // LineageSupportGems (named, tradeable). NOTE: individual CUT active skill gems (e.g. "Rain of
    // Blades") are not a traded market on poe.ninja or anywhere — only UncutGems carry a value.
    // "Verisium" is the Expedition-2 / rune-crafting currency family (Runes of Aldur): the Alloys
    // (Mystic/Prismatic/Swift/Runic/… Alloy), Verisium, Starlit Ores, and Crests — the runeforge reward
    // pool. Without it those rewards have no price and draw no overlay label.
    private static readonly string[] ExchangeTypes =
        { "Currency", "Runes", "Fragments", "Essences", "Expedition", "Verisium", "Breach", "Ritual",
          "Delirium", "UncutGems", "Abyss", "SoulCores", "LineageSupportGems", "Idols" };

    private const string NinjaExchange = "https://poe.ninja/poe2/api/economy/exchange/current/overview";
    private const string NinjaStashItem = "https://poe.ninja/poe2/api/economy/stash/current/item/overview";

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
    private volatile Dictionary<string, PricedItem> _byArtAndBase = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, PricedItem> _byNameAndBase = new(StringComparer.OrdinalIgnoreCase);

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
    public int RefreshIntervalMinutes { get; set; } = 15;

    private sealed record PricedItem(string Name, double Exalted, int Quantity, string Category, string? BaseType = null);

    public PriceBook(string cachePath, string? leagueOverride = null)
    {
        _cachePath = cachePath;
        _leagueOverride = string.IsNullOrWhiteSpace(leagueOverride) ? null : leagueOverride.Trim();
        TryLoadCache();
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

    /// <summary>Composite lookup key pairing a primary identifier (item name or 2D-art basename) with its
    /// base type so variant uniques (e.g. Runemastered/Runeforged vs base) stay distinct.</summary>
    public static string CompositeKey(string primary, string baseType) => $"{primary.Trim()}|{baseType.Trim()}";

    /// <summary>
    /// Convert a poe.ninja stash unique primaryValue (in Divine Orbs) to Exalted Orbs.
    /// Sub-divine uniques were converted into Divine by poe.ninja using that stash snapshot's own
    /// core.rates.exalted, so multiplying back by snapshotExPerDiv avoids inflating them when the live
    /// exchange rate diverges; uniques priced at &gt;= 1 Divine stay anchored to liveExPerDiv so
    /// Format() preserves their Divine price accurately.
    /// </summary>
    public static double ConvertUniquePrimaryToExalted(double primaryValue, double snapshotExPerDiv, double liveExPerDiv)
    {
        if (primaryValue <= 0) return 0;
        var rate = primaryValue >= 1.0
            ? (liveExPerDiv > 0 ? liveExPerDiv : snapshotExPerDiv)
            : (snapshotExPerDiv > 0 ? snapshotExPerDiv : liveExPerDiv);
        return rate > 0 ? primaryValue * rate : 0;
    }

    /// <summary>Look up a unique by its 2D-art basename (e.g. "Earthbound") and optional base type.</summary>
    public PriceResult? TryByArt(string? artBasename, string? baseType = null)
    {
        if (string.IsNullOrWhiteSpace(artBasename)) return null;
        var art = artBasename.Trim();
        if (!string.IsNullOrWhiteSpace(baseType)
            && _byArtAndBase.TryGetValue(CompositeKey(art, baseType), out var exact))
            return new PriceResult(exact.Name, exact.Exalted, exact.Quantity, exact.Category, exact.BaseType);
        return _byArt.TryGetValue(art, out var p)
            ? new PriceResult(p.Name, p.Exalted, p.Quantity, p.Category, p.BaseType) : null;
    }

    /// <summary>Look up any priced item (unique or currency) by display name and optional base type.</summary>
    public PriceResult? TryByName(string? name, string? baseType = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var norm = Normalize(name);
        if (!string.IsNullOrWhiteSpace(baseType)
            && _byNameAndBase.TryGetValue(CompositeKey(norm, baseType), out var exact))
            return new PriceResult(exact.Name, exact.Exalted, exact.Quantity, exact.Category, exact.BaseType);
        return _byName.TryGetValue(norm, out var p)
            ? new PriceResult(p.Name, p.Exalted, p.Quantity, p.Category, p.BaseType) : null;
    }

    /// <summary>Override live Exalted conversion anchors directly (useful in deterministic tests).</summary>
    public void SetRates(double exPerDivine, double exPerChaos)
    {
        if (exPerDivine > 0) ExPerDivine = exPerDivine;
        if (exPerChaos > 0) ExPerChaos = exPerChaos;
    }

    private static readonly Dictionary<string, string> TradeCurrencyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alch"]            = "Orb of Alchemy",
        ["regal"]           = "Regal Orb",
        ["vaal"]            = "Vaal Orb",
        ["aug"]             = "Orb of Augmentation",
        ["transmute"]       = "Orb of Transmutation",
        ["chance"]          = "Orb of Chance",
        ["annul"]           = "Orb of Annulment",
        ["mirror"]          = "Mirror of Kalandra",
        ["gcp"]             = "Gemcutter's Prism",
        ["bauble"]          = "Glassblower's Bauble",
        ["artificer"]       = "Artificer's Orb",
        ["artificers"]      = "Artificer's Orb",
        ["greater-exalted"] = "Greater Exalted Orb",
        ["perfect-exalted"] = "Perfect Exalted Orb",
        ["greater-chaos"]   = "Greater Chaos Orb",
        ["perfect-chaos"]   = "Perfect Chaos Orb",
        ["fracturing"]      = "Fracturing Orb",
        ["wisdom"]          = "Scroll of Wisdom",
    };

    /// <summary>Convert a GGG trade2 currency identifier (e.g. "chaos", "divine", "alch") to Exalted Orbs.</summary>
    public bool TryCurrencyToExalted(string? tradeCurrencyId, out double exPerUnit)
    {
        exPerUnit = 0;
        if (string.IsNullOrWhiteSpace(tradeCurrencyId)) return false;
        var key = tradeCurrencyId.Trim().ToLowerInvariant();
        if (key is "exalted" or "exa") { exPerUnit = 1.0; return true; }
        if (key is "divine" or "div")
        {
            if (ExPerDivine <= 0) return false;
            exPerUnit = ExPerDivine;
            return true;
        }
        if (key == "chaos")
        {
            if (ExPerChaos <= 0) return false;
            exPerUnit = ExPerChaos;
            return true;
        }
        if (TradeCurrencyNames.TryGetValue(key, out var displayName)
            && TryByName(displayName) is { Exalted: > 0 } mapped)
        {
            exPerUnit = mapped.Exalted;
            return true;
        }
        if (TryByName(tradeCurrencyId) is { Exalted: > 0 } direct)
        {
            exPerUnit = direct.Exalted;
            return true;
        }
        return false;
    }

    /// <summary>Load a single poe.ninja stash unique overview JSON payload directly into the book.</summary>
    public bool LoadUniqueOverviewJson(string type, string json, double liveExPerDivine)
    {
        var data = JsonSerializer.Deserialize<NinjaOverview>(json, Json);
        if (data?.Lines == null) return false;

        if (liveExPerDivine > 0) ExPerDivine = liveExPerDivine;
        var effectiveLiveRate = liveExPerDivine > 0 ? liveExPerDivine : ExPerDivine;
        if (effectiveLiveRate <= 0 && data.Core?.Rates?.TryGetValue("exalted", out var sr) == true && sr > 0)
        {
            effectiveLiveRate = sr;
            ExPerDivine = sr;
        }

        var byArt = new Dictionary<string, PricedItem>(_byArt, StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, PricedItem>(_byName, StringComparer.OrdinalIgnoreCase);
        var byArtAndBase = new Dictionary<string, PricedItem>(_byArtAndBase, StringComparer.OrdinalIgnoreCase);
        var byNameAndBase = new Dictionary<string, PricedItem>(_byNameAndBase, StringComparer.OrdinalIgnoreCase);

        IngestUniqueOverview(type, data, effectiveLiveRate, byArt, byName, byArtAndBase, byNameAndBase);

        _byArt = byArt;
        _byName = byName;
        _byArtAndBase = byArtAndBase;
        _byNameAndBase = byNameAndBase;
        return true;
    }

    /// <summary>Convert an Exalted value to a short display string in the largest sensible unit.</summary>
    public string Format(double ex)
    {
        if (ExPerDivine > 1 && ex >= ExPerDivine) return $"{ex / ExPerDivine:0.##} div";
        return $"{ex:0.##} ex";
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
            var byArtAndBase = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);
            var byNameAndBase = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);

            // Rates default to "not yet known"; the first overview response that carries core.rates sets
            // them, and ApplyRates fixes ExPerDivine/ExPerChaos for the rest of the fetch + conversions.
            double exPerDivine = 0;

            foreach (var type in ExchangeTypes)
                await FetchExchangeAsync(lg, type, byArt, byName, () => exPerDivine, r => exPerDivine = r).ConfigureAwait(false);
            foreach (var type in UniqueTypes)
                await FetchUniquesAsync(lg, type, byArt, byName, byArtAndBase, byNameAndBase, () => exPerDivine, r => exPerDivine = r).ConfigureAwait(false);

            if (byArt.Count == 0 && byName.Count == 0) { Status = "fetch returned no rows"; return; }

            _byArt = byArt;
            _byName = byName;
            _byArtAndBase = byArtAndBase;
            _byNameAndBase = byNameAndBase;
            _league = league;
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

    // Convert poe.ninja core.rates → our Exalted-per-Divine / Exalted-per-Chaos. rates are "units per
    // Divine": exalted = ex/div directly; chaos = chaos/div, so ex/chaos = (ex/div)/(chaos/div).
    private void ApplyRates(NinjaCore? core)
    {
        if (core?.Rates == null) return;
        if (core.Rates.TryGetValue("exalted", out var exPerDiv) && exPerDiv > 0)
        {
            ExPerDivine = exPerDiv;
            if (core.Rates.TryGetValue("chaos", out var chaosPerDiv) && chaosPerDiv > 0)
                ExPerChaos = exPerDiv / chaosPerDiv;
        }
    }

    private async Task FetchExchangeAsync(string leagueEscaped, string type,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName,
        Func<double> getRate, Action<double> setRate)
    {
        try
        {
            var url = $"{NinjaExchange}?league={leagueEscaped}&type={type}";
            var data = JsonSerializer.Deserialize<NinjaOverview>(await Http.GetStringAsync(url).ConfigureAwait(false), Json);
            if (data?.Lines == null) return;
            if (getRate() <= 0) { ApplyRates(data.Core); setRate(ExPerDivine); }
            var rate = getRate();
            if (rate <= 0) return; // can't price without a rate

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
                var item = new PricedItem(m.Name.Trim(), ex, qty, type);
                Upsert(byName, Normalize(m.Name), item);
                var art = ArtBasenameFromIcon(m.Image);
                if (art != null) Upsert(byArt, art, item, preferVolume: true);
            }
        }
        catch { /* a missing/empty category is fine — skip it */ }
    }

    private async Task FetchUniquesAsync(string leagueEscaped, string type,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName,
        Dictionary<string, PricedItem> byArtAndBase, Dictionary<string, PricedItem> byNameAndBase,
        Func<double> getRate, Action<double> setRate)
    {
        try
        {
            var url = $"{NinjaStashItem}?league={leagueEscaped}&type={type}";
            var data = JsonSerializer.Deserialize<NinjaOverview>(await Http.GetStringAsync(url).ConfigureAwait(false), Json);
            if (data?.Lines == null) return;
            if (getRate() <= 0) { ApplyRates(data.Core); setRate(ExPerDivine); }
            var rate = getRate();
            if (rate <= 0) return;

            IngestUniqueOverview(type, data, rate, byArt, byName, byArtAndBase, byNameAndBase);
        }
        catch { }
    }

    private static void IngestUniqueOverview(string type, NinjaOverview data, double liveExPerDivine,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName,
        Dictionary<string, PricedItem> byArtAndBase, Dictionary<string, PricedItem> byNameAndBase)
    {
        if (data.Lines == null) return;
        var snapshotRate = data.Core?.Rates != null && data.Core.Rates.TryGetValue("exalted", out var sr) && sr > 0
            ? sr : liveExPerDivine;

        foreach (var ln in data.Lines)
        {
            if (string.IsNullOrWhiteSpace(ln.Name) || ln.PrimaryValue <= 0) continue;
            var ex = ConvertUniquePrimaryToExalted(ln.PrimaryValue, snapshotRate, liveExPerDivine);
            if (ex <= 0) continue;
            var baseType = string.IsNullOrWhiteSpace(ln.BaseType) ? null : ln.BaseType.Trim();
            var item = new PricedItem(ln.Name.Trim(), ex, ln.ListingCount ?? 0, type, baseType);
            // Keep the most-traded base variant on the bare name/art fallback so low-listing Runemastered/
            // Runeforged variants never overwrite the common drop's price; store exact base matches separately.
            Upsert(byName, Normalize(ln.Name), item, preferVolume: true);
            if (baseType != null)
                Upsert(byNameAndBase, CompositeKey(ln.Name, baseType), item, preferVolume: true);

            var art = ArtBasenameFromIcon(ln.Icon);
            if (art != null)
            {
                Upsert(byArt, art, item, preferVolume: true);
                if (baseType != null)
                    Upsert(byArtAndBase, CompositeKey(art, baseType), item, preferVolume: true);
            }
        }
    }

    /// <summary>Insert/replace on a key collision. By NAME (unique keys) keep the higher value. By ART,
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

    private const int CurrentCacheSchemaVersion = 2;

    private sealed class CacheDto
    {
        public int SchemaVersion { get; set; }
        public string League { get; set; } = "";
        public DateTime FetchedUtc { get; set; }
        public double ExPerDivine { get; set; }
        public double ExPerChaos { get; set; }
        public Dictionary<string, PricedItem> ByArt { get; set; } = new();
        public Dictionary<string, PricedItem> ByName { get; set; } = new();
        public Dictionary<string, PricedItem> ByArtAndBase { get; set; } = new();
        public Dictionary<string, PricedItem> ByNameAndBase { get; set; } = new();
    }

    private void TryLoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) { Status = "no cache; will fetch"; return; }
            var dto = JsonSerializer.Deserialize<CacheDto>(File.ReadAllText(_cachePath), Json);
            if (dto == null) return;
            if (dto.SchemaVersion < CurrentCacheSchemaVersion)
            {
                Status = "cache schema upgraded; will fetch";
                return;
            }
            // Honor a configured league: a cache for a different league shouldn't be used.
            if (_leagueOverride != null && !string.Equals(dto.League, _leagueOverride, StringComparison.OrdinalIgnoreCase)) return;
            _byArt = new Dictionary<string, PricedItem>(dto.ByArt, StringComparer.OrdinalIgnoreCase);
            _byName = new Dictionary<string, PricedItem>(dto.ByName, StringComparer.OrdinalIgnoreCase);
            _byArtAndBase = new Dictionary<string, PricedItem>(dto.ByArtAndBase, StringComparer.OrdinalIgnoreCase);
            _byNameAndBase = new Dictionary<string, PricedItem>(dto.ByNameAndBase, StringComparer.OrdinalIgnoreCase);
            _league = dto.League;
            _lastFetchUtc = dto.FetchedUtc;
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
                SchemaVersion = CurrentCacheSchemaVersion,
                League = _league, FetchedUtc = _lastFetchUtc, ExPerDivine = ExPerDivine, ExPerChaos = ExPerChaos,
                ByArt = new(_byArt), ByName = new(_byName),
                ByArtAndBase = new(_byArtAndBase), ByNameAndBase = new(_byNameAndBase),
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
        public Dictionary<string, double>? Rates { get; set; }   // "units per Divine": exalted, chaos
        public string? Primary { get; set; }
        public string? Secondary { get; set; }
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
        public string? BaseType { get; set; }        // uniques: base item name (e.g. "Ironhead Spear")
        public string? Icon { get; set; }            // uniques: absolute art url
        public double PrimaryValue { get; set; }     // value in Divine Orbs (× rates.exalted → Exalted)
        public double? VolumePrimaryValue { get; set; } // exchange: trade volume (confidence)
        public int? ListingCount { get; set; }       // uniques: listing count (confidence)
    }
}
