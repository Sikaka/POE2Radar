using POE2Radar.Core.Game;
using POE2Radar.Overlay.Localization;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

public sealed partial class OverlayRenderer
{
    private static readonly Color4 TrialAccent = new(0.53f, 0.95f, 0.68f, 1f);
    private static readonly Color4 TrialForecast = new(0.67f, 0.83f, 0.72f, 0.78f);
    private static readonly Color4 TrialGold = new(0.96f, 0.80f, 0.53f, 1f);
    private static readonly Color4 TrialMuted = new(0.77f, 0.75f, 0.70f, 1f);
    private static readonly Color4 TrialDark = new(0.08f, 0.075f, 0.065f, 0.95f);
    private IDWriteTextFormat? _trialHeading, _trialBody, _trialLabel, _trialCaption;
    private float _trialTextScale;
    private string _trialTextLang = "";

    private void DrawSekhemas(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.SekhemasPlan is not { } plan || plan.Route.Count == 0 || plan.GraphBounds is not { } graph) return;
        var scale = Math.Clamp(ctx.WindowHeight / 1080f, 0.65f, 1.6f);
        EnsureTrialText(scale);

        // Follow the actual graph connections. Bright solid strokes are revealed rooms; the softer
        // dashed continuation is provisional because the game hasn't exposed those room details.
        var firstUnrevealedLayer = plan.Choices.Where(c => c.Recommended && c.Room.Type.Length == 0)
            .Select(c => c.Room.Id.Layer).DefaultIfEmpty(int.MaxValue).Min();
        var previous = plan.CurrentRoom;
        foreach (var id in plan.Route)
        {
            var choice = plan.Choices.First(c => c.Room.Id == id);
            var room = choice.Room;
            if (previous.Rect is { } a && room.Rect is { } b)
                DrawTrialConnection(rt, a, b, room.Id.Layer >= firstUnrevealedLayer, scale);
            previous = room;
        }

        foreach (var choice in plan.Choices)
        {
            var room = choice.Room;
            if (room.Rect is not { } rect) continue;
            var center = TrialCenter(rect);
            var radius = MathF.Min(rect.W, rect.H) * 0.46f;
            var revealed = room.Type.Length > 0;
            if (choice.Recommended)
                DrawTrialRoomRing(rt, center, radius, choice.Selectable, room.Id.Layer < firstUnrevealedLayer, scale);

            // Label every revealed future room so the other branches can be compared without hovering.
            // Keep available and recommended rooms brighter than further-away alternatives.
            if (revealed && room.Type != "Boss")
                DrawTrialRoomLabel(rt, center, radius, room.Type, choice.Recommended, choice.Selectable,
                    room.Affliction.Length > 0, scale);
        }

