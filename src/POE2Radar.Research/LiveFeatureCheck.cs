using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>Read-only checks of the newly integrated encounter, room and gear readers on a loaded area.</summary>
internal static class LiveFeatureCheck
{
    public static int Run(ProcessHandle process, MemoryReader reader, bool sampleDistant,
        bool sampleExpedition = false, bool sampleItems = false, bool sampleCommunity = false)
    {
        var slot = AobScanner.FindGameStateSlots(process, reader)
            .FirstOrDefault(s => new Poe2Live(reader, s).TryResolve(out _, out _, out _));
        var live = new Poe2Live(reader, slot);
        if (slot == 0 || !live.TryResolve(out var state, out var area, out var player)) return 1;
        var hash = live.AreaHash(area);
        var terrain = live.Terrain(area);
        var awake = live.Entities(area, player);
        Console.WriteLine($"Area {live.AreaCode(area)} / {live.AreaName(area)}, instance {hash}; awake dots={awake.Count}");
        var shrines = awake.Where(e => e.Metadata.StartsWith("Metadata/Shrines/", StringComparison.OrdinalIgnoreCase)).ToArray();
        Console.WriteLine($"  Shrine sample: {shrines.Length} visible shrine entities");
        foreach (var entity in shrines.Take(8))
        {
            var used = live.ReadShrineUsedState(entity.Address);
            Console.WriteLine($"    {entity.Metadata}, used={used?.ToString() ?? "unreadable"}, icon complete={entity.IconComplete}");
        }
        VerifySleepingMap(reader, area, live.AwakeOffset);
        VerifyRoomGraph(reader, area, terrain);
        VerifyTileDetails(reader, area + live.TerrainOffset);
        if (terrain != null)
        {
            var beforeReads = reader.ReadCount;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var tiles = live.Landmarks(area, terrain);
            var scanReads = reader.ReadCount - beforeReads;
            var scanMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var rooms = live.Landmarks(area, terrain, includeRooms: true);
            Console.WriteLine($"  Landmarks: {tiles.Count} default, {rooms.Count - tiles.Count} additional room markers; " +
                $"{tiles.Count(l => l.ExactAnchor)} exact anchors, {scanReads} memory reads in {scanMs:F1} ms");
            foreach (var mark in tiles.Where(l => l.ExactAnchor || l.Objective != null))
                Console.WriteLine($"    {(mark.ExactAnchor ? "anchor" : "feature")} {mark.CuratedName} @ {mark.Center}: {mark.Path} [{mark.Objective?.Id}]");
            foreach (var dot in awake.Where(e => e.MinimapIconId != null || CampaignPoiCatalog.MatchEntity(live.AreaCode(area), e.Metadata) != null))
                Console.WriteLine($"    POI {dot.MinimapIconId ?? "metadata"} @ {dot.Grid}: {dot.Metadata}");
            foreach (var room in rooms.Where(r => r.Path.EndsWith(".arm", StringComparison.OrdinalIgnoreCase)).Take(12))
                Console.WriteLine($"    {room.CuratedName} @ {room.Center}: {room.Path}");
            if (sampleCommunity)
            {
                var community = live.Landmarks(area, terrain, includeRooms: true, includeCommunity: true);
                var onWalkable = community.Count(m =>
                {
                    int x = (int)m.Center.X, y = (int)m.Center.Y;
                    return x >= 0 && y >= 0 && x < terrain.Width && y < terrain.Height && terrain.Walkable[y * terrain.Width + x] != 0;
                });
                Console.WriteLine($"    Expanded landmarks: {community.Count} markers, {onWalkable} on walkable cells, {community.Count(m => m.Community)} community objectives");
                foreach (var marker in community.Where(m => m.Community).Take(16))
                    Console.WriteLine($"    Community: {marker.CuratedName} @ {marker.Center}: {marker.Path}");
            }
        }
        if (sampleExpedition)
        {
            var expedition = new Poe2Expedition(reader);
            var snapshot = expedition.Read(live, state, area, live.AreaCode(area), awake);
            Console.WriteLine($"  Expedition: encountered={snapshot.HasEncounter}, detonated={snapshot.Detonated}, counter={snapshot.CounterVerified}, explosives={snapshot.RemainingExplosives}/{snapshot.TotalExplosives}");
            Console.WriteLine($"    Remnants={snapshot.Remnants.Count}, readable mods={snapshot.Remnants.Count(r => r.Mods.Count > 0)}, markers={snapshot.Targets.Count}, placed={snapshot.PlacedExplosives.Count}, radius={snapshot.AutoRadiusGrid:F1}, range={snapshot.AutoRangeGrid:F1}");
            foreach (var target in snapshot.Targets.Take(12)) Console.WriteLine($"    {target.Kind} @ {target.Grid}: {target.SubMeta}");
        }

        // Check the actual hover reader, and compare its item identity against both candidate UiElement slots.
        using var windowProcess = System.Diagnostics.Process.GetProcessById(process.ProcessId);
        var hwnd = windowProcess.MainWindowHandle;
        if (hwnd != 0 && Win.GetClientRect(hwnd, out var rect))
        {
            var width = rect.right - rect.left;
            var height = rect.bottom - rect.top;
            if (sampleItems)
            {
                var panels = live.ReadOpenItemPanels(state, width, height);
                Console.WriteLine($"  Vendor/stash: {panels.Count} verified slots, {panels.Count(s => s.Item.Mods.Count > 0)} with readable affixes");
                foreach (var item in panels.Take(12))
                    Console.WriteLine($"    {item.Panel}: {item.Item.BaseName} ({item.Item.Rarity}), sockets={item.Item.Sockets}, mods={item.Item.Mods.Count}, current={live.ItemSlotStillVisible(item.Element, item.Item.ItemAddr)}");
                var valuation = live.ScanOpenItemPanels(state, width, height, valuation: true, includeInventory: true, inspectMods: false);
                var valueSlots = valuation.Slots.Where(s => s.InViewport && s.Panel is UiItemPanelKind.Stash or UiItemPanelKind.Inventory).ToArray();
                Console.WriteLine($"  Stash valuation: {valueSlots.Length} visible slots, complete={valuation.Complete}");
                foreach (var item in valueSlots.Take(12))
                    Console.WriteLine($"    {item.Panel}: {item.Item.BaseName} ×{item.Item.Stack} ({item.Item.Rarity}), current={live.ItemSlotStillVisible(item.Element, item.Item.ItemAddr)}");
            }
            if (Win.GetCursorPos(out var cursor) && Win.ScreenToClient(hwnd, ref cursor))
            {
                var hover = live.ReadHoveredItem(state, width, height, cursor.X, cursor.Y);
                if (hover is { } item)
                {
                    Console.WriteLine($"  Hover: {item.Name} ({item.Rarity}), item=0x{item.Item:X}");
                    var inspection = live.InspectItem(item.Item, item.Identified);
                    if (inspection != null)
                        Console.WriteLine($"    Item level={inspection.ItemLevel}, sockets={inspection.SocketCount}, explicit mods={inspection.Affixes.Count(a => a.Kind == Poe2Live.AffixKind.Explicit)}");
                    VerifyItemSlots(reader, state, item.Item);
                }
                else Console.WriteLine("  Hover: no visible item slot under cursor");
            }
            var rewards = live.ReadRitualRewards(state, width, height);
            Console.WriteLine($"  Ritual / War Spoils / War Provisions rewards: {rewards.Count}");
            foreach (var reward in rewards.Take(12)) Console.WriteLine($"    {reward.Name} ×{reward.Stack} ({reward.Rarity})");
            var battlefield = live.ReadBattlefield(state, width, height);
            Console.WriteLine($"  Battlefield: open={battlefield.Open}, player slots={battlefield.PlayerSlots.Count}, enemy squads={battlefield.EnemySquads.Count}");
            if (battlefield.Open)
            {
                var plan = BattlefieldAdvisor.Solve(battlefield, battlefield.SiegeAvailable);
                foreach (var assigned in plan.Badges) Console.WriteLine($"    #{assigned.Slot.SlotIndex} {assigned.Slot.Troop.Name}: {assigned.TargetCode} ({assigned.Reason})");
            }
            if (SekhemasAdvisor.IsTrial(live.AreaCode(area)))
            {
                var floor = live.ReadSekhemas(state, width, height);
                var trial = floor == null ? null : SekhemasAdvisor.Solve(floor, SekhemasAdvisor.Profile.Balanced);
                Console.WriteLine($"  Sekhemas: rooms={floor?.Rooms.Count ?? 0}, links={floor?.Links.Count ?? 0}, route={trial?.Route.Count ?? 0}");
                if (floor != null)
                    foreach (var room in floor.Rooms)
                        Console.WriteLine($"    {room.Id.Layer}.{room.Id.Index} {room.Type} | {room.Reward} | {room.Affliction}, rect={room.Rect != null}");
                foreach (var dot in awake)
                    if (SekhemasAdvisor.EntityMarker(dot) is { } marker) Console.WriteLine($"    {marker.Label} at {marker.Grid}");
            }
        }
        foreach (var entity in awake.Where(e => e.Metadata.Contains("Expedition2Encounter", StringComparison.OrdinalIgnoreCase)))
        {
            var monolith = live.ReadMonolith(entity.Address);
            Console.WriteLine($"  Expedition: resolved={monolith.Resolved}, unique={monolith.IsUnique}, holes={monolith.HoleCount}, anchor={monolith.AnchorIdx}, position={monolith.AnchorPos}");
        }
        if (sampleDistant && terrain != null)
        {
            Console.WriteLine("  Sampling bounded distant-entity reader for up to eight seconds…");
            var until = Environment.TickCount64 + 8000;
            var best = new List<Poe2Live.EntityDot>();
            while (Environment.TickCount64 < until)
            {
                if (!live.TryResolve(out _, out var current, out _) || current != area || live.AreaHash(current) != hash) break;
                var dots = new List<Poe2Live.EntityDot>(awake);
                live.AppendDistantEntities(dots, area, hash, terrain, true);
                var distant = dots.Where(e => e.Address == 0).ToList();
                if (distant.Count > best.Count) best = distant;
                if (distant.Count > 0) break;
                Thread.Sleep(20);
            }
            Console.WriteLine($"  Distant reader: {best.Count} published markers, {best.Count(e => e.Category == Poe2Live.EntityCategory.Monster)} monsters, {best.Count(e => e.Category == Poe2Live.EntityCategory.Chest)} chests");
            foreach (var dot in best.Take(6)) Console.WriteLine($"    {dot.Metadata} at {dot.Grid}, HP={dot.HpCur}/{dot.HpMax}");
        }
        return live.TryResolve(out _, out var endArea, out _) && endArea == area && live.AreaHash(endArea) == hash ? 0 : 1;
    }

