using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// Probes live PoE2 item components (<c>Quality</c>, <c>Sockets</c>) and open visible UI item grids
/// (<c>TileSlotItem +0x4F8</c> + shared window ancestor texts) so vendor/stash panel classifiers and
/// salvage offsets can be validated against the live client.
/// </summary>
internal static class UiItemPanelProbe
{
    private static nint Ptr(MemoryReader r, nint addr)
        => r.TryReadStruct<nint>(addr, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;

    public static int Run(ProcessHandle process, MemoryReader reader)
    {
        nint gsSlot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (new Poe2Live(reader, s).TryResolve(out _, out _, out _)) { gsSlot = s; break; }

        if (gsSlot == 0)
        {
            Console.WriteLine("GameState chain not resolved.");
            return 1;
        }

        var live = new Poe2Live(reader, gsSlot);
        if (!live.TryResolve(out var igs, out var area, out _))
        {
            Console.WriteLine("Not currently in-game.");
            return 1;
        }

        ProbeInventoryQualityAndSockets(reader, area);
        ProbeVisibleUiGrids(reader, live, igs);
        return 0;
    }

    private static void ProbeInventoryQualityAndSockets(MemoryReader reader, nint area)
    {
        Console.WriteLine("\n=== Inventory Quality & Sockets Component Probe ===");
        var sd = Ptr(reader, area + Poe2.AreaInstance.ServerDataPtr);
        if (sd == 0 || !reader.TryReadStruct<StdVector>(sd + Poe2.ServerData.PlayerServerDataVec, out var psdVec))
        {
            Console.WriteLine("  ServerData/PlayerServerData missing.");
            return;
        }
        var psd = Ptr(reader, psdVec.First);
        if (psd == 0 || !reader.TryReadStruct<StdVector>(psd + Poe2.ServerData.PlayerInventoriesVec, out var invVec))
        {
            Console.WriteLine("  PlayerInventories missing.");
            return;
        }

        var span = (long)invVec.Last - (long)invVec.First;
        var nInv = span > 0 && span % Poe2.ServerData.InvArrayStride == 0
            ? (int)Math.Min(span / Poe2.ServerData.InvArrayStride, 16)
            : 0;

        var seenItems = new HashSet<nint>();
        var printed = 0;
        for (var i = 0; i < nInv && printed < 16; i++)
        {
            var entry = invVec.First + (nint)(i * Poe2.ServerData.InvArrayStride);
            var invPtr = Ptr(reader, entry + Poe2.ServerData.InvArrayPtr);
            if (invPtr == 0) continue;
            if (!reader.TryReadStruct<StdVector>(invPtr + Poe2.Inventory.ItemListVec, out var items)) continue;
            var ispan = (long)items.Last - (long)items.First;
            if (items.First == 0 || ispan <= 0 || ispan % 8 != 0 || ispan > 0x4000) continue;
            var count = (int)(ispan / 8);

            for (var k = 0; k < count && printed < 16; k++)
            {
                var ii = Ptr(reader, items.First + (nint)(k * 8));
                var item = ii == 0 ? 0 : Ptr(reader, ii + Poe2.InventoryItem.Item);
                if (item == 0 || !seenItems.Add(item)) continue;

                var qAddr = ResolveComp(reader, item, "Quality");
                var sAddr = ResolveComp(reader, item, "Sockets");
                if (qAddr == 0 && sAddr == 0) continue;

                printed++;
                var meta = ReadMeta(reader, item);
                Console.WriteLine($"  Item 0x{item:X}: {meta}");
                if (qAddr != 0)
                {
                    var qVals = new List<string>();
                    for (var off = 0x08; off < 0x40; off += 4)
                    {
                        if (reader.TryReadStruct<int>(qAddr + off, out var v) && v is >= 0 and <= 40)
                            qVals.Add($"+0x{off:X2}={v}");
                    }
                    Console.WriteLine($"    Quality @ 0x{qAddr:X}: ints(0..40)=[{string.Join(", ", qVals)}]");
                }
                if (sAddr != 0)
                {
                    var sInfo = new List<string>();
                    for (var off = 0x10; off < 0xA0; off += 8)
                    {
                        if (reader.TryReadStruct<StdVector>(sAddr + off, out var sv))
                        {
                            var sspan = (long)sv.Last - (long)sv.First;
                            if (sv.First >= 0x10000 && sv.First < 0x7FFFFFFFFFFF && sspan > 0 && sspan <= 0x200)
                                sInfo.Add($"vec+0x{off:X2}(bytes={sspan})");
                        }
                        if (reader.TryReadStruct<int>(sAddr + off, out var iv) && iv is > 0 and <= 6)
                            sInfo.Add($"i+0x{off:X2}={iv}");
                    }
                    Console.WriteLine($"    Sockets @ 0x{sAddr:X}: [{string.Join(", ", sInfo)}]");
                }
            }
        }
    }

    private static void ProbeVisibleUiGrids(MemoryReader reader, Poe2Live live, nint igs)
    {
        Console.WriteLine("\n=== Visible UI Item Grids (+0x4F8) ===");
        var uiRoot = Ptr(reader, igs + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) { Console.WriteLine("  UiRoot null."); return; }

        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;
        var queue = new Queue<nint>();
        var visited = new HashSet<nint>();
        var childrenMap = new Dictionary<nint, List<nint>>();
        var textsMap = new Dictionary<nint, string>();
        var slotsByParent = new Dictionary<nint, List<nint>>();

        queue.Enqueue(uiRoot);
        while (queue.Count > 0 && visited.Count < 40000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != uiRoot) continue;

            var txt = ReadStdWString(reader, el + Poe2.UiElement.Text);
            if (!string.IsNullOrWhiteSpace(txt) && txt.Length <= 80)
                textsMap[el] = txt.Trim();

            var item = Ptr(reader, el + Poe2.Ritual.TileSlotItem);
            if (el != uiRoot && item != 0 && ResolveComp(reader, item, "RenderItem") != 0)
            {
                var parent = Ptr(reader, el + Poe2.UiElement.Parent);
                if (parent != 0)
                {
                    if (!slotsByParent.TryGetValue(parent, out var list))
                        slotsByParent[parent] = list = new List<nint>();
                    list.Add(el);
                }
            }

            if (reader.TryReadStruct<StdVector>(el + Poe2.UiElement.Children, out var ch) &&
                ch.First >= 0x10000 && ch.First < 0x7FFFFFFFFFFF && ch.Last >= ch.First)
            {
                var n = ((long)ch.Last - (long)ch.First) / 8;
                if (n is > 0 and <= 4096)
                {
                    var cl = new List<nint>((int)n);
                    for (long i = 0; i < n; i++)
                    {
                        var c = Ptr(reader, ch.First + (nint)(i * 8));
                        if (c != 0) { cl.Add(c); queue.Enqueue(c); }
                    }
                    childrenMap[el] = cl;
                }
            }
        }

        Console.WriteLine($"  Visited {visited.Count} visible elements, found {slotsByParent.Count} slot container(s).");
        foreach (var (grid, slots) in slotsByParent.OrderByDescending(kv => kv.Value.Count))
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var sl in slots)
            {
                if (!live.TryUiElementRect(sl, 1920f, 1080f, out var sx, out var sy, out var sw, out var sh)) continue;
                if (sx < minX) minX = sx;
                if (sy < minY) minY = sy;
                if (sx + sw > maxX) maxX = sx + sw;
                if (sy + sh > maxY) maxY = sy + sh;
            }

