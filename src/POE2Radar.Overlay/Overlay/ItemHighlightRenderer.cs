using POE2Radar.Core.Game;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace POE2Radar.Overlay;

/// <summary>
/// Renders highlighted borders, corner badges, and the contextual quick-toggle bar over open
/// NPC vendor and Stash / Guild Stash UI panels using Direct2D. Purely visual and read-only.
/// </summary>
internal static class ItemHighlightRenderer
{
    private const float QuickBarH = 22f;
    private const float QuickBarPad = 5f;

    public static void Draw(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        RenderContext ctx,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor)
    {
        if (ctx.ItemHighlights is not { PanelOpen: true } hl) return;

        foreach (var slot in hl.Slots)
        {
            if (slot.W < 8f || slot.H < 8f) continue;

            var inner = new Vortice.RawRectF(slot.X + 1.5f, slot.Y + 1.5f, slot.X + slot.W - 1.5f, slot.Y + slot.H - 1.5f);
            bStyle.Color = parseColor(slot.Color, 0.14f);
            rt.FillRectangle(inner, bStyle);

            bStyle.Color = parseColor(slot.Color, 0.95f);
            rt.DrawRectangle(inner, bStyle, 2.2f);

            if (!string.IsNullOrWhiteSpace(slot.Badge))
            {
                var maxBadgeW = Math.Max(14f, slot.W - 4f);
                var badgeW = Math.Min(maxBadgeW, slot.Badge.Length * 7.2f + 8f);
                var pill = new Vortice.RawRectF(slot.X + 2f, slot.Y + 2f, slot.X + 2f + badgeW, slot.Y + 17f);
                rt.FillRectangle(pill, bPanel);
                rt.DrawRectangle(pill, bStyle, 1f);
                rt.DrawText(slot.Badge, tf,
                    new Rect(pill.Left + 3f, pill.Top, pill.Right - 1f, pill.Bottom + 1f),
                    bStyle, DrawTextOptions.Clip);
            }
        }

        if (!hl.Settings.ShowQuickBar || hl.PanelKind == UiItemPanelKind.Unknown) return;

        DrawQuickBar(rt, bPanel, bText, bOther, bStyle, tf, ctx, hl, hitRects, parseColor);
    }

    private static void DrawQuickBar(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        RenderContext ctx,
        ItemHighlightRender hl,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor)
    {
        var prefix = hl.PanelKind == UiItemPanelKind.Npc ? "NPC:" : "Stash:";
        var visibleRules = hl.Settings.Rules.Take(6).ToList();

        var totalW = QuickBarPad * 2 + prefix.Length * 7.2f + 6f;
        foreach (var r in visibleRules)
        {
            var lbl = string.IsNullOrWhiteSpace(r.Badge) ? r.Name : r.Badge;
            totalW += lbl.Length * 7.1f + 12f + 4f;
        }
        const float editW = 46f;
        totalW += editW;

        var barW = Math.Min(totalW, Math.Max(180f, ctx.WindowWidth - 16f));
        var x = Math.Clamp(hl.PanelX, 8f, Math.Max(8f, ctx.WindowWidth - 8f - barW));
        var y = hl.PanelY - QuickBarH - 4f;
        if (y < 8f) y = Math.Clamp(hl.PanelY + 4f, 8f, Math.Max(8f, ctx.WindowHeight - QuickBarH - 8f));

        var barRect = new Vortice.RawRectF(x, y, x + barW, y + QuickBarH);
        rt.FillRectangle(barRect, bPanel);
        bStyle.Color = parseColor("#D6B25E", 0.85f);
        rt.DrawRectangle(barRect, bStyle, 1f);

        // Background catch-all pushed first so child buttons take priority under reverse hit-testing.
        hitRects.Add((barRect, "cfg:noop"));

        var cx = x + QuickBarPad;
        var labelW = prefix.Length * 7.2f + 4f;
        rt.DrawText(prefix, tf, new Rect(cx, y + 3f, cx + labelW, y + QuickBarH), bText, DrawTextOptions.Clip);
        cx += labelW + 2f;

        foreach (var r in visibleRules)
        {
            var lbl = string.IsNullOrWhiteSpace(r.Badge) ? r.Name : r.Badge;
            var cw = lbl.Length * 7.1f + 12f;
            if (cx + cw + editW + QuickBarPad > x + barW) break;

            var cRect = new Vortice.RawRectF(cx, y + 2f, cx + cw, y + QuickBarH - 2f);
            var active = hl.Settings.Enabled && r.Enabled;
            if (active)
            {
                bStyle.Color = parseColor(r.Color, 0.16f);
                rt.FillRectangle(cRect, bStyle);
                bStyle.Color = parseColor(r.Color, 0.95f);
            }
            rt.DrawRectangle(cRect, active ? bStyle : bOther, 1f);
            rt.DrawText(lbl, tf, new Rect(cRect.Left + 5f, y + 3f, cRect.Right - 2f, y + QuickBarH),
                active ? bStyle : bOther, DrawTextOptions.Clip);

            hitRects.Add((cRect, $"cfg:hl:toggle:{r.Id}"));
            cx += cw + 4f;
        }

        var editRect = new Vortice.RawRectF(x + barW - QuickBarPad - editW, y + 2f, x + barW - QuickBarPad, y + QuickBarH - 2f);
        bStyle.Color = parseColor("#D6B25E", 0.9f);
        rt.DrawRectangle(editRect, bStyle, 1f);
        rt.DrawText("[Edit]", tf, new Rect(editRect.Left + 3f, y + 3f, editRect.Right, y + QuickBarH),
            bStyle, DrawTextOptions.Clip);
        hitRects.Add((editRect, "cfg:open:highlights"));
    }
}
