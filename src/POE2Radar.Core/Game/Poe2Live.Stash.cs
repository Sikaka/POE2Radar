namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>One stash item: the item entity, its price identity and stack size.</summary>
    public readonly record struct StashItem(nint Item, Rarity Rarity, string? Art, bool Identified, string? Name, int Stack);

    /// <summary>One stash inventory in memory: the game's inventory id (not stable: the same tab can come back
    /// under another id after a zone change), its grid size and its items.</summary>
    public sealed record StashInventory(int Id, int Cols, int Rows, List<StashItem> Items);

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
            result.Add(new StashInventory(id, cols, rows, list));
        }
        return result;
    }

    private const int FirstStashInventoryId = 135;
    // Item identity never changes for a given entity; only the stack count does. Re-reading it for a
    // thousand currency cells every scan would be wasteful.
    private readonly Dictionary<nint, (nint Details, (Rarity, string?, bool, string?) Identity)> _stashIdentity = new();
}
