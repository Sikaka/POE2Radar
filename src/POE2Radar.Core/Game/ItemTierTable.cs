using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>One rolled item mod read from memory: internal mod id + its rolled values in stat order.</summary>
public readonly record struct ItemModRoll(string Id, int[] Values);

/// <summary>
/// Ranks a rolled item mod against the other tiers of its mod type that can roll on the same base
/// (T1 = highest required level = best). Backed by the embedded <c>poe2_item_tiers.json</c>, generated
/// from the RePoE PoE2 export by <c>tools/itemvalue/generate_item_tiers.py</c> (re-run per patch).
///
/// <para>Spawn rule (GGG): a mod's spawn weights are checked in order and the FIRST tag the base has
/// decides its weight; weight 0 means it can't roll there. Tier lists are built lazily per
/// (base, mod type) and cached. Thread-safe.</para>
/// </summary>
public sealed class ItemTierTable
{
    private sealed record ModInfo(string Type, int Level, (string Tag, int Weight)[] Weights);

    private readonly Dictionary<string, HashSet<string>> _bases;
    private readonly HashSet<string> _topBases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModInfo> _mods;
    private readonly Dictionary<string, List<(string Id, int Level)>> _byType = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Base, string Type), string[]> _tierCache = new();
    private readonly object _gate = new();

    private ItemTierTable(Dictionary<string, HashSet<string>> bases, HashSet<string> topBases, Dictionary<string, ModInfo> mods)
    {
        _bases = bases;
        _topBases = topBases;
        _mods = mods;
        foreach (var (id, m) in mods)
        {
            if (!_byType.TryGetValue(m.Type, out var l)) _byType[m.Type] = l = new();
            l.Add((id, m.Level));
        }
    }

    public static ItemTierTable Shared { get; } = LoadEmbedded();

    public bool IsLoaded => _mods.Count > 0 && _bases.Count > 0;

    /// <summary>True when the base metadata path is a known equipment base.</summary>
    public bool KnowsBase(string baseMeta) => _bases.ContainsKey(baseMeta);

    /// <summary>The base's tags (item class, defence type…), or null for an unknown base.</summary>
    public IReadOnlySet<string>? TagsOf(string baseMeta) => _bases.TryGetValue(baseMeta, out var t) ? t : null;

    /// <summary>True for the best base of its kind: the top drop level of an armour class + defence
    /// type, or a weapon within 2 drop levels of its class's best. Never jewellery/belts/quivers.</summary>
    public bool IsTopBase(string baseMeta) => _topBases.Contains(baseMeta);

    /// <summary>The mod's type (tier family), or null for a mod that doesn't roll naturally
    /// (essence/desecrated/unique/corrupted…).</summary>
    public string? TypeOf(string modId) => _mods.TryGetValue(modId, out var m) ? m.Type : null;

    /// <summary>
    /// The mod's tier on this base: (tier, tierCount), tier 1 = best. Null when the base or mod is
    /// unknown or the mod can't naturally roll on this base.
    /// </summary>
    public (int Tier, int Count)? Tier(string baseMeta, string modId)
    {
        if (!_mods.TryGetValue(modId, out var mod) || !_bases.TryGetValue(baseMeta, out var tags)) return null;
        if (!CanRoll(mod, tags)) return null;

        string[] order;
        lock (_gate)
        {
            if (!_tierCache.TryGetValue((baseMeta, mod.Type), out order!))
            {
                order = _byType[mod.Type]
                    .Where(t => CanRoll(_mods[t.Id], tags))
                    .OrderByDescending(t => t.Level)
                    .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                    .Select(t => t.Id)
                    .ToArray();
                _tierCache[(baseMeta, mod.Type)] = order;
            }
        }
        // Mods sharing a required level share a tier (equal ranks).
        var level = mod.Level;
        var tier = 1 + order.Select(id => _mods[id].Level).Distinct().Count(l => l > level);
        var count = order.Select(id => _mods[id].Level).Distinct().Count();
        return (tier, count);
    }

    private static bool CanRoll(ModInfo mod, HashSet<string> tags)
    {
        foreach (var (tag, weight) in mod.Weights)
            if (tags.Contains(tag)) return weight > 0;
        return false;
    }

    private static ItemTierTable LoadEmbedded()
    {
        var bases = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var top = new HashSet<string>(StringComparer.Ordinal);
        var mods = new Dictionary<string, ModInfo>(StringComparer.Ordinal);
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("poe2_item_tiers.json", StringComparison.Ordinal));
            if (name == null) return new ItemTierTable(bases, top, mods);
            using var s = asm.GetManifestResourceStream(name)!;
            using var doc = JsonDocument.Parse(s);
            foreach (var p in doc.RootElement.GetProperty("bases").EnumerateObject())
            {
                bases[p.Name] = new HashSet<string>(p.Value[0].EnumerateArray().Select(e => e.GetString() ?? ""), StringComparer.Ordinal);
                if (p.Value[1].GetInt32() != 0) top.Add(p.Name);
            }
            foreach (var p in doc.RootElement.GetProperty("mods").EnumerateObject())
            {
                var a = p.Value;
                var weights = a[2].EnumerateArray().Select(w => (w[0].GetString() ?? "", w[1].GetInt32())).ToArray();
                mods[p.Name] = new ModInfo(a[0].GetString() ?? "", a[1].GetInt32(), weights);
            }
        }
        catch
        {
            // A broken table disables tiering; the rest of the overlay keeps working.
            bases.Clear(); top.Clear(); mods.Clear();
        }
        return new ItemTierTable(bases, top, mods);
    }
}
