using System.Globalization;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Items;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace POE2Radar.Overlay;

/// <summary>
/// Floating native Direct2D configuration panel toggled via the <c>[Cfg]</c> HUD chip or <c>F11</c>.
/// Lets players adjust Radar, Item Highlights, Visuals, and Auto-Flask settings in-game without
/// keeping a web browser open. Clicks inside the panel are intercepted via <c>hitRects</c>.
/// </summary>
internal static class InGameConfigPanelRenderer
{
    private const float PanelW = 456f;
    private const float PanelH = 382f;
    private const float Pad = 10f;
    private const float HeaderH = 26f;
    private const float TabH = 24f;
    private const float RowH = 24f;

    public static void Draw(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bPlayer,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        RenderContext ctx,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor)
    {
        if (ctx.ConfigPanel is not { IsOpen: true } cp) return;

        var left = Math.Clamp((ctx.WindowWidth - PanelW) * 0.5f, 12f, Math.Max(12f, ctx.WindowWidth - PanelW - 12f));
        var top = Math.Clamp((ctx.WindowHeight - PanelH) * 0.5f, 12f, Math.Max(12f, ctx.WindowHeight - PanelH - 12f));
        var panelRect = new Vortice.RawRectF(left, top, left + PanelW, top + PanelH);

        bStyle.Color = parseColor("#0E0D0B", 0.94f);
        rt.FillRectangle(panelRect, bStyle);
        bStyle.Color = parseColor("#D6B25E", 0.92f);
        rt.DrawRectangle(panelRect, bStyle, 1.4f);

        // Push panel backdrop FIRST so every interactive control pushed afterward wins reverse hit-testing,
        // and any click on empty panel space is absorbed cleanly instead of falling through to PoE2.
        hitRects.Add((panelRect, "cfg:noop"));

        var y = top + Pad;
        rt.DrawText("POE2Radar Config  [F11]", tf,
            new Rect(left + Pad, y + 3f, left + PanelW - 44f, y + HeaderH),
            bStyle, DrawTextOptions.Clip);

        var closeRect = new Vortice.RawRectF(left + PanelW - Pad - 26f, y, left + PanelW - Pad, y + 20f);
        rt.FillRectangle(closeRect, bPanel);
        rt.DrawRectangle(closeRect, bOther, 1f);
        rt.DrawText("X", tf, new Rect(closeRect.Left + 9f, closeRect.Top + 2f, closeRect.Right, closeRect.Bottom),
            bText, DrawTextOptions.Clip);
        hitRects.Add((closeRect, "cfg:close"));

        y += HeaderH + 2f;
        DrawTabs(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, left + Pad, y, PanelW - Pad * 2, cp.ActiveTab);
        y += TabH + 8f;

        var contentW = PanelW - Pad * 2;
        switch (cp.ActiveTab)
        {
            case ConfigTab.Radar:
                DrawRadarTab(rt, bPanel, bPlayer, bText, bOther, bStyle, tf, hitRects, parseColor, left + Pad, y, contentW, cp.Settings);
                break;
            case ConfigTab.Highlights:
                DrawHighlightsTab(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, left + Pad, y, top + PanelH - Pad, contentW, cp.Settings);
                break;
            case ConfigTab.Visuals:
                DrawVisualsTab(rt, bPanel, bPlayer, bText, bOther, bStyle, tf, hitRects, parseColor, left + Pad, y, contentW, cp);
                break;
            case ConfigTab.Flasks:
                DrawFlasksTab(rt, bPanel, bPlayer, bText, bOther, bStyle, tf, hitRects, parseColor, left + Pad, y, contentW, cp);
                break;
        }
    }

