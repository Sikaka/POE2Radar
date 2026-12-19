namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>One stash item: the item entity, its price identity and stack size.</summary>
    public readonly record struct StashItem(nint Item, Rarity Rarity, string? Art, bool Identified, string? Name, int Stack);

    /// <summary>One stash inventory in memory: the game's inventory id (not stable: the same tab can come back
    /// under another id after a zone change), its grid size and its items.</summary>
    public sealed record StashInventory(int Id, nint Ptr, int Cols, int Rows, List<StashItem> Items);

    /// <summary>The stash tab on screen: its name and the inventory it shows.</summary>
    public readonly record struct StashTabView(string Name, nint Inventory);

    /// <summary>Stash inventories the game holds in memory. Once a stash tab has been opened it joins the
    /// player's inventory list (ServerData → PlayerInventories): special tabs get ids from 135 up (currency,
    /// gems, fragments…), normal tabs negative ids (those all show the tab on screen). Ids below 135 are the
    /// player's own inventories (backpack, equipment, flasks, relics…) and are left out. Seen live 2026-12-18:
    /// ids 1–97 present before the stash opened; 135+ and negative ids appeared with it, and a later session
    /// showed the same tabs under other ids.</summary>
    public List<StashInventory> ReadStashInventories(nint areaInstance)
    {
        var result = new List<StashInventory>();
        if (_stashIdentity.Count > 20000) _stashIdentity.Clear();
        var serverData = areaInstance == 0 ? 0 : Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr);
        if (serverData == 0 || !_reader.TryReadStruct<StdVector>(serverData + Poe2.ServerData.PlayerServerDataVec, out var psd)
            || psd.First == 0) return result;
        var sds = Ptr(psd.First);
        if (sds == 0 || !_reader.TryReadStruct<StdVector>(sds + Poe2.ServerData.PlayerInventoriesVec, out var invs)) return result;
        var span = (long)invs.Last - (long)invs.First;
        if (invs.First == 0 || span <= 0 || span % Poe2.ServerData.InvArrayStride != 0 || span > 1000 * Poe2.ServerData.InvArrayStride) return result;
        for (long i = 0; i < span / Poe2.ServerData.InvArrayStride; i++)
        {
            var rec = invs.First + (nint)(i * Poe2.ServerData.InvArrayStride);
            if (!_reader.TryReadStruct<int>(rec + Poe2.ServerData.InvArrayId, out var id) || id is >= 0 and < FirstStashInventoryId) continue;
            var inv = Ptr(rec + Poe2.ServerData.InvArrayPtr);
            if (inv == 0 || !_reader.TryReadStruct<StdVector>(inv + Poe2.Inventory.ItemListVec, out var cells)) continue;
            _reader.TryReadStruct<int>(inv + Poe2.Inventory.TotalBoxesX, out var cols);
            _reader.TryReadStruct<int>(inv + Poe2.Inventory.TotalBoxesY, out var rows);
            var n = ((long)cells.Last - (long)cells.First) / 8;
            if (cells.First == 0 || n <= 0 || n > 8192) continue;
            var list = new List<StashItem>();
            var seen = new HashSet<nint>();
            for (long k = 0; k < n; k++)
            {
                var ii = Ptr(cells.First + (nint)(k * 8));
                var item = ii == 0 ? 0 : Ptr(ii + Poe2.InventoryItem.Item);
                if (item == 0 || !seen.Add(item)) continue;   // multi-cell items repeat
                // The cached identity is only trusted while the entity still points at the same item type: a freed
                // item's address can be reused by another one.
                var details = Ptr(item + Poe2.Entity.EntityDetailsPtr);
                if (!_stashIdentity.TryGetValue(item, out var idn) || idn.Details != details)
                    _stashIdentity[item] = idn = (details, ReadIdentityFromItem(item));
                var (rarity, art, identified, name) = idn.Identity;
                var stackComp = ResolveComponent(item, "Stack");
                var stack = 1;
                if (stackComp != 0 && _reader.TryReadStruct<int>(stackComp + Poe2.StackComponent.Count, out var s) && s > 0) stack = s;
                list.Add(new StashItem(item, rarity, art, identified, name, stack));
            }
            result.Add(new StashInventory(id, inv, cols, rows, list));
        }
        return result;
    }

    /// <summary>The stash tab on screen, while the stash is open: the selected tab button's name and the
    /// inventory the visible page shows, or null. The stash panel holds the tab bar as its first child (each
    /// button's name at child 0 → 1) and the pages as its second; the page on screen points at its inventory.
    /// The selected button is the one whose state differs from all the others at the same offsets. Seen live
    /// 2026-12-18: 16 buttons, the selected one alone differing at +0x174 and +0x390.</summary>
    public StashTabView? ReadStashTabView(nint inGameState, IReadOnlyCollection<nint> stashInventories)
    {
        if (inGameState == 0 || stashInventories.Count == 0) return null;
        var invs = stashInventories as ISet<nint> ?? new HashSet<nint>(stashInventories);
        if (!(_stashPanel != 0 && Ptr(_stashPanel + Poe2.UiElement.Self) == _stashPanel && IsVisible(_stashPanel)))
        {
            _stashPanel = 0;
            var now = Environment.TickCount64;
            if (now < _nextStashPanelSearch) return null;
            _nextStashPanelSearch = now + 5000;
            _stashPanel = FindStashPanel(Ptr(inGameState + Poe2.InGameState.UiRoot), invs);
            if (_stashPanel == 0) return null;
        }
        var kids = UiKids(_stashPanel);
        if (kids.Count < 2) return null;
        var page = UiKids(kids[1]).FirstOrDefault(IsVisible);
        var inv = page == 0 ? 0 : InventoryUnder(page, invs, 4);
        if (inv == 0) return null;
        var name = SelectedTabName(kids[0]);
        return name == null ? null : new StashTabView(name, inv);
    }

    private string? TabName(nint button)
        => UiKids(button) is [var a, ..] && UiKids(a) is [_, var b, ..] ? ReadStdWString(b + Poe2.UiElement.Text) is { Length: > 0 and <= 64 } t ? t : null : null;

    private string? SelectedTabName(nint bar)
    {
        var tabs = new List<(string Name, byte[] Raw)>();
        foreach (var b in UiKids(bar))
            if (TabName(b) is { } n)
            {
                var raw = new byte[0x400];
                if (_reader.TryReadBytes(b, raw) == raw.Length) tabs.Add((n, raw));
            }
        if (tabs.Count < 3) return null;
        int? pick = null;
        for (var off = 0x20; off < 0x400; off += 4)
        {
            var vals = tabs.Select(t => BitConverter.ToUInt32(t.Raw, off)).ToArray();
            var odd = -1; var ok = true;
            for (var i = 0; i < vals.Length && ok; i++)
            {
                var same = 0;
                for (var j = 0; j < vals.Length; j++) if (vals[j] == vals[i]) same++;
                if (same == 1) { if (odd >= 0) ok = false; else odd = i; }
                else if (same != vals.Length - 1 && same != vals.Length) ok = false;
            }
            if (!ok || odd < 0) continue;
            if (pick is { } p && p != odd) return null;   // offsets disagree: no clear selection
            pick = odd;
        }
        return pick is { } k ? tabs[k].Name : null;
    }

    private nint InventoryUnder(nint el, ISet<nint> invs, int depth)
    {
        var buf = new byte[0x800];
        var got = _reader.TryReadBytes(el, buf);
        for (var off = 0; off + 8 <= got; off += 8)
            if (invs.Contains((nint)BitConverter.ToInt64(buf, off))) return (nint)BitConverter.ToInt64(buf, off);
        if (depth > 0)
            foreach (var k in UiKids(el))
                if (InventoryUnder(k, invs, depth - 1) is var x && x != 0) return x;
        return 0;
    }

    private nint FindStashPanel(nint uiRoot, ISet<nint> invs)
    {
        if (uiRoot == 0) return 0;
        var queue = new Queue<(nint El, int Depth)>();
        queue.Enqueue((uiRoot, 0));
        var seen = 0;
        while (queue.Count > 0 && seen++ < 8000)
        {
            var (el, d) = queue.Dequeue();
            var kids = UiKids(el);
            if (kids.Count >= 2 && UiKids(kids[0]) is { Count: >= 3 } buttons && buttons.Count(b => TabName(b) != null) >= 3
                && UiKids(kids[1]).FirstOrDefault(IsVisible) is var page && page != 0 && InventoryUnder(page, invs, 4) != 0)
                return el;
            if (d < 12)
                foreach (var k in kids)
                    if (IsVisible(k)) queue.Enqueue((k, d + 1));
        }
        return 0;
    }

    private List<nint> UiKids(nint el)
    {
        var list = new List<nint>();
        if (el == 0 || !_reader.TryReadStruct<StdVector>(el + Poe2.UiElement.Children, out var v) || v.First == 0) return list;
        var n = ((long)v.Last - (long)v.First) / 8;
        if (n <= 0 || n > 4096) return list;
        for (long i = 0; i < n; i++) if (Ptr(v.First + (nint)(i * 8)) is var c && c != 0) list.Add(c);
        return list;
    }

    private nint _stashPanel;
    private long _nextStashPanelSearch;
    private const int FirstStashInventoryId = 135;
    // Item identity never changes for a given entity; only the stack count does. Re-reading it for a
    // thousand currency cells every scan would be wasteful.
    private readonly Dictionary<nint, (nint Details, (Rarity, string?, bool, string?) Identity)> _stashIdentity = new();
}
