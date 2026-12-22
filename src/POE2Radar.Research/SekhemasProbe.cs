using POE2Radar.Core;
using POE2Radar.Core.Game;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Research;

internal static class SekhemasProbe
{
    public static int Run(ProcessHandle process, MemoryReader reader)
    {
        var slot = AobScanner.FindGameStateSlots(process, reader)
            .FirstOrDefault(s => new Poe2Live(reader, s).TryResolve(out _, out _, out _));
        var live = new Poe2Live(reader, slot);
        if (slot == 0 || !live.TryResolve(out var state, out var area, out _)) return 1;
        nint Ptr(nint at) => reader.TryReadStruct<nint>(at, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        T Read<T>(nint at) where T : unmanaged => reader.TryReadStruct<T>(at, out var value) ? value : default;
        nint[] Children(nint at, int limit = 512)
        {
            if (at == 0) return [];
            var first = Ptr(at + Poe2.UiElement.Children);
            var bytes = (long)Ptr(at + Poe2.UiElement.ChildrenEnd) - (long)first;
            if (first == 0 || bytes <= 0 || bytes % 8 != 0 || bytes / 8 > limit) return [];
            return Enumerable.Range(0, (int)(bytes / 8)).Select(i => Ptr(first + i * 8)).ToArray();
        }
        string Row(nint widget, int offset)
        {
            var p = Ptr(widget + offset);
            var text = Ptr(p);
            return text == 0 ? "" : reader.ReadStringUtf16(text, 80);
        }
        string Show(nint el) => $"{el:X} flags={Read<uint>(el + Poe2.UiElement.Flags):X} self={Ptr(el + Poe2.UiElement.Self):X} parent={Ptr(el + Poe2.UiElement.Parent):X} kids={Children(el).Length}";
        var root = Ptr(state + Poe2.InGameState.UiRoot);
        var hosts = Children(root);
        Console.WriteLine($"Area {live.AreaCode(area)}, root {root:X} children {hosts.Length}");
        for (var i = 0; i < hosts.Length; i++)
        {
            var host = hosts[i];
            var candidate = Ptr(host + 0x318);
            var layers = Children(Ptr(candidate + 0x30), 16);
            if (i == 90 || layers.Length >= 2 || live.IsVisible(host))
                Console.WriteLine($"Host {i} {Show(host)} floor={candidate:X} layers={layers.Length}");
            if (layers.Length < 2) continue;
            var panel = Children(host).FirstOrDefault();
            Console.WriteLine($"  Panel {Show(panel)}");
            var panelRoot = Children(panel).FirstOrDefault();
            var panelChildren = Children(panelRoot);
            var columns = panelChildren.Length > 1 ? Children(panelChildren[1]) : [];
            Console.WriteLine($"  Visual columns={columns.Length} kids {string.Join(',', columns.Select(c => Children(c).Length))}");
            for (var layer = 0; layer < layers.Length; layer++)
            {
                var el = layers[layer];
                var widgets = Children(el, 16);
                var lpos = Read<NumVec2>(el + Poe2.UiElement.RelativePos);
                Console.WriteLine($"  Layer {layer} {el:X} pos={lpos} rooms={widgets.Length}");
                for (var j = 0; j < widgets.Length; j++)
                {
                    var w = widgets[j];
                    var pos = Read<NumVec2>(w + Poe2.UiElement.RelativePos);
                    var size = Read<NumVec2>(w + Poe2.UiElement.SizeW);
                    Console.WriteLine($"    {j} {w:X} pos={pos} size={size} type={Row(w, 0x508)} reward={Row(w, 0x518)} affliction={Row(w, 0x528)}");
                    if (i == 90 && layer is 1 or 2 && j < 3)
                    {
                        for (var offset = 0x2A0; offset <= 0x800; offset += 8)
                        {
                            var value = Row(w, offset);
                            if (value.Length > 3 && value.Length < 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                                Console.WriteLine($"      row +{offset:X}: {value}");
                        }
                    }
                }
            }
            var link = Children(candidate).FirstOrDefault();
            var first = Ptr(link + 0x2C8);
            var bytes = (long)Ptr(link + 0x2D0) - (long)first;
            Console.WriteLine($"  Links: element={link:X} first={first:X} bytes={bytes}");
            if (bytes is > 0 and <= 6144 && bytes % 24 == 0)
                for (var k = 0; k < bytes / 24; k++)
                {
                    var at = first + k * 24;
                    Console.WriteLine($"    {k} {Read<NumVec2>(at)} -> {Read<NumVec2>(at + 8)} state={Read<int>(at + 16)}");
                }
        }
        var floor = live.ReadSekhemas(state, 1920, 1080);
        var plan = floor == null ? null : SekhemasAdvisor.Solve(floor, SekhemasAdvisor.Profile.Balanced);
        Console.WriteLine($"Reader rooms={floor?.Rooms.Count ?? 0}, links={floor?.Links.Count ?? 0}, route={plan?.Route.Count ?? 0}");
        if (floor != null && plan != null)
        {
            Console.WriteLine($"Current {floor.Current}; visible room rectangles {floor.Rooms.Count(r => r.Rect != null)}/{floor.Rooms.Count}; resources {floor.Resources}");
            foreach (var id in plan.Route)
            {
                var room = floor.Rooms.First(r => r.Id == id);
                Console.WriteLine($"  Recommended {room.Id.Layer}.{room.Id.Index} {room.Type} | {room.Reward} | {room.Affliction} rect={room.Rect}");
            }
        }
        return 0;
    }
}