    private static void DrawTabs(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor,
        float x,
        float y,
        float width,
        ConfigTab active)
    {
        ReadOnlySpan<(ConfigTab Tab, string Label, string Action)> tabs =
        [
            (ConfigTab.Radar, "Radar", "cfg:tab:radar"),
            (ConfigTab.Highlights, "Highlights", "cfg:tab:highlights"),
            (ConfigTab.Visuals, "Visuals", "cfg:tab:visuals"),
            (ConfigTab.Flasks, "Flasks", "cfg:tab:flasks"),
        ];

        const float gap = 6f;
        var tabW = (width - gap * (tabs.Length - 1)) / tabs.Length;
        for (var i = 0; i < tabs.Length; i++)
        {
            var tx = x + i * (tabW + gap);
            var rect = new Vortice.RawRectF(tx, y, tx + tabW, y + TabH);
            var isSel = tabs[i].Tab == active;
            if (isSel)
            {
                bStyle.Color = parseColor("#D6B25E", 0.22f);
                rt.FillRectangle(rect, bStyle);
                bStyle.Color = parseColor("#D6B25E", 0.95f);
                rt.DrawRectangle(rect, bStyle, 1.2f);
            }
            else
            {
                rt.FillRectangle(rect, bPanel);
                rt.DrawRectangle(rect, bOther, 1f);
            }

            rt.DrawText(tabs[i].Label, tf, new Rect(tx + 10f, y + 4f, tx + tabW - 4f, y + TabH),
                isSel ? bStyle : bText, DrawTextOptions.Clip);
            hitRects.Add((rect, tabs[i].Action));
        }
    }

