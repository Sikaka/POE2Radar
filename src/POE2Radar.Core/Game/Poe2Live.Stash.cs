namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>One item shown in an item UI (stash tab, vendor, reward panel…): the item entity, its price
    /// identity, stack size, and the UiElement that holds its slot (its parent grid groups items per tab).</summary>
    public readonly record struct ShownItem(nint Item, nint Grid, Rarity Rarity, string? Art, bool Identified,
        string? Name, int Stack);

    /// <summary>Every item currently shown in a VISIBLE item UI, minus the items the player carries
    /// (backpack, equipment, flasks: those UIs show the player's own inventories). With the stash open this
    /// is the open stash tab. Same slot test as <see cref="ReadHoveredItem"/> (+0x4E0 → an entity with a
    /// RenderItem); one pruned visible-tree walk, so call it throttled on the world thread.</summary>
    public List<ShownItem> ReadShownItems(nint inGameState, nint areaInstance, int maxNodes = 60000)
    {
        var result = new List<ShownItem>();
        var uiRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) return result;
        var carried = PlayerItems(areaInstance);
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;

        var seen = new HashSet<nint>();
        var queue = new Queue<(nint El, nint Parent)>(); queue.Enqueue((uiRoot, 0));
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            var (el, parent) = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != uiRoot) continue;
            if (ChildSpan(el, out var f, out var nn))
                for (long k = 0; k < nn; k++) queue.Enqueue((Ptr(f + (nint)(k * 8)), el));
            if (el == uiRoot) continue;

            var it = Ptr(el + Poe2.Ritual.TileSlotItem);
            if (it == 0 || carried.Contains(it) || !seen.Add(it) || ResolveComponent(it, "RenderItem") == 0) continue;
            var (rarity, art, identified, name) = ReadIdentityFromItem(it);
            var stackComp = ResolveComponent(it, "Stack");
            var stack = 1;
            if (stackComp != 0 && _reader.TryReadStruct<int>(stackComp + Poe2.StackComponent.Count, out var s) && s > 0) stack = s;
            result.Add(new ShownItem(it, parent, rarity, art, identified, name, stack));
        }
        return result;
    }

    /// <summary>Item entities in the player's own inventories (ServerData → PlayerInventories → ItemList).</summary>
    private HashSet<nint> PlayerItems(nint areaInstance)
    {
        var set = new HashSet<nint>();
        var serverData = areaInstance == 0 ? 0 : Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr);
        if (serverData == 0 || !_reader.TryReadStruct<StdVector>(serverData + Poe2.ServerData.PlayerServerDataVec, out var psd)
            || psd.First == 0) return set;
        var sds = Ptr(psd.First);
        if (sds == 0 || !_reader.TryReadStruct<StdVector>(sds + Poe2.ServerData.PlayerInventoriesVec, out var invs)) return set;
        var span = (long)invs.Last - (long)invs.First;
        if (invs.First == 0 || span <= 0 || span % Poe2.ServerData.InvArrayStride != 0 || span > 400 * Poe2.ServerData.InvArrayStride) return set;
        for (long i = 0; i < span / Poe2.ServerData.InvArrayStride; i++)
        {
            var inv = Ptr(invs.First + (nint)(i * Poe2.ServerData.InvArrayStride) + Poe2.ServerData.InvArrayPtr);
            if (inv == 0 || !_reader.TryReadStruct<StdVector>(inv + Poe2.Inventory.ItemListVec, out var items)) continue;
            var n = ((long)items.Last - (long)items.First) / 8;
            if (items.First == 0 || n <= 0 || n > 4096) continue;
            for (long k = 0; k < n; k++)
            {
                var ii = Ptr(items.First + (nint)(k * 8));
                var item = ii == 0 ? 0 : Ptr(ii + Poe2.InventoryItem.Item);
                if (item != 0) set.Add(item);
            }
        }
        return set;
    }
}
