using System.Globalization;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    // Steam build 27491293: floor, layer geometry and links verified in Sanctum_1_Foyer_1.
    // The three room-row pointers shifted +8 from the reference layout.
    private const int TrialFloor = 0x318, TrialLayers = 0x30, TrialRoomType = 0x508,
        TrialReward = 0x518, TrialAffliction = 0x528, TrialLinkVector = 0x2C8;
    private nint _trialPanel;
    private nint _trialUiRoot;

    public SekhemasAdvisor.Floor? ReadSekhemas(nint inGameState, float width, float height)
    {
        var root = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (root == 0 || root != _trialUiRoot) { _trialPanel = 0; _trialUiRoot = root; }
        if (root == 0) return null;
        if (_trialPanel != 0 && TryReadTrialPanel(_trialPanel, root, width, height) is { } cached) return cached;
        var hosts = TrialChildren(root, 512);
        if (hosts.Length > 90 && TryTrialHost(hosts[90], root, width, height) is { } preferred) return preferred;
        foreach (var host in hosts)
        {
            if (hosts.Length > 90 && host == hosts[90]) continue;
            if (TryTrialHost(host, root, width, height) is { } floor) return floor;
        }
        _trialPanel = 0;
        return null;
    }

    private SekhemasAdvisor.Floor? TryTrialHost(nint host, nint root, float width, float height)
    {
        if (host == 0 || !IsVisible(host)) return null;
        var floor = Ptr(host + TrialFloor);
        if (floor == 0 || TrialChildren(Ptr(floor + TrialLayers), 16).Length < 2) return null;
        var panel = TrialChildren(host, 128).FirstOrDefault();
        return TryReadTrialPanel(panel, root, width, height);
    }

    private SekhemasAdvisor.Floor? TryReadTrialPanel(nint panel, nint root, float width, float height)
    {
        if (panel == 0 || Ptr(panel + Poe2.UiElement.Self) != panel || !IsVisible(panel)) return null;
        var host = Ptr(panel + Poe2.UiElement.Parent);
        if (host == 0 || Ptr(host + Poe2.UiElement.Parent) != root || !IsVisible(host)) return null;
        var floorObject = Ptr(host + TrialFloor);
        if (floorObject == 0) return null;
        var layers = TrialChildren(Ptr(floorObject + TrialLayers), 16);
        if (layers.Length < 2) return null;
        var panelRoot = TrialChildren(panel, 128).FirstOrDefault();
        var panelChildren = TrialChildren(panelRoot, 128);
        var columns = panelChildren.Length > 1 ? TrialChildren(panelChildren[1], 16) : [];
        var rooms = new List<SekhemasAdvisor.Room>();
        int known = 0;
        for (var layer = 0; layer < layers.Length; layer++)
        {
            var widgets = TrialChildren(layers[layer], 16);
            if (widgets.Length == 0 || (layer == layers.Length - 1 && widgets.Length != 1) ||
                !TrialPosition(layers[layer], out var origin)) return null;
            var visibleWidgets = columns.Length == layers.Length ? TrialChildren(columns[layer], 16) : [];
            for (var index = 0; index < widgets.Length; index++)
            {
                var widget = widgets[index];
                if (!TrialPosition(widget, out var position) || !_reader.TryReadStruct<NumVec2>(widget + Poe2.UiElement.SizeW, out var size) ||
                    !float.IsFinite(size.X) || !float.IsFinite(size.Y) || size.X is < 1 or > 1000 || size.Y is < 1 or > 1000) return null;
                var typeId = TrialRowId(widget, TrialRoomType);
                var rewardId = TrialRowId(widget, TrialReward);
                if (SekhemasCatalog.KnownRoom(typeId)) known++;
                else if (typeId.Length > 0) return null;
                var afflictionId = TrialRowId(widget, TrialAffliction);
                var affliction = afflictionId.Length == 0 ? "" : SekhemasCatalog.AfflictionName(afflictionId) ?? "Unknown affliction";
                SekhemasAdvisor.ScreenRect? rect = null;
                if (visibleWidgets.Length == widgets.Length && TryTrialWidgetRect(visibleWidgets[index], root,
                    width, height, out var roomRect)) rect = roomRect;
                rooms.Add(new(new(layer, index), SekhemasAdvisor.RoomType(typeId), SekhemasAdvisor.RewardName(rewardId),
                    affliction, origin + position + size / 2f, rect));
            }
        }
        // The game leaves unrevealed rooms' table pointers null. A first-floor map can legitimately
        // reveal only the starting room, two layers ahead and the boss. The layer/column/edge shape
        // and known room IDs provide the validation; hidden rooms remain unknown to the scorer.
        if (known < 2 || columns.Length != layers.Length) return null;
        var linkElement = TrialChildren(floorObject, 128).FirstOrDefault();
        var first = Ptr(linkElement + TrialLinkVector);
        var last = Ptr(linkElement + TrialLinkVector + 8);
        var byteCount = (long)last - (long)first;
        if (first == 0 || byteCount is < 24 or > 24 * 256 || byteCount % 24 != 0) return null;
        var raw = new byte[(int)byteCount];
        if (_reader.TryReadBytes(first, raw) != raw.Length) return null;
        var links = new List<SekhemasAdvisor.Link>();
        for (var offset = 0; offset < raw.Length; offset += 24)
        {
            var state = BitConverter.ToInt32(raw, offset + 16);
            if (state == 0) continue;
            if (state is < 1 or > 4) return null;
            var a = NearestTrialRoom(rooms, new(BitConverter.ToSingle(raw, offset), BitConverter.ToSingle(raw, offset + 4)));
            var b = NearestTrialRoom(rooms, new(BitConverter.ToSingle(raw, offset + 8), BitConverter.ToSingle(raw, offset + 12)));
            if (a == null || b == null) continue;
            if (a.Id.Layer > b.Id.Layer) (a, b) = (b, a);
            if (b.Id.Layer == a.Id.Layer + 1) links.Add(new(a.Id, b.Id, state));
        }
        var sources = links.Where(l => l.State == 1).Select(l => l.From).Distinct().ToArray();
        if (sources.Length > 1)
        {
            var visited = links.Where(l => l.State == 3).Select(l => l.To).Distinct().ToArray();
            if (visited.Length > 0) sources = visited.Where(r => r.Layer == visited.Max(v => v.Layer) && sources.Contains(r)).ToArray();
        }
        if (sources.Length != 1 || !IsVisible(panel) || Ptr(host + TrialFloor) != floorObject) return null;
        _trialPanel = panel;
        return new(rooms, links, sources[0], ReadTrialResources(root));
    }

    private static SekhemasAdvisor.Room? NearestTrialRoom(List<SekhemasAdvisor.Room> rooms, NumVec2 point)
    {
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y)) return null;
        return rooms.Where(r => NumVec2.DistanceSquared(r.Center, point) <= 120 * 120)
            .MinBy(r => NumVec2.DistanceSquared(r.Center, point));
    }

    private bool TrialPosition(nint element, out NumVec2 value) =>
        _reader.TryReadStruct<NumVec2>(element + Poe2.UiElement.RelativePos, out value) &&
        float.IsFinite(value.X) && float.IsFinite(value.Y) && MathF.Abs(value.X) < 20000 && MathF.Abs(value.Y) < 20000;

    // The trial canvas nests several scale multipliers. Accumulate each ancestor's local position
    // in screen pixels using its own scale, including the parent's position modifier when requested.
    // Applying the room's scale to the entire parent chain misaligns the icons on the parchment.
    private bool TryTrialWidgetRect(nint widget, nint root, float width, float height, out SekhemasAdvisor.ScreenRect rect)
    {
        rect = default;
        if (widget == 0 || !_reader.TryReadStruct<NumVec2>(widget + Poe2.UiElement.SizeW, out var size) ||
            !float.IsFinite(size.X) || !float.IsFinite(size.Y) || size.X <= 0 || size.Y <= 0) return false;
        var position = NumVec2.Zero;
        var widgetSize = NumVec2.Zero;
        var requestedModifier = false;
        var element = widget;
        for (var depth = 0; element != 0 && depth < 32; depth++)
        {
            if (Ptr(element + Poe2.UiElement.Self) != element || !IsVisible(element) ||
                !TrialPosition(element, out var relative) ||
                !_reader.TryReadStruct<byte>(element + Poe2.UiElement.ScaleIndex, out var index) ||
                !_reader.TryReadStruct<float>(element + Poe2.UiElement.LocalScaleMul, out var multiplier) ||
                !_reader.TryReadStruct<uint>(element + Poe2.UiElement.Flags, out var flags)) return false;
            var (sw, sh) = UiScaleValue(index, multiplier, width, height);
            if (!float.IsFinite(sw) || !float.IsFinite(sh) || sw is <= 0 or > 8 || sh is <= 0 or > 8) return false;
            var scale = new NumVec2(sw, sh);
            if (depth == 0) widgetSize = size * scale;
            if (requestedModifier && _reader.TryReadStruct<NumVec2>(element + Poe2.UiElement.PositionModifier, out var modifier))
                relative += modifier;
            position += relative * scale;
            if (element == root)
            {
                if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || widgetSize.X is < 8 or > 400 ||
                    widgetSize.Y is < 8 or > 400 || position.X + widgetSize.X <= 0 || position.Y + widgetSize.Y <= 0 ||
                    position.X >= width || position.Y >= height) return false;
                rect = new(position.X, position.Y, widgetSize.X, widgetSize.Y);
                return true;
            }
            requestedModifier = (flags & (1u << Poe2.UiElement.FlagModifyPosBit)) != 0;
            element = Ptr(element + Poe2.UiElement.Parent);
        }
        return false;
    }

    private nint[] TrialChildren(nint element, int limit)
    {
        if (element == 0 || !ChildSpan(element, out var first, out var count) || count > limit) return [];
        var result = new nint[(int)count];
        for (var i = 0; i < result.Length; i++) result[i] = Ptr(first + i * 8);
        return result;
    }

    private string TrialRowId(nint element, int offset)
    {
        var row = Ptr(element + offset);
        var text = row == 0 ? 0 : Ptr(row);
        return text == 0 ? "" : _reader.ReadStringUtf16(text, 96);
    }

    private SekhemasAdvisor.Resources? ReadTrialResources(nint root)
    {
        var children = TrialChildren(root, 512);
        if (children.Length <= 13 || !IsVisible(children[13])) return null;
        var slots = TrialChildren(children[13], 32);
        if (slots.Length < 6) return null;
        var values = new int[4];
        for (var i = 0; i < values.Length; i++)
        {
            var leaves = TrialChildren(slots[i], 16);
            if (leaves.Length < 2) return null;
            var text = ReadStdWString(leaves[1] + Poe2.UiElement.Text).Trim().Replace(",", "");
            var number = new string(text.TakeWhile(char.IsAsciiDigit).ToArray());
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out values[i])) return null;
        }
        float? honour = null;
        var bar = TrialChildren(slots[5], 16);
        if (bar.Length >= 2 && _reader.TryReadStruct<float>(slots[5] + Poe2.UiElement.SizeW, out var total) &&
            _reader.TryReadStruct<float>(bar[1] + Poe2.UiElement.SizeW, out var fill) && total > 0 && total < 2000 && fill >= 0 && fill <= total)
            honour = 100f * fill / total;
        return new(values[0], values[1], values[2], values[3], honour);
    }

    // StateMachine states are re-read from the entity on every observation, including dormant objectives.
    private bool TrialObjectiveUsed(nint entity, string metadata)
    {
        if (SekhemasAdvisor.Classify(metadata) is not (SekhemasAdvisor.MarkerKind.Crystal or SekhemasAdvisor.MarkerKind.Lever or SekhemasAdvisor.MarkerKind.Exit)) return false;
        var sm = ResolveComponent(entity, "StateMachine");
        if (sm == 0) return false;
        var first = Ptr(sm + 0x160);
        var end = Ptr(sm + 0x168);
        var bytes = (long)end - (long)first;
        var holder = Ptr(sm + 0x158);
        var names = holder == 0 ? 0 : Ptr(holder + 0x10);
        if (first == 0 || names == 0 || bytes is < 8 or > 8 * 64 || bytes % 8 != 0) return false;
        for (var i = 0; i < bytes / 8; i++)
        {
            if (!_reader.TryReadStruct<long>(first + i * 8, out var value) || value == 0) continue;
            var address = names + i * 0xC0;
            if (!_reader.TryReadStruct<int>(address + 0x10, out var length) || length is < 1 or > 32) continue;
            var namePtr = length < 16 ? address : Ptr(address);
            if (namePtr != 0 && _reader.ReadStringUtf8(namePtr, length) is "deactivated" or "destroyed" or "lever_pull") return true;
        }
        return false;
    }
}