            var labels = new List<string>();
            var cur = grid;
            for (var up = 0; up < 6 && cur != 0; up++)
            {
                if (textsMap.TryGetValue(cur, out var t)) labels.Add($"[^{up}]{t}");
                if (childrenMap.TryGetValue(cur, out var kids))
                    foreach (var k in kids)
                        if (textsMap.TryGetValue(k, out var kt)) labels.Add($"[^{up}/c]{kt}");
                cur = Ptr(reader, cur + Poe2.UiElement.Parent);
            }

            Console.WriteLine($"  Grid 0x{grid:X}: slots={slots.Count} rect=({minX:0},{minY:0}..{maxX:0},{maxY:0}) labels=[{string.Join(" | ", labels.Distinct().Take(12))}]");
        }
    }

    private static nint ResolveComp(MemoryReader reader, nint entity, string name)
    {
        var det = Ptr(reader, entity + Poe2.Entity.EntityDetailsPtr);
        var lkp = det == 0 ? 0 : Ptr(reader, det + Poe2.EntityDetails.ComponentLookUpPtr);
        if (lkp == 0 || !reader.TryReadStruct<StdVector>(lkp + Poe2.ComponentLookUp.NameAndIndexBucket, out var vec)) return 0;
        if (!reader.TryReadStruct<StdVector>(entity + Poe2.Entity.ComponentList, out var comps)) return 0;
        var span = (long)vec.Last - (long)vec.First;
        if (vec.First == 0 || span <= 0 || span > 0x2000) return 0;
        var n = (int)(span / Poe2.ComponentLookUp.EntryStride);
        for (var i = 0; i < n; i++)
        {
            var e = vec.First + (nint)(i * Poe2.ComponentLookUp.EntryStride);
            var np = Ptr(reader, e);
            if (np == 0) continue;
            var cname = reader.ReadStringUtf8(np, 32);
            if (!string.Equals(cname, name, StringComparison.Ordinal)) continue;
            if (!reader.TryReadStruct<int>(e + 8, out var idx) || idx < 0) return 0;
            return Ptr(reader, comps.First + (nint)(idx * 8));
        }
        return 0;
    }

    private static string ReadMeta(MemoryReader reader, nint entity)
    {
        var det = Ptr(reader, entity + Poe2.Entity.EntityDetailsPtr);
        return det == 0 ? "" : ReadStdWString(reader, det + Poe2.EntityDetails.Name);
    }

    private static string ReadStdWString(MemoryReader reader, nint addr)
    {
        if (!reader.TryReadStruct<nint>(addr, out var buf)) return "";
        if (!reader.TryReadStruct<long>(addr + 16, out var len) || len is <= 0 or > 256) return "";
        if (!reader.TryReadStruct<long>(addr + 24, out var cap) || cap < len || cap > 4096) return "";
        var dataPtr = cap >= 8 ? buf : addr;
        return dataPtr < 0x10000 ? "" : reader.ReadStringUtf16(dataPtr, (int)len);
    }
}
