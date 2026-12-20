namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    public enum AffixKind { Implicit, Explicit, Enchant }
    public sealed record ItemAffix(AffixKind Kind, string Id, IReadOnlyList<int> Values);
    public sealed record ItemInspection(int? ItemLevel, int? SocketCount, IReadOnlyList<ItemAffix> Affixes, string Metadata = "");

    /// <summary>Read bounded item-component data on demand for a verified item entity.</summary>
    public ItemInspection? InspectItem(nint item, bool identified)
    {
        if (item == 0) return null;
        var mods = ResolveComponent(item, "Mods");
        if (mods == 0) return null;
        int? itemLevel = null;
        if (_reader.TryReadStruct<int>(mods + Poe2.ModsComponent.ItemLevel, out var level) && level is >= 1 and <= 100)
            itemLevel = level;

        int? socketCount = null;
        var sockets = ResolveComponent(item, "Sockets");
        if (sockets != 0)
        {
            var count = 0;
            var valid = true;
            for (var i = 0; i < Poe2.SocketsComponent.MaxSocketSlots; i++)
            {
                if (!_reader.TryReadStruct<int>(sockets + Poe2.SocketsComponent.SocketTypes + i * 4, out var type) || type is < 0 or > 16)
                { valid = false; break; }
                if (type > 0) count++;
            }
            if (valid) socketCount = count;
        }

        var affixes = new List<ItemAffix>();
        if (identified)
        {
            ReadItemAffixes(mods + Poe2.ModsComponent.ImplicitMods, AffixKind.Implicit, affixes);
            ReadItemAffixes(mods + Poe2.ModsComponent.ExplicitMods, AffixKind.Explicit, affixes);
            ReadItemAffixes(mods + Poe2.ModsComponent.EnchantMods, AffixKind.Enchant, affixes);
        }
        return new ItemInspection(itemLevel, socketCount, affixes, ReadMetadata(item));
    }

    private void ReadItemAffixes(nint address, AffixKind kind, List<ItemAffix> result)
    {
        if (!_reader.TryReadStruct<StdVector>(address, out var vector) || vector.First < 0x10000 ||
            vector.Last > vector.End || vector.End >= 0x7FFFFFFFFFFF) return;
        var bytes = (long)vector.Last - vector.First;
        if (bytes <= 0 || bytes % Poe2.ModsComponent.ModArrayStride != 0 || bytes > 32 * Poe2.ModsComponent.ModArrayStride) return;
        for (var offset = 0; offset < bytes; offset += Poe2.ModsComponent.ModArrayStride)
        {
            var entry = vector.First + offset;
            var row = Ptr(entry + Poe2.ModsComponent.ModRecordPtr);
            var idPointer = row == 0 ? 0 : Ptr(row + Poe2.ModsComponent.ModRecordIdPtr);
            if (idPointer == 0) continue;
            var id = _reader.ReadStringUtf16(idPointer, 80);
            if (string.IsNullOrWhiteSpace(id)) continue;
            var values = new List<int>(4);
            if (_reader.TryReadStruct<StdVector>(entry, out var rolls) && rolls.First >= 0x10000 && rolls.Last <= rolls.End)
            {
                var size = (long)rolls.Last - rolls.First;
                if (size is > 0 and <= 32 && size % sizeof(int) == 0)
                    for (var i = 0; i < size; i += sizeof(int))
                        if (_reader.TryReadStruct<int>(rolls.First + i, out var value)) values.Add(value);
            }
            result.Add(new ItemAffix(kind, id, values));
        }
    }
}