    private static void VerifyTileDetails(MemoryReader reader, nint terrain)
    {
        if (!Vector(reader, terrain + Poe2.Terrain.TileDetailsPtr, Poe2.TileStructureSize, 1000000, out var first, out var count)) return;
        var files = new HashSet<nint>();
        var named = 0;
        var sample = new List<string>();
        // PR #15 reported a short TgtDetail name at TgtFile+0x28 -> StdWString+0x00.
        for (var i = 0; i < Math.Min(count, 20000) && files.Count < 128; i++)
        {
            var file = Ptr(reader, first + i * Poe2.TileStructureSize + Poe2.TileStructure.TgtFilePtr);
            if (file == 0 || !files.Add(file)) continue;
            var detail = Ptr(reader, file + Poe2.TgtFileStruct.TgtDetailPtr);
            var name = detail == 0 ? "" : ReadWString(reader, detail + Poe2.TgtDetailStruct.Name);
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) continue;
            named++;
            if (sample.Count < 5) sample.Add($"'{name}' from {ReadWString(reader, file + Poe2.TgtFileStruct.TgtPath)}");
        }
        Console.WriteLine($"  TgtFile+0x28 detail names: {named}/{files.Count} distinct sampled tile files");
        foreach (var s in sample) Console.WriteLine($"    {s}");
    }

    private static void VerifySleepingMap(MemoryReader reader, nint area, int awakeOffset)
    {
        var offset = awakeOffset + Poe2.AreaInstance.SleepingEntities - Poe2.AreaInstance.AwakeEntities;
        var head = Ptr(reader, area + offset);
        if (head == 0 || !reader.TryReadStruct<int>(area + offset + 8, out var count) ||
            !reader.TryReadStruct<byte>(head + Poe2.StdMapNode.IsNil, out var sentinel) || sentinel != 1)
        {
            Console.WriteLine($"  Sleeping map +0x{offset:X}: unreadable or invalid header");
            return;
        }
        var queue = new Queue<nint>(); queue.Enqueue(Ptr(reader, head + Poe2.StdMapNode.Parent));
        var visited = new HashSet<nint>();
        var sampled = 0; var matched = 0;
        while (queue.TryDequeue(out var node) && visited.Count < 256)
        {
            if (node == 0 || node == head || !visited.Add(node) ||
                !reader.TryReadStruct<byte>(node + Poe2.StdMapNode.IsNil, out var nil) || nil != 0) continue;
            queue.Enqueue(Ptr(reader, node + Poe2.StdMapNode.Left));
            queue.Enqueue(Ptr(reader, node + Poe2.StdMapNode.Right));
            var entity = Ptr(reader, node + Poe2.StdMapNode.ValueEntityPtr);
            if (entity == 0 || !reader.TryReadStruct<uint>(node + Poe2.StdMapNode.KeyId, out var key)) continue;
            sampled++;
            if (reader.TryReadStruct<uint>(entity + Poe2.Entity.Id, out var id) && key == id) matched++;
        }
        Console.WriteLine($"  Sleeping map +0x{offset:X}: count={count}, {matched}/{sampled} sampled map keys match live entity IDs");
    }

    private static void VerifyRoomGraph(MemoryReader reader, nint area, Poe2Live.TerrainData? terrain)
    {
        if (!Vector(reader, area + Poe2.AreaInstance.AreaGraphs, Poe2.AreaGraph.Stride, 64, out var graphs, out var count))
        {
            Console.WriteLine($"  AreaGraph +0x{Poe2.AreaInstance.AreaGraphs:X}: no valid populated graph vector in this area");
            return;
        }
        var rooms = 0; var valid = 0; var samples = new List<string>();
        for (var i = 0; i < count; i++)
        {
            if (!Vector(reader, graphs + i * Poe2.AreaGraph.Stride + Poe2.AreaGraph.Rooms, Poe2.AreaGraphRoom.Stride, 4096,
                    out var first, out var length)) continue;
            rooms += length;
            for (var j = 0; j < Math.Min(length, 256); j++)
            {
                var room = first + j * Poe2.AreaGraphRoom.Stride;
                var descriptor = Ptr(reader, room + Poe2.AreaGraphRoom.Descriptor);
                if (descriptor == 0) continue;
                var path = ReadWString(reader, descriptor + Poe2.AreaGraphRoom.DescriptorName);
                if (!path.EndsWith(".arm", StringComparison.OrdinalIgnoreCase) ||
                    !reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MinTile, out var minX) ||
                    !reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MinTile + 4, out var minY) ||
                    !reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MaxTile, out var maxX) ||
                    !reader.TryReadStruct<int>(room + Poe2.AreaGraphRoom.MaxTile + 4, out var maxY) || minX < 0 || minY < 0 || maxX < minX || maxY < minY) continue;
                if (terrain != null && (maxX >= terrain.Width / Poe2.Terrain.TileGridCells || maxY >= terrain.Height / Poe2.Terrain.TileGridCells)) continue;
                valid++;
                if (samples.Count < 5) samples.Add($"    [{minX},{minY}..{maxX},{maxY}] {path}");
            }
        }
        Console.WriteLine($"  AreaGraph +0x{Poe2.AreaInstance.AreaGraphs:X}: {count} graphs, {rooms} rooms, {valid} validated .arm paths and bounding boxes");
        foreach (var sample in samples) Console.WriteLine(sample);
    }

    private static void VerifyItemSlots(MemoryReader reader, nint state, nint item)
    {
        var root = Ptr(reader, state + Poe2.InGameState.UiRoot);
        var queue = new Queue<nint>(); queue.Enqueue(root);
        var seen = new HashSet<nint>();
        var primaryCount = 0; var fallbackCount = 0;
        while (queue.TryDequeue(out var el) && seen.Count < 20000)
        {
            if (el == 0 || !seen.Add(el)) continue;
            if (el != root && (!reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) ||
                (flags & (1u << Poe2.UiElement.FlagVisibleBit)) == 0)) continue;
            if (Ptr(reader, el + Poe2.Ritual.TileSlotItem) == item) primaryCount++;
            if (Ptr(reader, el + Poe2.Ritual.AlternateTileSlotItem) == item) fallbackCount++;
            var first = Ptr(reader, el + Poe2.UiElement.Children);
            var end = Ptr(reader, el + Poe2.UiElement.ChildrenEnd);
            var count = (end - first) / 8;
            if (first != 0 && count is > 0 and <= 4096)
                for (var i = 0; i < count; i++) queue.Enqueue(Ptr(reader, first + i * 8));
        }
        Console.WriteLine($"    Visible slot references to hovered item: +0x{Poe2.Ritual.TileSlotItem:X}={primaryCount}, +0x{Poe2.Ritual.AlternateTileSlotItem:X}={fallbackCount}");
    }

    private static bool Vector(MemoryReader reader, nint address, int stride, int limit, out nint first, out int count)
    {
        first = 0; count = 0;
        if (!reader.TryReadStruct<StdVector>(address, out var vector) || vector.First < 0x10000 || vector.Last <= vector.First ||
            vector.Last > vector.End || vector.End >= 0x7FFFFFFFFFFF) return false;
        var bytes = (long)vector.Last - vector.First;
        if (bytes % stride != 0 || bytes / stride > limit) return false;
        first = vector.First; count = (int)(bytes / stride); return true;
    }

    private static nint Ptr(MemoryReader reader, nint address) => reader.TryReadStruct<nint>(address, out var pointer) &&
        pointer >= 0x10000 && pointer < 0x7FFFFFFFFFFF ? pointer : 0;

    private static string ReadWString(MemoryReader reader, nint address)
    {
        if (!reader.TryReadStruct<int>(address + 0x10, out var length) || length is < 1 or > 512) return "";
        var pointer = length < 8 ? address : Ptr(reader, address);
        return pointer == 0 ? "" : reader.ReadStringUtf16(pointer, length);
    }
}
