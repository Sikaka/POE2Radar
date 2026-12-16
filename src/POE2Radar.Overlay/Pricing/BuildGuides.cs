using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace POE2Radar.Overlay.Pricing;

/// <summary>What one published build guide says about gear: weapon classes, defences and damage types, and
/// the wanted stats, most important first. <see cref="Share"/> = % of ladder characters playing it (null when
/// the page doesn't give one).</summary>
public sealed record BuildGuide(string Name, string Url, double? Share, string Updated,
    string[] Weapons, string[] Defences, string[] Damage, string[] Stats)
{
    /// <summary>The gear advice as one string: unchanged advice keeps its hand-tuned profile.</summary>
    public string Key => string.Join('|', new[] { Weapons, Defences, Damage, Stats }.Select(a => string.Join(',', a)));
}

/// <summary>
/// Fetches the current PoE2 build guides from MetaBot.GG on request (dashboard button) and keeps them in
/// <c>build_guides.json</c>. MetaBot's terms allow automated reuse when each source page is credited with a
/// link (the dashboard does) at a reasonable rate: pages are read one per second, at most every 10 minutes.
/// Deliberately NOT poe.ninja's builds API: its docs close that to third-party apps.
/// </summary>
public sealed class BuildGuides
{
    private const string Site = "https://metabot.gg";
    private const string ListPath = "/en/path-of-exile-2/builds";
    private const int MinGuides = 5, MaxGuides = 40, MaxPageBytes = 4 << 20;
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);
    private static readonly HttpClient Http = CreateHttp();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record Store(DateTime FetchedUtc, BuildGuide[] Guides);

    private readonly string _path;
    private readonly object _gate = new();
    private volatile Store? _store;
    private volatile bool _busy;
    private volatile string _error = "";
    private int _done, _total;
    private DateTime _lastAttemptUtc;

    /// <summary>Raised with the new guides after a successful fetch (background thread) and after a load.</summary>
    public event Action<IReadOnlyList<BuildGuide>>? Changed;

    public BuildGuides(string path) => _path = path;

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxPageBytes };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("POE2Radar-BuildGuides");
        return c;
    }

    /// <summary>Apply the guides saved by an earlier update, if any.</summary>
    public void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var s = JsonSerializer.Deserialize<Store>(File.ReadAllText(_path));
            if (s?.Guides is not { Length: >= MinGuides } g
                || g.Any(x => x?.Name == null || x.Weapons == null || x.Defences == null || x.Damage == null || x.Stats == null)) return;
            _store = s;
            Changed?.Invoke(g);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>Dashboard status. <c>error</c> is a fixed English phrase (translated by the page).</summary>
    public object Status() => new
    {
        busy = _busy, done = Volatile.Read(ref _done), total = Volatile.Read(ref _total), error = _error,
        fetchedUtc = _store?.FetchedUtc, source = Site + ListPath,
        guides = (_store?.Guides ?? []).OrderByDescending(g => g.Share ?? 0)
            .Select(g => new { g.Name, g.Url, g.Share, g.Updated, g.Weapons }).ToArray(),
    };

    /// <summary>Start an update unless one is running or the last one was under 10 minutes ago.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_busy) return;
            // A failed attempt may be retried after a minute; a good one needn't be repeated so soon.
            var wait = _error.Length > 0 ? TimeSpan.FromMinutes(1) : MinInterval;
            if (DateTime.UtcNow - _lastAttemptUtc < wait) return;
            _lastAttemptUtc = DateTime.UtcNow;
            _busy = true;
        }
        _error = ""; _done = 0; _total = 0;
        _ = Task.Run(FetchAsync);
    }

    private async Task FetchAsync()
    {
        try
        {
            var slugs = Slugs(await Http.GetStringAsync(Site + ListPath).ConfigureAwait(false));
            if (slugs.Count < MinGuides) { _error = "The guide site changed: nothing was updated"; return; }
            _total = slugs.Count;
            var guides = new List<BuildGuide>();
            foreach (var slug in slugs)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                try
                {
                    var url = $"{Site}{ListPath}/{slug}";
                    if (Parse(await Http.GetStringAsync(url).ConfigureAwait(false), url) is { } g) guides.Add(g);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { /* a dead link in the list */ }
                Interlocked.Increment(ref _done);
            }
            // A page that stopped parsing would silently drop its build, so most of them must be readable.
            if (guides.Count < MinGuides || guides.Count < slugs.Count * 0.7) { _error = "The guide site changed: nothing was updated"; return; }

            var store = new Store(DateTime.UtcNow, guides.ToArray());
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(store, Json));
            File.Move(tmp, _path, overwrite: true);
            _store = store;
            Changed?.Invoke(store.Guides);
        }
        catch (Exception ex)
        {
            _error = ex is HttpRequestException or TaskCanceledException ? "Could not reach the guide site: nothing was updated" : "Update failed: nothing was updated";
            Console.Error.WriteLine($"Build guide update failed: {ex.Message}");
        }
        finally { _busy = false; }
    }

    public static List<string> Slugs(string html)
        => Regex.Matches(html, Regex.Escape(ListPath) + "/([a-z0-9-]{3,60})\"").Select(m => m.Groups[1].Value).Distinct().Take(MaxGuides).ToList();

    /// <summary>Read one guide page; null when a needed part is missing.</summary>
    public static BuildGuide? Parse(string html, string url)
    {
        var name = Text(Regex.Match(html, "<title>(.{3,60}?) Build Guide").Groups[1].Value);
        var gear = Regex.Match(html, "<section id=\"gear\".*?</section>", RegexOptions.Singleline).Value;
        var weapons = Regex.Matches(Row(gear, "Weapon"), "<a [^>]*>(.*?)</a>").Select(m => Text(m.Groups[1].Value)).ToArray();
        var stats = Regex.Matches(Regex.Match(gear, "<ol.*?</ol>", RegexOptions.Singleline).Value, "<li[^>]*>(.*?)</li>").Select(m => Text(m.Groups[1].Value)).ToArray();
        static string[] List(string s) => Text(s).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string[] defences = List(Row(html, "Defences")), damage = List(Row(html, "Damage"));
        if (!Regex.IsMatch(name, @"^[\p{L}' -]{3,40}$") || weapons.Length == 0 || stats.Length < 3 || defences.Length == 0 || damage.Length == 0) return null;

        var share = Regex.Match(html, @"is played by ([\d.]+)% of public ladder characters");
        return new BuildGuide(name, url,
            share.Success && double.TryParse(share.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var s) && s is > 0 and <= 100 ? s : null,
            Regex.Match(html, "<time dateTime=\"(\\d{4}-\\d{2}-\\d{2})").Groups[1].Value, weapons, defences, damage, stats);
    }

    private static string Row(string html, string label)
        => Regex.Match(html, $"<dt[^>]*>{label}</dt><dd[^>]*>(.*?)</dd>", RegexOptions.Singleline).Groups[1].Value;

    private static string Text(string html)
        => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim();
}