        var nextRoom = plan.Choices.First(c => c.Room.Id == plan.Route[0]).Room;
        DrawTrialRecommendation(rt, ctx, plan, nextRoom, graph, scale);
    }

    private static NumVec2 TrialCenter(SekhemasAdvisor.ScreenRect rect) => new(rect.X + rect.W * 0.5f, rect.Y + rect.H * 0.5f);

    private void DrawTrialConnection(ID2D1RenderTarget rt, SekhemasAdvisor.ScreenRect from, SekhemasAdvisor.ScreenRect to,
        bool provisional, float scale)
    {
        var start = TrialCenter(from);
        var end = TrialCenter(to);
        var delta = end - start;
        var distance = delta.Length();
        if (distance <= 1f) return;
        var direction = delta / distance;
        var first = MathF.Min(from.W, from.H) * 0.46f;
        var last = MathF.Min(to.W, to.H) * 0.46f;
        if (first + last >= distance - 2f) return;
        start += direction * first;
        end -= direction * last;
        var length = NumVec2.Distance(start, end);
        if (!provisional)
        {
            _bStyle!.Color = TrialDark;
            rt.DrawLine(start, end, _bStyle, 5f * scale);
            _bStyle.Color = TrialAccent;
            rt.DrawLine(start, end, _bStyle, 2.6f * scale);
            return;
        }
        _bStyle!.Color = TrialForecast;
        var dash = 6f * scale;
        for (var offset = 0f; offset < length; offset += dash * 1.65f)
            rt.DrawLine(start + direction * offset, start + direction * Math.Min(offset + dash, length), _bStyle, 1.8f * scale);
    }

    private void DrawTrialRoomRing(ID2D1RenderTarget rt, NumVec2 center, float radius, bool immediate, bool confirmed, float scale)
    {
        if (confirmed || immediate)
        {
            _bStyle!.Color = TrialDark;
            rt.DrawEllipse(new Ellipse(center, radius, radius), _bStyle, (immediate ? 6f : 4f) * scale);
            _bStyle.Color = TrialAccent;
            rt.DrawEllipse(new Ellipse(center, radius, radius), _bStyle, (immediate ? 3.2f : 2f) * scale);
            return;
        }

        _bStyle!.Color = TrialForecast;
        const int segments = 16;
        for (var i = 0; i < segments; i++)
        {
            var start = MathF.Tau * i / segments;
            var end = start + MathF.Tau / segments * 0.55f;
            var a = center + new NumVec2(MathF.Cos(start), MathF.Sin(start)) * radius;
            var b = center + new NumVec2(MathF.Cos(end), MathF.Sin(end)) * radius;
            rt.DrawLine(a, b, _bStyle, 1.7f * scale);
        }
    }

    private void DrawTrialRoomLabel(ID2D1RenderTarget rt, NumVec2 center, float radius, string name,
        bool recommended, bool selectable, bool afflicted, float scale)
    {
        name = UiText.T(name);
        var width = Math.Max(54f, name.Sum(c => c >= 0x2E80 ? 13f : 7.1f) + 12f) * scale;
        var height = 18f * scale;
        var x = center.X - width * 0.5f;
        var y = center.Y + radius * 0.66f;
        _bStyle!.Color = TrialDark;
        rt.FillRectangle(new RawRectF(x, y, x + width, y + height), _bStyle);
        _bStyle.Color = recommended ? TrialAccent : selectable ? afflicted ? TrialGold : ColText : TrialMuted;
        rt.DrawText(name, _trialLabel!, new Rect(x, y, width, height), _bStyle, DrawTextOptions.Clip);
        if (recommended)
        {
            _bStyle.Color = TrialAccent;
            rt.DrawLine(new NumVec2(x, y + height), new NumVec2(x + width, y + height), _bStyle, 1.4f * scale);
        }
    }

    private void DrawTrialRecommendation(ID2D1RenderTarget rt, RenderContext ctx, SekhemasAdvisor.Plan plan,
        SekhemasAdvisor.Room next, SekhemasAdvisor.ScreenRect graph, float scale)
    {
        // Use the empty space just above the graph. On smaller/scaled maps, keep the same card
        // centered over the room columns and limit its width to the native graph.
        var width = MathF.Min(graph.W, 790f * scale);
        var height = 72f * scale;
        if (width < 260f || graph.Y < height + 12f * scale) return;
        var x = Math.Clamp(graph.X + (graph.W - width) * 0.5f, 4f, Math.Max(4f, ctx.WindowWidth - width - 4f));
        var y = graph.Y - height - 14f * scale;
        var inset = 14f * scale;
        var panel = new RawRectF(x, y, x + width, y + height);
        _bStyle!.Color = TrialDark;
        rt.FillRectangle(panel, _bStyle);
        _bStyle.Color = new Color4(0.65f, 0.58f, 0.40f, 0.9f);
        rt.DrawRectangle(panel, _bStyle, 1f * scale);
        _bStyle.Color = TrialAccent;
        rt.FillRectangle(new RawRectF(x, y, x + 3f * scale, y + height), _bStyle);

        var contentWidth = width - 2 * inset;
        var rewardX = x + inset + contentWidth * 0.31f;
        var afflictionX = x + inset + contentWidth * 0.64f;
        var headingY = y + 5f * scale;
        var valueY = y + 21f * scale;
        var profile = plan.Profile switch
        {
            SekhemasAdvisor.Profile.PreserveHonour => "Preserve honour",
            SekhemasAdvisor.Profile.NoHit => "No-hit",
            _ => plan.Profile.ToString()
        };
        TrialText(rt, "Recommended next", _trialCaption!, x + inset, headingY, contentWidth * 0.31f, 15f * scale, TrialAccent);
        TrialText(rt, next.Type.Length > 0 ? next.Type : "Unrevealed room", _trialHeading!, x + inset, valueY, contentWidth * 0.31f - 6 * scale, 26f * scale, ColText);
        TrialText(rt, "Reward", _trialCaption!, rewardX, headingY, contentWidth * 0.33f, 15f * scale, TrialMuted);
        TrialText(rt, next.Reward.Length > 0 ? next.Reward : "Unrevealed", _trialBody!, rewardX, valueY + 2 * scale, contentWidth * 0.33f - 6 * scale, 23f * scale, TrialGold);
        TrialText(rt, "Affliction", _trialCaption!, afflictionX, headingY, contentWidth * 0.36f, 15f * scale, TrialMuted);
        TrialText(rt, next.Affliction.Length > 0 ? GameLocale.Landmark(next.Affliction) : next.Type.Length > 0 ? "None shown" : "Unrevealed",
            _trialBody!, afflictionX, valueY + 2 * scale, contentWidth * 0.36f, 23f * scale, next.Affliction.Length > 0 ? TrialGold : ColText);

        var footerY = y + 51f * scale;
        TrialText(rt, profile, _trialCaption!, x + inset, footerY, contentWidth * 0.31f, 16f * scale, TrialMuted);
        _bStyle.Color = TrialAccent;
        var legend = new NumVec2(rewardX, footerY + 8f * scale);
        rt.DrawLine(legend, legend + new NumVec2(22f * scale, 0), _bStyle, 2f * scale);
        TrialText(rt, "Revealed route", _trialCaption!, rewardX + 29f * scale, footerY, contentWidth * 0.33f - 29f * scale, 16f * scale, TrialMuted);
        _bStyle.Color = TrialForecast;
        var future = new NumVec2(afflictionX, footerY + 8f * scale);
        rt.DrawLine(future, future + new NumVec2(7f * scale, 0), _bStyle, 1.8f * scale);
        rt.DrawLine(future + new NumVec2(12f * scale, 0), future + new NumVec2(19f * scale, 0), _bStyle, 1.8f * scale);
        TrialText(rt, "Unrevealed route", _trialCaption!, afflictionX + 27f * scale, footerY, contentWidth * 0.36f - 27f * scale, 16f * scale, TrialMuted);
    }

    private void TrialText(ID2D1RenderTarget rt, string text, IDWriteTextFormat format,
        float x, float y, float width, float height, Color4 color)
    {
        if (width <= 0 || height <= 0) return;
        _bStyle!.Color = color;
        rt.DrawText(UiText.T(text), format, new Rect(x, y, width, height), _bStyle, DrawTextOptions.Clip);
    }

    private void EnsureTrialText(float scale)
    {
        if (_trialHeading != null && MathF.Abs(scale - _trialTextScale) < 0.04f && _trialTextLang == GameLocale.Language) return;
        DisposeTrialText();
        var factory = _window.DWriteFactory;
        _trialTextScale = scale;
        _trialTextLang = GameLocale.Language;
        var loc = GameLocale.DWriteLocale;
        _trialHeading = factory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 23f * scale, loc);
        _trialBody = factory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 17f * scale, loc);
        _trialCaption = factory.CreateTextFormat("Segoe UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12f * scale, loc);
        _trialLabel = factory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 12.5f * scale, loc);
        _trialLabel.TextAlignment = TextAlignment.Center;
        _trialLabel.ParagraphAlignment = ParagraphAlignment.Center;
    }

    private void DisposeTrialText()
    {
        _trialHeading?.Dispose(); _trialHeading = null;
        _trialBody?.Dispose(); _trialBody = null;
        _trialLabel?.Dispose(); _trialLabel = null;
        _trialCaption?.Dispose(); _trialCaption = null;
    }
}