    private static void DrawRadarTab(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bPlayer,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor,
        float x,
        float y,
        float w,
        RadarSettings s)
    {
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Show Terrain", s.ShowTerrain, "cfg:radar:terrain");
        y += RowH;
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Player Blip", s.ShowPlayerBlip, "cfg:radar:blip");
        y += RowH;
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Curated Landmarks", s.UseCuratedLandmarks, "cfg:radar:landmarks");
        y += RowH;
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Hide Junk", s.HideJunk, "cfg:radar:hidejunk");
        y += RowH;
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Always Show Overlay", s.AlwaysShowOverlay, "cfg:radar:alwaysshow");
        y += RowH + 6f;

        var fpsLabel = s.FpsCap == 0 ? "Auto" : s.FpsCap.ToString(CultureInfo.InvariantCulture);
        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w, "FPS Cap (0=Auto)", fpsLabel,
            "cfg:radar:fps:-15", "cfg:radar:fps:15");
    }

    private static void DrawHighlightsTab(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor,
        float x,
        float y,
        float bottom,
        float w,
        RadarSettings s)
    {
        var hl = s.ItemHighlight;
        var cx = x;
        (string Lbl, bool On, string Act, float W)[] headChips =
        [
            ("Master", hl.Enabled, "cfg:hl:master", 62f),
            ("NPC", hl.HighlightNpc, "cfg:hl:npc", 46f),
            ("Stash", hl.HighlightStash, "cfg:hl:stash", 54f),
            ("QuickBar", hl.ShowQuickBar, "cfg:hl:quickbar", 74f),
        ];
        foreach (var (lbl, on, act, cw) in headChips)
        {
            bStyle.Color = on ? parseColor("#33FF99", 0.9f) : parseColor("#777777", 0.7f);
            var rect = new Vortice.RawRectF(cx, y, cx + cw, y + 20f);
            rt.FillRectangle(rect, bPanel);
            rt.DrawRectangle(rect, on ? bStyle : bOther, 1f);
            rt.DrawText(lbl, tf, new Rect(cx + 5f, y + 2f, cx + cw, y + 20f), on ? bStyle : bOther, DrawTextOptions.Clip);
            hitRects.Add((rect, act));
            cx += cw + 5f;
        }

        const float resetW = 54f;
        var resetRect = new Vortice.RawRectF(x + w - resetW, y, x + w, y + 20f);
        rt.FillRectangle(resetRect, bPanel);
        rt.DrawRectangle(resetRect, bOther, 1f);
        rt.DrawText("Reset", tf, new Rect(resetRect.Left + 8f, y + 2f, resetRect.Right, y + 20f), bText, DrawTextOptions.Clip);
        hitRects.Add((resetRect, "cfg:hl:reset"));
        y += 26f;

        var maxRules = Math.Min(hl.Rules.Count, 8);
        for (var i = 0; i < maxRules && y + RowH <= bottom - 22f; i++)
        {
            var r = hl.Rules[i];
            var rx = x;

            // Enable chip
            var onRect = new Vortice.RawRectF(rx, y + 2f, rx + 32f, y + 20f);
            bStyle.Color = r.Enabled ? parseColor("#33FF99", 0.9f) : parseColor("#666666", 0.7f);
            rt.FillRectangle(onRect, bPanel);
            rt.DrawRectangle(onRect, r.Enabled ? bStyle : bOther, 1f);
            rt.DrawText(r.Enabled ? "ON" : "OFF", tf, new Rect(rx + 4f, y + 3f, rx + 32f, y + 20f),
                r.Enabled ? bStyle : bOther, DrawTextOptions.Clip);
            hitRects.Add((onRect, $"cfg:hl:toggle:{r.Id}"));
            rx += 36f;

            // Color swatch chip
            var swRect = new Vortice.RawRectF(rx, y + 3f, rx + 16f, y + 19f);
            bStyle.Color = parseColor(r.Color, 0.95f);
            rt.FillRectangle(swRect, bStyle);
            rt.DrawRectangle(swRect, bText, 1f);
            hitRects.Add((swRect, $"cfg:hl:color:{r.Id}"));
            rx += 20f;

            // Rule name
            var title = string.IsNullOrWhiteSpace(r.Badge) ? r.Name : $"{r.Badge}";
            rt.DrawText(title, tf, new Rect(rx, y + 3f, rx + 128f, y + 20f), bText, DrawTextOptions.Clip);
            rx += 130f;

            // Scope chip
            var scRect = new Vortice.RawRectF(rx, y + 2f, rx + 48f, y + 20f);
            rt.FillRectangle(scRect, bPanel);
            rt.DrawRectangle(scRect, bOther, 1f);
            rt.DrawText(r.Scope, tf, new Rect(rx + 4f, y + 3f, rx + 48f, y + 20f), bText, DrawTextOptions.Clip);
            hitRects.Add((scRect, $"cfg:hl:scope:{r.Id}"));
            rx += 52f;

            // Threshold stepper ([-][val][+])
            if (ItemHighlightEvaluator.TryGetPrimaryThreshold(r, out var thr))
            {
                var step = thr <= 10 && !string.Equals(r.Id, "ms-boots", StringComparison.OrdinalIgnoreCase) ? 1 : 5;
                var mRect = new Vortice.RawRectF(rx, y + 2f, rx + 20f, y + 20f);
                rt.FillRectangle(mRect, bPanel);
                rt.DrawRectangle(mRect, bOther, 1f);
                rt.DrawText("-", tf, new Rect(rx + 6f, y + 3f, rx + 20f, y + 20f), bText, DrawTextOptions.Clip);
                hitRects.Add((mRect, $"cfg:hl:thresh:{r.Id}:{-step}"));
                rx += 22f;

                rt.DrawText(thr.ToString(CultureInfo.InvariantCulture), tf, new Rect(rx, y + 3f, rx + 28f, y + 20f), bText, DrawTextOptions.Clip);
                rx += 30f;

                var pRect = new Vortice.RawRectF(rx, y + 2f, rx + 20f, y + 20f);
                rt.FillRectangle(pRect, bPanel);
                rt.DrawRectangle(pRect, bOther, 1f);
                rt.DrawText("+", tf, new Rect(rx + 6f, y + 3f, rx + 20f, y + 20f), bText, DrawTextOptions.Clip);
                hitRects.Add((pRect, $"cfg:hl:thresh:{r.Id}:{step}"));
            }

            // Priority up / down arrows at right edge
            var dnRect = new Vortice.RawRectF(x + w - 20f, y + 2f, x + w, y + 20f);
            var upRect = new Vortice.RawRectF(x + w - 42f, y + 2f, x + w - 22f, y + 20f);
            rt.FillRectangle(upRect, bPanel);
            rt.DrawRectangle(upRect, bOther, 1f);
            rt.DrawText("^", tf, new Rect(upRect.Left + 6f, y + 3f, upRect.Right, y + 20f), bText, DrawTextOptions.Clip);
            hitRects.Add((upRect, $"cfg:hl:move:{r.Id}:-1"));

            rt.FillRectangle(dnRect, bPanel);
            rt.DrawRectangle(dnRect, bOther, 1f);
            rt.DrawText("v", tf, new Rect(dnRect.Left + 6f, y + 3f, dnRect.Right, y + 20f), bText, DrawTextOptions.Clip);
            hitRects.Add((dnRect, $"cfg:hl:move:{r.Id}:1"));

            y += RowH;
        }

        rt.DrawText("Full custom rule editor available in web dashboard (F12).", tf,
            new Rect(x, bottom - 18f, x + w, bottom), bOther, DrawTextOptions.Clip);
    }

    private static void DrawVisualsTab(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bPlayer,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor,
        float x,
        float y,
        float w,
        ConfigPanelRender cp)
    {
        var s = cp.Settings;
        rt.DrawText("HP Bars:", tf, new Rect(x, y + 3f, x + 90f, y + 22f), bText, DrawTextOptions.Clip);
        var cx = x + 92f;
        (string Lbl, bool On, string Act)[] hp =
        [
            ("Normal", s.HpBarNormal, "cfg:vis:hpnormal"),
            ("Magic", s.HpBarMagic, "cfg:vis:hpmagic"),
            ("Rare", s.HpBarRare, "cfg:vis:hprare"),
            ("Unique", s.HpBarUnique, "cfg:vis:hpunique"),
        ];
        foreach (var (lbl, on, act) in hp)
        {
            var cw = lbl.Length * 7.2f + 16f;
            DrawChip(rt, bPanel, bPlayer, bOther, tf, hitRects, cx, y, cw, 20f, lbl, on, act);
            cx += cw + 6f;
        }
        y += RowH + 4f;

        rt.DrawText("Chests:", tf, new Rect(x, y + 3f, x + 90f, y + 22f), bText, DrawTextOptions.Clip);
        cx = x + 92f;
        (string Lbl, bool On, string Act)[] chests =
        [
            ("Unique", cp.ChestUnique, "cfg:vis:chestunique"),
            ("Rare", cp.ChestRare, "cfg:vis:chestrare"),
        ];
        foreach (var (lbl, on, act) in chests)
        {
            var cw = lbl.Length * 7.2f + 16f;
            DrawChip(rt, bPanel, bPlayer, bOther, tf, hitRects, cx, y, cw, 20f, lbl, on, act);
            cx += cw + 6f;
        }
        y += RowH + 6f;

        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Ground Item Prices", s.GroundItems.Enabled, "cfg:vis:ground");
        y += RowH;
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, "Hover Price Chip", s.HoverPrice.Enabled, "cfg:vis:hover");
        y += RowH + 6f;

        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w,
            "Unique Min Value (Ex)", s.GroundItems.UniqueMinEx.ToString("0.#", CultureInfo.InvariantCulture),
            "cfg:vis:uniquemin:-1", "cfg:vis:uniquemin:1");
        y += RowH;
        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w,
            "Currency Min Value (Ex)", s.GroundItems.CurrencyMinEx.ToString("0.#", CultureInfo.InvariantCulture),
            "cfg:vis:currmin:-1", "cfg:vis:currmin:1");
        y += RowH;
        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w,
            "Highlight Min Value (Ex)", s.GroundItems.HighlightMinEx.ToString("0.#", CultureInfo.InvariantCulture),
            "cfg:vis:hlmin:-5", "cfg:vis:hlmin:5");
    }

    private static void DrawFlasksTab(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bPlayer,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor,
        float x,
        float y,
        float w,
        ConfigPanelRender cp)
    {
        var s = cp.Settings;
        var label = cp.InputEnabled ? "Auto-Flask (F8)" : "Auto-Flask (disabled)";
        DrawToggleRow(rt, bPanel, bPlayer, bText, bOther, tf, hitRects, x, y, w, label, cp.AutoFlaskOn, "cfg:flask:toggle");
        y += RowH + 6f;

        rt.DrawText("Life Trigger Mode", tf, new Rect(x, y + 3f, x + 220f, y + 22f), bText, DrawTextOptions.Clip);
        var modeRect = new Vortice.RawRectF(x + w - 120f, y, x + w, y + 20f);
        bStyle.Color = parseColor("#D6B25E", 0.9f);
        rt.FillRectangle(modeRect, bPanel);
        rt.DrawRectangle(modeRect, bStyle, 1f);
        rt.DrawText(s.LifeFlaskMode, tf, new Rect(modeRect.Left + 8f, y + 2f, modeRect.Right, y + 20f), bStyle, DrawTextOptions.Clip);
        hitRects.Add((modeRect, "cfg:flask:mode"));
        y += RowH + 6f;

        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w,
            "Life Threshold (%)", s.LifeThresholdPct.ToString("0", CultureInfo.InvariantCulture) + "%",
            "cfg:flask:life:-5", "cfg:flask:life:5");
        y += RowH;
        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w,
            "Energy Shield Threshold (%)", s.EsThresholdPct.ToString("0", CultureInfo.InvariantCulture) + "%",
            "cfg:flask:es:-5", "cfg:flask:es:5");
        y += RowH;
        DrawStepperRow(rt, bPanel, bText, bOther, bStyle, tf, hitRects, parseColor, x, y, w,
            "Mana Threshold (%)", s.ManaThresholdPct.ToString("0", CultureInfo.InvariantCulture) + "%",
            "cfg:flask:mana:-5", "cfg:flask:mana:5");
    }

    private static void DrawToggleRow(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bPlayer,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        float x,
        float y,
        float w,
        string label,
        bool on,
        string action)
    {
        rt.DrawText(label, tf, new Rect(x, y + 3f, x + w - 64f, y + 22f), bText, DrawTextOptions.Clip);
        DrawChip(rt, bPanel, bPlayer, bOther, tf, hitRects, x + w - 52f, y, 52f, 20f, on ? "ON" : "OFF", on, action);
    }

    private static void DrawChip(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bPlayer,
        ID2D1SolidColorBrush bOther,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        float x,
        float y,
        float w,
        float h,
        string label,
        bool on,
        string action)
    {
        var rect = new Vortice.RawRectF(x, y, x + w, y + h);
        rt.FillRectangle(rect, bPanel);
        rt.DrawRectangle(rect, on ? bPlayer : bOther, 1f);
        rt.DrawText(label, tf, new Rect(x + 6f, y + 2f, x + w - 2f, y + h), on ? bPlayer : bOther, DrawTextOptions.Clip);
        hitRects.Add((rect, action));
    }

    private static void DrawStepperRow(
        ID2D1RenderTarget rt,
        ID2D1SolidColorBrush bPanel,
        ID2D1SolidColorBrush bText,
        ID2D1SolidColorBrush bOther,
        ID2D1SolidColorBrush bStyle,
        IDWriteTextFormat tf,
        List<(Vortice.RawRectF Rect, string Action)> hitRects,
        Func<string, float, Color4> parseColor,
        float x,
        float y,
        float w,
        string label,
        string valueText,
        string decAction,
        string incAction)
    {
        rt.DrawText(label, tf, new Rect(x, y + 3f, x + w - 130f, y + 22f), bText, DrawTextOptions.Clip);

        var minusRect = new Vortice.RawRectF(x + w - 116f, y, x + w - 88f, y + 20f);
        var valRect = new Vortice.RawRectF(x + w - 84f, y, x + w - 32f, y + 20f);
        var plusRect = new Vortice.RawRectF(x + w - 28f, y, x + w, y + 20f);

        rt.FillRectangle(minusRect, bPanel);
        rt.DrawRectangle(minusRect, bOther, 1f);
        rt.DrawText("-", tf, new Rect(minusRect.Left + 10f, y + 2f, minusRect.Right, y + 20f), bText, DrawTextOptions.Clip);
        hitRects.Add((minusRect, decAction));

        bStyle.Color = parseColor("#D6B25E", 0.9f);
        rt.DrawText(valueText, tf, new Rect(valRect.Left + 4f, y + 2f, valRect.Right, y + 20f), bStyle, DrawTextOptions.Clip);

        rt.FillRectangle(plusRect, bPanel);
        rt.DrawRectangle(plusRect, bOther, 1f);
        rt.DrawText("+", tf, new Rect(plusRect.Left + 10f, y + 2f, plusRect.Right, y + 20f), bText, DrawTextOptions.Clip);
        hitRects.Add((plusRect, incAction));
    }
}
