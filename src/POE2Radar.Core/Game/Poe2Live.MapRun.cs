namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>The area panel under the minimap: its title, the bonuses it lists (one per line, as the client words
    /// them) and whether it says the map is complete.</summary>
    public sealed record MapPanel(string Title, IReadOnlyList<string> Lines, bool Complete);

    // UiRoot[6] → [2] → [0] = title rows, → [3][0][1] = one child per bonus. ✓ Steam live 2026-12-20: 25 of 25 lines.
    private const int MapPanelBody = 2, MapPanelMods = 3, MapPanelCompleteRow = 7;

    /// <summary>The current area's bonuses, null when the panel can't be found.</summary>
    public MapPanel? ReadMapPanel(nint inGameState)
    {
        var body = UiChild(UiChild(Ptr(inGameState + Poe2.InGameState.UiRoot), Poe2.Expedition.MapInfoUiChildIndex), MapPanelBody);
        var head = UiChild(body, 0);
        var title = head == 0 ? "" : UiLine(UiChild(head, 0));
        if (title.Length == 0) return null;
        var lines = new List<string>();
        var list = UiChild(UiChild(UiChild(body, MapPanelMods), 0), 1);
        if (list != 0 && ChildSpan(list, out var first, out var n) && n <= 100)
            for (long i = 0; i < n; i++)
            {
                var el = Ptr(first + (nint)(i * 8));
                if (el != 0 && UiVisible(el) && UiLine(el) is { Length: > 0 } text) lines.Add(text);
            }
        var done = UiChild(head, MapPanelCompleteRow);
        return new MapPanel(title, lines, done != 0 && UiVisible(done));
    }

    /// <summary>"增加50%此區域找到的物品[Rarity|稀有度]" → what the player sees.</summary>
    public static string PlainText(string text)
        => System.Text.RegularExpressions.Regex.Replace(text, @"\[(?:[^\[\]|]*\|)?([^\[\]|]*)\]", "$1").Replace("\n", " ").Trim();

    private string UiLine(nint el) => el == 0 ? "" : PlainText(ReadStdWString(el + Poe2.UiElement.Text));

    private nint UiChild(nint el, int index)
        => el != 0 && ChildSpan(el, out var first, out var n) && index < n ? Ptr(first + (nint)(index * 8)) : 0;

    private bool UiVisible(nint el)
        => _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var f) && (f & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;

    /// <summary>Stack size of a dropped item (1 when it doesn't stack).</summary>
    public int DroppedStack(nint worldItem)
    {
        var wi = ResolveComponent(worldItem, "WorldItem");
        var item = wi == 0 ? 0 : Ptr(wi + Poe2.WorldItemComponent.ItemEntity);
        var stack = item == 0 ? 0 : ResolveComponent(item, "Stack");
        return stack != 0 && _reader.TryReadStruct<int>(stack + Poe2.StackComponent.Count, out var n) && n is > 0 and <= 10_000_000 ? n : 1;
    }

    // ── the character's item rarity ───────────────────────────────────────────────────────────

    private const string RarityStat = "item_found_rarity_+%";
    private int _rarityKey;              // stat key (Stats.dat row + 1), 0 = not resolved yet
    private DateTime _rarityRetryUtc;

    /// <summary>The character's total increased rarity of items found, in percent; null when it can't be read.
    /// The stat's number is looked up by name in the game's own Stats table, so it survives patches that add stats.</summary>
    public int? PlayerItemRarity(nint areaInstance, nint localPlayer)
    {
        if (_rarityKey == 0)
        {
            if (DateTime.UtcNow < _rarityRetryUtc) return null;
            _rarityRetryUtc = DateTime.UtcNow.AddSeconds(30);
            _rarityKey = FindStatKey(areaInstance, RarityStat, 804);
            if (_rarityKey == 0) return null;
        }
        var stats = ResolveComponent(localPlayer, "Stats");
        var totals = stats == 0 ? 0 : Ptr(stats + Poe2.StatsComponent.CharacterTotalsPtr);
        if (totals == 0 || !_reader.TryReadStruct<StdVector>(totals + Poe2.StatsComponent.StatsStructStatsVec, out var v)) return null;
        var bytes = (long)v.Last - (long)v.First;
        if (v.First == 0 || bytes < 20 * 8 || bytes > 8000 * 8 || bytes % 8 != 0) return null;
        var buf = new byte[bytes];
        if (_reader.TryReadBytes(v.First, buf) < buf.Length) return null;
        if (BitConverter.ToInt32(buf, 0) != 1) return null;      // the totals always start with the character level
        for (var i = 0; i < buf.Length; i += 8)
            if (BitConverter.ToInt32(buf, i) == _rarityKey)
                return BitConverter.ToInt32(buf, i + 4) is >= -100 and <= 5000 and var pct ? pct : null;
        return 0;                                                // zero stats aren't listed
    }

    /// <summary>A stat's key by its id. Any mod on worn gear points at a Stats.dat row and its file.</summary>
    private int FindStatKey(nint areaInstance, string id, int hint)
    {
        foreach (var row in WornModRows(areaInstance))
        {
            var file = Ptr(row + Poe2.ModsComponent.ModRowStat1File);
            var path = file == 0 ? 0 : Ptr(file + Poe2.AreaInfo.FileName);
            if (path == 0 || !string.Equals(_reader.ReadStringUtf16(path, 64), "Data/Balance/Stats.dat", StringComparison.OrdinalIgnoreCase)) continue;
            var table = Ptr(file + Poe2.AreaInfo.Table);
            if (table == 0 || !_reader.TryReadStruct<StdVector>(table, out var rows)) return 0;
            const int stride = Poe2.StatsComponent.StatRowStride;
            var bytes = (long)rows.Last - (long)rows.First;
            if (rows.First == 0 || bytes <= 0 || bytes % stride != 0 || bytes > stride * 200_000L) return 0;
            var count = (int)(bytes / stride);
            bool Is(int i) => Ptr(rows.First + (nint)((long)i * stride)) is var p && p != 0
                && string.Equals(_reader.ReadStringUtf16(p, 64), id, StringComparison.Ordinal);
            if (hint < count && Is(hint)) return hint + 1;
            for (var i = 0; i < count; i++) if (Is(i)) return i + 1;
            return 0;
        }
        return 0;
    }

    private IEnumerable<nint> WornModRows(nint areaInstance)
    {
        var data = Ptr(Ptr(Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr) + Poe2.ServerData.PlayerServerDataVec));
        if (data == 0 || !_reader.TryReadStruct<StdVector>(data + Poe2.ServerData.PlayerInventoriesVec, out var invs)) yield break;
        var n = ((long)invs.Last - (long)invs.First) / Poe2.ServerData.InvArrayStride;
        for (long i = 0; i < Math.Min(n, 400); i++)
        {
            var rec = invs.First + (nint)(i * Poe2.ServerData.InvArrayStride);
            if (!_reader.TryReadStruct<int>(rec + Poe2.ServerData.InvArrayId, out var id) || id is < 2 or > 11) continue;   // worn slots
            var item = Ptr(Ptr(Ptr(Ptr(rec + Poe2.ServerData.InvArrayPtr) + Poe2.Inventory.ItemListVec)));
            var mods = item == 0 ? 0 : ResolveComponent(item, "Mods");
            var first = mods == 0 ? 0 : Ptr(mods + Poe2.ModsComponent.ExplicitMods);
            var row = first == 0 ? 0 : Ptr(first + Poe2.ModsComponent.ModRecordPtr);
            if (row != 0) yield return row;
        }
    }
}
