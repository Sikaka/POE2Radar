using System.Globalization;
using System.Numerics;
using POE2Radar.Core.Game;
using POE2Radar.Core.Pathfinding;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Localization;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using NumVec2 = System.Numerics.Vector2;
using GameVec2 = POE2Radar.Core.Game.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// PoE2 radar overlay. When the large map is open, draws the walkable-terrain bitmap, entity
/// dots (enemies, NPCs, etc.), and the player blip, projected player-centered onto the map with
/// the same isometric math the PoE Radar plugin uses. Projection scale/offset are calibratable
/// at runtime (see <see cref="RadarApp"/>).
/// </summary>
public sealed class OverlayRenderer : IDisposable
{
    // Entity dot colors now live per-item in RadarSettings.Styles (these were the old hardcoded
    // values, preserved as the style defaults). Only the HUD/nav/landmark-label colors remain here.
    private static readonly Color4 ColPlayer  = new(0.30f, 0.95f, 1.00f, 1.00f);
    private static readonly Color4 ColOther   = new(0.70f, 0.70f, 0.70f, 0.60f);
    private static readonly Color4 ColText    = new(1f, 1f, 1f, 1f);
    private static readonly Color4 ColPanel   = new(0.05f, 0.05f, 0.05f, 0.78f);
    private static readonly Color4 ColLandmark = new(0.95f, 0.35f, 0.95f, 1f); // magenta — static tile landmarks
    private static readonly Color4 ColTargetMark = new(1f, 1f, 1f, 1f);          // active-target highlight in the legend
    private static readonly Color4 ColLowHp   = new(1.00f, 0.20f, 0.20f, 0.95f); // HP-bar fill when below 30% (rarity-independent)

    // Distinct, evenly-spread hues for per-landmark guidance paths / legend swatches.
    private static readonly Color4[] PathPalette =
    {
        new(0.20f, 0.90f, 0.40f, 1f), // green
        new(1.00f, 0.55f, 0.10f, 1f), // orange
        new(0.30f, 0.70f, 1.00f, 1f), // sky blue
        new(1.00f, 0.30f, 0.70f, 1f), // pink
        new(0.95f, 0.90f, 0.20f, 1f), // yellow
        new(0.60f, 0.40f, 1.00f, 1f), // violet
        new(0.20f, 1.00f, 0.85f, 1f), // teal
        new(1.00f, 0.40f, 0.40f, 1f), // salmon
    };

    /// <summary>The color a guidance path (and its legend swatch) draws in, by selection-order color slot.</summary>
    private static Color4 PathColor(int slot) => PathPalette[((slot % PathPalette.Length) + PathPalette.Length) % PathPalette.Length];

    /// <summary>
    /// Screen rectangles of the interactive navigation-menu widget, rebuilt every frame the widget
    /// draws (and cleared when the overlay isn't Active/InGame). RadarApp hit-tests pointer clicks
    /// against these to toggle the menu, pin a corner, or toggle a path target. Each entry pairs a
    /// rect with an Action string: <c>"menu-toggle"</c>, <c>"corner:TopLeft|TopRight|BottomLeft|
    /// BottomRight"</c>, or <c>"target:&lt;navTargetId&gt;"</c> (dropdown rows, only when expanded).
    /// </summary>
    public IReadOnlyList<(Vortice.RawRectF Rect, string Action)> LegendRowRects => _legendRowRects;
    private readonly List<(Vortice.RawRectF Rect, string Action)> _legendRowRects = new();

    private readonly OverlayWindow _window;
    private TerrainBitmap? _terrain;
    private AtlasIconCache? _atlasIcons;   // #5: decoded atlas content-icon bitmaps (lazy per render target)

    // Per-icon-name geometry, built lazily from the SVG IconLibrary and cached for the renderer's
    // lifetime. A name that can't be resolved/parsed is mapped to the Circle geometry so something
    // always draws; the cache may therefore point several keys at one instance (deduped on Dispose).
    private readonly Dictionary<string, ID2D1PathGeometry?> _geoCache = new(StringComparer.OrdinalIgnoreCase);

    private ID2D1SolidColorBrush? _bPlayer, _bOther, _bText, _bPanel, _bLandmark;
    private ID2D1SolidColorBrush? _bPath;  // recolored per route via SetColor
    private ID2D1SolidColorBrush? _bStyle; // scratch brush for config-driven icons / HP bars (recolored per draw)
    private IDWriteTextFormat? _tf;
    private IDWriteTextFormat? _tfJackpot;   // bold, larger: altar rewards at or above the divine threshold
    private bool _ready;

    public OverlayRenderer(OverlayWindow window) { _window = window; }

    private void EnsureResources()
    {
        if (_ready) return;
        var rt = _window.RenderTarget;
        _bPlayer   = rt.CreateSolidColorBrush(ColPlayer);
        _bOther    = rt.CreateSolidColorBrush(ColOther);
        _bText     = rt.CreateSolidColorBrush(ColText);
        _bPanel    = rt.CreateSolidColorBrush(ColPanel);
        _bLandmark = rt.CreateSolidColorBrush(ColLandmark);
        _bPath     = rt.CreateSolidColorBrush(PathPalette[0]);
        _bStyle    = rt.CreateSolidColorBrush(ColText);
        CreateTextFormat();
        _atlasIcons = new AtlasIconCache();   // decode embedded atlas content PNGs once (#5)
        _ready = true;
    }

    // The HUD text format carries a locale: with "zh-tw" DirectWrite's font fallback picks Traditional-Chinese
    // glyph forms for CJK names (Consolas has none). Re-created when the display language changes.
    private string _tfLang = "";
    private void CreateTextFormat()
    {
        _tf?.Dispose();
        _tfJackpot?.Dispose();
        _tfLang = GameLocale.Language;
        _tfJackpot = _window.DWriteFactory.CreateTextFormat("Consolas", null, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 16f,
            GameLocale.IsZhTw ? "zh-tw" : "en-us");
        _tf = _window.DWriteFactory.CreateTextFormat("Consolas", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12f,
            GameLocale.IsZhTw ? "zh-tw" : "en-us");
    }

    public void Render(RenderContext ctx)
    {
        if (!_window.IsValid) return;
        EnsureResources();
        if (_tfLang != GameLocale.Language) CreateTextFormat();
        var rt = _window.RenderTarget;
        rt.BeginDraw();
        rt.Clear(new Color4(0f, 0f, 0f, 0f));
        rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        try
        {
            // Draw nothing unless PoE2 is the foreground window — so the overlay never shows
            // over other apps when you alt-tab. (The cleared frame above hides prior content.)
            if (ctx.Active && ctx.InGame && ctx.AtlasOpen)
            {
                // The Atlas screen is open: draw the highlight rings + off-screen arrows and the F10 route,
                // never the world radar/minimap (meaningless over the atlas).
                DrawAtlasRoute(rt, ctx);                   // F10 route line + START/END markers (under the rings)
                DrawAtlas(rt, ctx);                        // tracked-map rings + off-screen arrows
                _legendRowRects.Clear();
            }
            else if (ctx.Active && ctx.InGame)
            {
                DrawNameplates(rt, ctx);                   // world-space HP bars over hostile mobs
                ResetTaken(ctx);
                DrawItemLabels(rt, ctx);                   // priced unique drops over their loot icons
                DrawExpeditionWorld(rt, ctx);              // Expedition explosive circles, path, #1..#N, red X warnings
                if (ctx.Map.IsVisible)
                    DrawMap(rt, ctx);                      // terrain + dots + on-map path polylines
                else
                    DrawPathsWorld(rt, ctx);               // ground waypoints + lines when the map is closed

                // The navigation-menu widget is ALWAYS interactive in-game (map open or not). It
                // (re)builds _legendRowRects, so it must run last; nothing else touches those rects now.
                DrawNavMenu(rt, ctx);
            }
            else
            {
                _legendRowRects.Clear(); // not active/in-game: no stale click rects
            }

            // Rune-crafting reward prices: screen-space labels drawn on top of whatever's below (radar
            // or atlas), gated only on the panel being open (RuneLabels populated). No-op otherwise.
            if (ctx.Active && ctx.InGame)
            {
                DrawRuneforge(rt, ctx);
                DrawRitualRewards(rt, ctx);            // value chips on the ritual tribute-shop tiles (screen-space)
                DrawLootTags(rt, ctx);                 // value chips on the game's own loot tags (screen-space)
                DrawItemHighlights(rt, ctx);
                DrawStashValuation(rt, ctx);
                DrawHoverPrice(rt, ctx);               // price chip beside the hovered item's tooltip (screen-space)
                DrawMonolithPanel(rt, ctx);            // nearby-monolith reward list (screen-space)
                DrawCurrencyExchange(rt, ctx);         // currency-exchange order-book depth panel (top-right, screen-space)
                DrawBattlefield(rt, ctx);
            }
        }
        finally { rt.EndDraw(); }
        _window.Present();
    }

    /// <summary>The F10 atlas route: the shortest path (through the node connection graph) from the player's
    /// current node to the picked destination. Each canvas-space (relPos) waypoint is projected with the same
    /// atlas homography as the rings, then drawn as a connected polyline (dark underlay + bright cyan line for
    /// contrast over the busy atlas), with a node dot at each hop, a green START disc and a gold GOAL ring.
    /// Off-screen segments are simply clipped by Direct2D, so the route still reads when the destination has
    /// been panned off-screen. Drawn UNDER the highlight rings.</summary>
    private void DrawAtlasRoute(ID2D1RenderTarget rt, RenderContext ctx)
    {
        var start = ctx.AtlasStart; var end = ctx.AtlasEnd; var route = ctx.AtlasRoute;
        var autos = ctx.AtlasAutoRoutes; var current = ctx.AtlasCurrent;
        bool hasAuto = autos is { Count: > 0 };
        if (start is null && end is null && (route is null || route.Count == 0) && !hasAuto && current is null) return;
        float h0 = ctx.AtlasScale, h1 = ctx.AtlasShearX, h2 = ctx.AtlasOffX,
              h3 = ctx.AtlasShearY, h4 = ctx.AtlasScaleY, h5 = ctx.AtlasOffY,
              h6 = ctx.AtlasPersX, h7 = ctx.AtlasPersY;
        NumVec2 Proj(NumVec2 p) { var w = h6 * p.X + h7 * p.Y + 1f; if (MathF.Abs(w) < 1e-6f) w = 1f; return new NumVec2((h0 * p.X + h1 * p.Y + h2) / w, (h3 * p.X + h4 * p.Y + h5) / w); }
        // Off-screen (culled) atlas nodes report NOISY relPos, so segments touching them wobble and their
        // chevrons spin in random directions. Gate on projected screen position: draw a line only when a
        // segment is at least partly on-screen, and chevrons only when BOTH endpoints are on-screen (so the
        // arrow direction is trustworthy). W/H from the context; margins keep edge-crossing routes visible.
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        bool On(NumVec2 p, float m) => p.X >= -m && p.X <= W + m && p.Y >= -m && p.Y <= H + m;

        var dark = new Color4(0f, 0f, 0f, 0.6f);
        var bright = new Color4(0.235f, 0.86f, 1f, 0.95f);   // cyan
        var green = new Color4(0.43f, 0.91f, 0.53f, 1f);
        var gold = new Color4(0.878f, 0.702f, 0.255f, 1f);

        // ── Auto-routes (improvement 1): one polyline per tracked tile, in its rule colour, with a hop chip
        // at the target + directional chevrons (#4). Drawn UNDER the manual F10 route + the marks. ──
        if (hasAuto)
        {
            // #4 per-edge interleaving: routes from the accessible frontier share their first segments
            // constantly, so a shared edge gets each route's chevrons at a distinct phase slot — overlapping
            // colours stay visible instead of the last-drawn one overpainting. Keyed by canvas-space coords.
            var edgeRoutes = new Dictionary<(long, long, long, long), List<int>>();
            for (var ri = 0; ri < autos!.Count; ri++)
            {
                if (autos[ri].Points is not { Count: >= 2 } rp) continue;
                for (var i = 1; i < rp.Count; i++)
                {
                    var k = AtlasEdgeKey(rp[i - 1], rp[i]);
                    if (!edgeRoutes.TryGetValue(k, out var l)) edgeRoutes[k] = l = new List<int>();
                    l.Add(ri);
                }
            }
            float spacingMul = MathF.Max(1.5f, ctx.AtlasRouteArrowSpacing);
            const float chevron = 7f;
            float spacing = chevron * spacingMul;
            for (var ri = 0; ri < autos.Count; ri++)
            {
                var ar = autos[ri];
                if (ar.Points is not { Count: >= 2 } rp) continue;
                // Softer + thinner than the manual F10 route: auto-routes are ambient guides to every tracked
                // tile, so they shouldn't dominate the screen as a thick web. Lower alpha + lighter underlay.
                var col = string.IsNullOrEmpty(ar.Color) ? new Color4(0.235f, 0.86f, 1f, 0.65f) : ParseColor(ar.Color, 0.65f);
                var pts = new NumVec2[rp.Count];
                for (var i = 0; i < rp.Count; i++) pts[i] = Proj(rp[i]);
                for (var i = 1; i < pts.Length; i++)
                {
                    var a = pts[i - 1]; var b = pts[i];
                    if (!On(a, 64f) && !On(b, 64f)) continue;   // fully off-screen segment → skip (relPos is noise)
                    _bStyle!.Color = new Color4(0f, 0f, 0f, 0.4f); rt.DrawLine(a, b, _bStyle, 3f);
                    _bStyle.Color = col; rt.DrawLine(a, b, _bStyle, 1.75f);
                    if (!On(a, 0f) || !On(b, 0f)) continue;     // chevron direction only trustworthy fully on-screen
                    var key = AtlasEdgeKey(rp[i - 1], rp[i]);
                    float phase = 0.5f;
                    if (edgeRoutes.TryGetValue(key, out var sh) && sh.Count > 0)
                    {
                        var local = sh.IndexOf(ri); if (local < 0) local = 0;
                        phase = (local + 0.5f) / sh.Count;
                    }
                    var carry = spacing * phase;   // reset per segment so the phase is honoured on every edge
                    DrawAtlasChevrons(rt, a, b, col, chevron, spacing, ref carry);
                }
                // Hop-count chip at the target end (only when the target is on-screen).
                var tgt = pts[^1];
                if (On(tgt, 0f))
                {
                    string ht = ar.Hops.ToString();
                    rt.FillRectangle(new Vortice.RawRectF(tgt.X - 11f, tgt.Y - 26f, tgt.X + 11f, tgt.Y - 10f), _bPanel!);
                    rt.DrawText(ht, _tf!, new Rect(tgt.X - 9f, tgt.Y - 26f, tgt.X + 11f, tgt.Y - 10f), _bText!, DrawTextOptions.Clip);
                }
            }
        }

        if (route is { Count: >= 2 })
        {
            // Graph polyline: dark underlay then bright line (cheap outline for contrast over the atlas), hop dots.
            var pts = new NumVec2[route.Count];
            for (var i = 0; i < route.Count; i++) pts[i] = Proj(route[i]);
            float mspacing = 9f * MathF.Max(1.5f, ctx.AtlasRouteArrowSpacing);
            for (var i = 1; i < pts.Length; i++)
            {
                var a = pts[i - 1]; var b = pts[i];
                if (!On(a, 64f) && !On(b, 64f)) continue;   // fully off-screen segment → skip (relPos is noise)
                _bStyle!.Color = dark; rt.DrawLine(a, b, _bStyle, 7f);
                _bStyle.Color = bright; rt.DrawLine(a, b, _bStyle, 3.5f);
                if (!On(a, 0f) || !On(b, 0f)) continue;     // chevrons + hop dots only when fully on-screen
                if (i < pts.Length - 1) rt.DrawEllipse(new Ellipse(b, 4f, 4f), _bStyle, 2f);
                var carry = mspacing * 0.5f; DrawAtlasChevrons(rt, a, b, dark, 9f, mspacing, ref carry);
            }
        }
        else if (start is { } sa && end is { } eb)
        {
            // No graph path between the two — draw a direct dashed-ish straight line so the link is still shown.
            var a = Proj(sa); var b = Proj(eb);
            _bStyle!.Color = dark; rt.DrawLine(a, b, _bStyle, 6f);
            _bStyle.Color = gold; rt.DrawLine(a, b, _bStyle, 2.5f);
        }

        // START (green disc) + END (gold ring) markers — drawn whenever set, even before a path exists.
        if (start is { } s) { var p = Proj(s); _bStyle!.Color = green; rt.DrawEllipse(new Ellipse(p, 8f, 8f), _bStyle, 3f); rt.DrawEllipse(new Ellipse(p, 3f, 3f), _bStyle, 2f); }
        if (end is { } e) { var p = Proj(e); _bStyle!.Color = gold; rt.DrawEllipse(new Ellipse(p, 11f, 11f), _bStyle, 3f); rt.DrawEllipse(new Ellipse(p, 4f, 4f), _bStyle, 2f); }

        // "YOU ARE HERE" — the player's current atlas node (improvement 1): a cyan double-ring with a dark
        // outline + filled centre so it reads as the route origin regardless of the tile underneath.
        if (current is { } cur)
        {
            var p = Proj(cur);
            _bStyle!.Color = new Color4(0f, 0f, 0f, 0.7f); rt.DrawEllipse(new Ellipse(p, 11f, 11f), _bStyle, 4.5f);
            _bStyle.Color = new Color4(0.3f, 0.95f, 1f, 1f);
            rt.DrawEllipse(new Ellipse(p, 11f, 11f), _bStyle, 2.5f);
            rt.FillEllipse(new Ellipse(p, 3f, 3f), _bStyle);
        }
    }

    /// <summary>
    /// Atlas overlay: highlight atlas map nodes on the open Atlas screen. Each node's canvas-space
    /// position (RelativePos) is projected to screen via the atlas transform. Tracked/arrowed maps draw a
    /// ring in their rule colour; off-screen arrowed maps get an edge arrow pointing toward them.
    /// </summary>
    private void DrawAtlas(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.AtlasNodes is not { Count: > 0 } marks) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        // Homography: w = h6·x + h7·y + 1; screen = (h0·x+h1·y+h2, h3·x+h4·y+h5) / w. (shear/persp 0 ⇒ affine)
        float h0 = ctx.AtlasScale, h1 = ctx.AtlasShearX, h2 = ctx.AtlasOffX,
              h3 = ctx.AtlasShearY, h4 = ctx.AtlasScaleY, h5 = ctx.AtlasOffY,
              h6 = ctx.AtlasPersX, h7 = ctx.AtlasPersY;
        float ccx = W * 0.5f, ccy = H * 0.5f;
        foreach (var n in marks)
        {
            var w = h6 * n.X + h7 * n.Y + 1f;
            if (MathF.Abs(w) < 1e-6f) continue;
            var sx = (h0 * n.X + h1 * n.Y + h2) / w;
            var sy = (h3 * n.X + h4 * n.Y + h5) / w;
            var onScreen = sx >= 0 && sx <= W && sy >= 0 && sy <= H;
            var col = string.IsNullOrEmpty(n.Color) ? new Color4(0.235f, 0.86f, 1f, 1f) : ParseColor(n.Color, 1f);

            // OFF-SCREEN: if this map has the arrow rule, draw an edge arrow pointing toward it; else skip.
            if (!onScreen)
            {
                if (n.Arrow) DrawAtlasArrow(rt, sx, sy, ccx, ccy, W, H, col, n.Label);
                continue;
            }

            var c = new NumVec2(sx, sy);
            if (n.Selected || n.Arrow || n.Nav)
            {
                // ONE clean ring in the rule colour (Citadel gold / Boss red / …) + a small filled centre.
                // Biome (when enabled) is conveyed by the CENTRE-DOT colour rather than a second full ring,
                // so a tracked node reads as a single target instead of a stack of concentric rings. Primary
                // targets (ring/arrow rules) are drawn a touch larger than nav-only route endpoints.
                var r = (n.Selected || n.Arrow) ? 12f : 9f;
                _bStyle!.Color = col;
                rt.DrawEllipse(new Ellipse(c, r, r), _bStyle, 2.5f);
                _bStyle.Color = ctx.AtlasBiomeBorder ? BiomeColor(n.Biome) : col;
                rt.FillEllipse(new Ellipse(c, 3f, 3f), _bStyle);
            }
            else if (ctx.AtlasDrawAll && n.IconType > 0) // DEBUG (AtlasDrawAll): content-tag element
            {
                _bStyle!.Color = new Color4(1f, 0.9f, 0.2f, 0.9f);
                rt.DrawEllipse(new Ellipse(c, 7f, 7f), _bStyle, 2f);
            }
            else if (ctx.AtlasDrawAll && n.Visited)
            {
                _bStyle!.Color = new Color4(1f, 0.2f, 1f, 1f);
                rt.DrawEllipse(new Ellipse(c, 16f, 16f), _bStyle, 3f);
                rt.DrawEllipse(new Ellipse(c, 8f, 8f), _bStyle, 2f);
            }
            else if (ctx.AtlasDrawAll)
            {
                _bStyle!.Color = n.HasContent ? new Color4(1f, 0.62f, 0.26f, 0.95f)
                               : new Color4(0.43f, 0.91f, 0.53f, 0.85f);
                rt.DrawEllipse(new Ellipse(c, 11f, 11f), _bStyle, 2f);
            }

            // #5 content icons: drawn in a row above the node, but ONLY on FOGGED nodes (the game already
            // renders its own content icons on revealed ones, so we'd double up). Tracked rings + icons can
            // co-exist on a fogged tracked node. ring radius below mirrors the ring drawn above.
            if (ctx.AtlasContentIcons && !n.Visible && n.ContentIcons is { Count: > 0 } && _atlasIcons != null)
            {
                float ringR = (n.Selected || n.Arrow) ? 12f : (n.Nav ? 9f : (ctx.AtlasDrawAll ? 11f : 0f));
                DrawAtlasContentIcons(rt, n.ContentIcons, sx, sy - ringR, ctx.AtlasContentIconSize);
            }

            var label = n.Label ?? (ctx.AtlasDrawAll && n.IconType > 0 ? n.IconType.ToString() : null);
            if (label != null)
            {
                // Backing chip behind the label (improvement 2) so map names stay readable over the busy
                // atlas art. Width is estimated from the label length (Direct2D layout measuring is heavier
                // than it's worth here); the chip sits just right of the ring.
                float lx = sx + 24f, ly = sy - 9f;
                float lw = label.Length * 7.0f + 8f;
                rt.FillRectangle(new Vortice.RawRectF(lx - 4f, ly - 1f, lx + lw, ly + 17f), _bPanel!);
                rt.DrawText(label, _tf!, new Rect(lx, ly, lx + lw + 40f, ly + 18f), _bText!, DrawTextOptions.Clip);
            }
        }
    }

    /// <summary>Draw a centered row of content icons (#5) above a node. <paramref name="cx"/> is the node's
    /// screen X; <paramref name="topY"/> is the node ring's top — icons sit just above it. Square cells of
    /// <paramref name="iconH"/> px; only basenames present in the cache draw. A dark backing keeps the row
    /// readable over the busy atlas art. Called only for FOGGED nodes (the game draws its own on revealed ones).</summary>
    private void DrawAtlasContentIcons(ID2D1RenderTarget rt, IReadOnlyList<string> basenames, float cx, float topY, float iconH)
    {
        if (iconH < 6f) iconH = 6f;
        var cnt = 0;
        foreach (var bn in basenames) if (_atlasIcons!.Get(rt, bn) != null) cnt++;
        if (cnt == 0) return;
        const float gap = 3f;
        float totalW = cnt * iconH + (cnt - 1) * gap;
        float ix = cx - totalW * 0.5f;
        float iy = topY - iconH - 5f;
        rt.FillRectangle(new Vortice.RawRectF(ix - 3f, iy - 2f, ix + totalW + 3f, iy + iconH + 2f), _bPanel!);
        foreach (var bn in basenames)
        {
            var bmp = _atlasIcons!.Get(rt, bn);
            if (bmp == null) continue;
            // Vortice's Rect ctor is (x, y, WIDTH, HEIGHT) — NOT (left, top, right, bottom) — and this
            // overload's rect is the DESTINATION (whole bitmap drawn as source). The old call passed an
            // LTRB-shaped rect to the source-only overload with no destination, so the icon drew at the
            // screen origin at native size while sampling a garbage region → invisible (only the panel showed).
            rt.DrawBitmap(bmp, new Rect(ix, iy, iconH, iconH), 1f, BitmapInterpolationMode.Linear, (Rect?)null);
            ix += iconH + gap;
        }
    }

    /// <summary>Lay stroked arrowhead chevrons (a row of "&gt;" pointing a→b) at <paramref name="spacing"/>
    /// intervals along the segment (#4). <paramref name="carry"/> holds the leftover distance into the next
    /// segment so spacing stays even across a multi-segment route. Ported from the GameHelper2 Atlas plugin's
    /// DrawChevrons (filled triangles → stroked chevrons here, cheaper in Direct2D and reads the same).</summary>
    private void DrawAtlasChevrons(ID2D1RenderTarget rt, NumVec2 a, NumVec2 b, Color4 color, float size, float spacing, ref float carry)
    {
        var d = b - a;
        float len = d.Length();
        if (len < 1e-3f) { return; }
        var dir = d / len;
        var perp = new NumVec2(-dir.Y, dir.X);
        float half = size * 0.5f;
        _bStyle!.Color = color;
        float t = carry;
        while (t < len)
        {
            var p = a + dir * t;
            var tip = p + dir * half;
            var baseMid = p - dir * half;
            rt.DrawLine(tip, baseMid + perp * half, _bStyle, 1.5f);
            rt.DrawLine(tip, baseMid - perp * half, _bStyle, 1.5f);
            t += spacing;
        }
        carry = t - len;
    }

    /// <summary>Direction-independent key for a route edge (canvas-space endpoints rounded to int), so a
    /// segment shared by two routes hashes the same regardless of which way each route walks it (#4).</summary>
    private static (long, long, long, long) AtlasEdgeKey(NumVec2 a, NumVec2 b)
    {
        long ax = (long)MathF.Round(a.X), ay = (long)MathF.Round(a.Y);
        long bx = (long)MathF.Round(b.X), by = (long)MathF.Round(b.Y);
        bool aFirst = ax < bx || (ax == bx && ay <= by);
        return aFirst ? (ax, ay, bx, by) : (bx, by, ax, ay);
    }

    // Atlas biome index (0..12) → border colour (improvement 2). Order matches the dashboard BIOMES list:
    // Grass, Sand, Swamp, Forest, Snow, Stone, Volcanic, Coast, Cave, Vaal, Water, Desert, Special.
    private static readonly Color4[] BiomeColors =
    {
        new(0.45f, 0.78f, 0.36f, 1f), // 0 Grass
        new(0.85f, 0.74f, 0.36f, 1f), // 1 Sand
        new(0.40f, 0.62f, 0.35f, 1f), // 2 Swamp
        new(0.22f, 0.55f, 0.30f, 1f), // 3 Forest
        new(0.80f, 0.86f, 0.92f, 1f), // 4 Snow
        new(0.62f, 0.60f, 0.58f, 1f), // 5 Stone
        new(0.86f, 0.40f, 0.25f, 1f), // 6 Volcanic
        new(0.38f, 0.70f, 0.82f, 1f), // 7 Coast
        new(0.55f, 0.45f, 0.65f, 1f), // 8 Cave
        new(0.80f, 0.30f, 0.40f, 1f), // 9 Vaal
        new(0.30f, 0.55f, 0.85f, 1f), // 10 Water
        new(0.88f, 0.78f, 0.45f, 1f), // 11 Desert
        new(0.75f, 0.55f, 0.85f, 1f), // 12 Special
    };
    private static Color4 BiomeColor(int b) => (b >= 0 && b < BiomeColors.Length) ? BiomeColors[b] : new Color4(0.6f, 0.6f, 0.6f, 1f);

    /// <summary>Draw an edge arrow pointing from screen-centre toward an OFF-SCREEN atlas map (sx,sy), so
    /// you can pan toward high-value maps you can't zoom out far enough to see. Clamped to a screen-edge
    /// inset, coloured by the rule, labelled with the map/content.</summary>
    private void DrawAtlasArrow(ID2D1RenderTarget rt, float sx, float sy, float cx, float cy, float W, float H, Color4 col, string? label)
    {
        float dx = sx - cx, dy = sy - cy;
        float len = MathF.Sqrt(dx * dx + dy * dy); if (len < 1f) return;
        float ux = dx / len, uy = dy / len;
        const float margin = 46f;
        float tX = MathF.Abs(ux) > 1e-4f ? (W * 0.5f - margin) / MathF.Abs(ux) : 1e9f;
        float tY = MathF.Abs(uy) > 1e-4f ? (H * 0.5f - margin) / MathF.Abs(uy) : 1e9f;
        float t = MathF.Min(tX, tY);
        float ex = cx + ux * t, ey = cy + uy * t;     // point on the inset screen edge
        float px = -uy, py = ux;                       // perpendicular
        var tip = new NumVec2(ex + ux * 11f, ey + uy * 11f);
        var bl = new NumVec2(ex - ux * 9f + px * 10f, ey - uy * 9f + py * 10f);
        var br = new NumVec2(ex - ux * 9f - px * 10f, ey - uy * 9f - py * 10f);
        _bStyle!.Color = col;
        rt.DrawLine(tip, bl, _bStyle, 4f);
        rt.DrawLine(tip, br, _bStyle, 4f);
        rt.DrawLine(bl, br, _bStyle, 4f);              // close the arrowhead triangle
        if (label != null)
        {
            // Pull the label fully on-screen (inset from the arrow toward centre) and back it with a chip so
            // it stays readable over the map art and doesn't clip off the edge like the bare text did.
            float lw = label.Length * 7.0f + 8f;
            float lx = ex - ux * 30f - lw * 0.5f, ly = ey - uy * 22f - 9f;
            lx = Math.Clamp(lx, 2f, W - lw - 2f);
            ly = Math.Clamp(ly, 2f, H - 20f);
            rt.FillRectangle(new Vortice.RawRectF(lx - 3f, ly - 1f, lx + lw, ly + 17f), _bPanel!);
            rt.DrawText(label, _tf!, new Rect(lx, ly, lx + lw + 40f, ly + 18f), _bText!, DrawTextOptions.Clip);
        }
    }

    /// <summary>
    /// World-space HP bars over monsters, projected via the camera WorldToScreen matrix. Drawn whether
    /// or not the big map is open (it's a heads-up combat overlay). HP bars are a MONSTER-ONLY concept,
    /// gated entirely by the per-rarity on/off toggles in Settings (HpBarNormal/Magic/Rare/Unique) — they
    /// are NOT a display-rule concern. The resolved rule is still consulted for two things: it must not be
    /// a Hide rule (no bars over hidden mobs), and the bar FILL follows the mob's dot color. Bar GEOMETRY
    /// (width/border/offset) is per-rarity from HpBars.
    /// </summary>
    private void DrawNameplates(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { } m || ctx.HpBarTargets is not { Count: > 0 } bars) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        var hb = ctx.HpBars;
        var bh = hb.Height;
        // All the expensive per-entity decisions (rarity gate, rule resolve, colour parse) were done at
        // world rate in RadarApp.BuildHpSpecs; here we only project the LIVE position (refreshed this frame
        // so the bar tracks the moving mob) and fill. fill/border are pre-packed 0xAARRGGBB.
        foreach (var t in bars)
        {
            var w = t.World;
            var cw = w.X*m[3] + w.Y*m[7] + w.Z*m[11] + m[15];
            if (cw <= 0.0001f) continue;
            var cx = w.X*m[0] + w.Y*m[4] + w.Z*m[8] + m[12];
            var cy = w.X*m[1] + w.Y*m[5] + w.Z*m[9] + m[13];
            var sx = (cx/cw/2f + 0.5f) * W;
            var sy = (0.5f - cy/cw/2f) * H;
            if (sx < 0 || sx > W || sy < 0 || sy > H) continue;

            var bw = t.Width;
            var bx = sx - bw / 2f + hb.OffsetX;
            var by = sy + hb.OffsetY; // OffsetY is relative to the mob (negative = above)
            var barRect = new Vortice.RawRectF(bx, by, bx + bw, by + bh);
            rt.FillRectangle(barRect, _bPanel!);
            _bStyle!.Color = t.Frac < 0.3f ? ColLowHp : ColorFromU(t.Fill);
            rt.FillRectangle(new Vortice.RawRectF(bx, by, bx + bw * t.Frac, by + bh), _bStyle);
            if (t.BorderWidth > 0f)
            {
                _bStyle.Color = ColorFromU(t.Border);
                rt.DrawRectangle(barRect, _bStyle, t.BorderWidth);
            }
        }
    }

    /// <summary>
    /// Priced unique ground-item labels drawn over their in-world loot icons (projected via the camera
    /// WorldToScreen matrix, same as HP bars). Each label shows the resolved unique NAME (revealing
    /// unidentified uniques) + value on a backing panel; items above the value threshold get a gold
    /// border. Drawn whether the big map is open or not — it's a heads-up loot overlay.
    /// </summary>
    private void DrawItemLabels(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { } m || ctx.ItemLabels is not { Count: > 0 } labels) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        var onTag = new HashSet<int>();                        // tags that already carry one of our labels
        foreach (var it in labels)
        {
            var w = it.World;
            var cw = w.X*m[3] + w.Y*m[7] + w.Z*m[11] + m[15];
            if (cw <= 0.0001f) continue;                       // behind the camera
            var cx = w.X*m[0] + w.Y*m[4] + w.Z*m[8] + m[12];
            var cy = w.X*m[1] + w.Y*m[5] + w.Z*m[9] + m[13];
            var sx = (cx/cw/2f + 0.5f) * W;
            var sy = (0.5f - cy/cw/2f) * H;
            if (sx < 0 || sx > W || sy < 0 || sy > H) continue;

            if (it.ShowName && OwnTag(ctx, it, sx, sy, onTag) is { } tag)
            {
                // The game shows this drop's tag: one line beside it (the tag already says what the item is).
                var line = it.Value.Length == 0 || tag.Text.Contains(it.Value, StringComparison.Ordinal) ? it.Name : $"{it.Name} · {it.Value}";
                const float lineH = 20f;
                var beside = PlaceBeside(tag.X, tag.Y, tag.W, tag.H, 7.3f * TextUnits(line) + 10f, lineH, W);
                rt.FillRectangle(beside, _bPanel!);
                _bStyle!.Color = it.Highlight ? ColItemHi : ColItemText;
                if (it.Highlight) rt.DrawRectangle(beside, _bStyle, 2f);
                rt.DrawText(line, _tf!, new Rect(beside.Left + 5f, beside.Top + 2f, beside.Right - 2f, beside.Bottom - 1f),
                    _bStyle, DrawTextOptions.Clip);
            }
            else if (it.ShowName)
            {
                // UNIDENTIFIED unique: two stacked lines — resolved NAME over VALUE — on a backing panel
                // (the game hides the unID name, so we reveal it). Border when high-value.
                var text = $"{it.Name}\n{it.Value}";
                var halfW = MathF.Max(48f, 4.5f * MathF.Max(TextUnits(it.Name), TextUnits(it.Value) + 3));
                const float halfH = 19f;
                var panel = PlaceNear(sx - halfW, sy - halfH, 2f * halfW, 2f * halfH, H);
                sy = panel.Top + halfH;
                rt.FillRectangle(panel, _bPanel!);
                _bStyle!.Color = it.Color != 0 ? ColorFromU(it.Color) : it.Highlight ? ColItemHi : ColItemText;
                if (it.Highlight) rt.DrawRectangle(panel, _bStyle, 2.5f);
                rt.DrawText(text, _tf!, new Rect(sx - halfW + 4f, sy - halfH + 2f, sx + halfW - 2f, sy + halfH - 1f),
                    _bStyle, DrawTextOptions.Clip);
            }
            else
            {
                // Identified uniques + runes/essences/currency/…: VALUE-only compact chip (the game already
                // shows the item's name on its loot tag). Border when high-value.
                var halfW = MathF.Max(26f, 4.5f * (it.Value.Length + 1));
                const float halfH = 11f;
                var panel = new Vortice.RawRectF(sx - halfW, sy - halfH, sx + halfW, sy + halfH);
                rt.FillRectangle(panel, _bPanel!);
                _bStyle!.Color = it.Color != 0 ? ColorFromU(it.Color) : it.Highlight ? ColItemHi : ColItemText;
                if (it.Highlight) rt.DrawRectangle(panel, _bStyle, 2f);
                rt.DrawText(it.Value, _tf!, new Rect(sx - halfW + 3f, sy - halfH + 1f, sx + halfW - 2f, sy + halfH),
                    _bStyle, DrawTextOptions.Clip);
            }
        }
    }

    // Screen areas ground labels must not cover: the game's loot tags, then each label of ours once placed.
    private readonly List<Vortice.RawRectF> _taken = new();

    private void ResetTaken(RenderContext ctx)
    {
        _taken.Clear();
        if (ctx.GroundTags is { } tags)
            foreach (var t in tags) _taken.Add(new Vortice.RawRectF(t.X, t.Y, t.X + t.W, t.Y + t.H));
    }

    private Vortice.RawRectF? Blocking(in Vortice.RawRectF r)
    {
        foreach (var o in _taken)
            if (r.Left < o.Right && r.Right > o.Left && r.Top < o.Bottom && r.Bottom > o.Top) return o;
        return null;
    }

    /// <summary>The loot tag of a drop: the free tag naming its base that is closest to where the drop lies.</summary>
    private static GroundTag? OwnTag(RenderContext ctx, ItemLabel it, float sx, float sy, HashSet<int> used)
    {
        if (ctx.GroundTags is not { } tags || it.TagText.Length == 0) return null;
        var best = -1;
        var bestD = ctx.WindowHeight * 0.35f;
        for (var i = 0; i < tags.Count; i++)
        {
            var t = tags[i];
            if (used.Contains(i) || !t.Text.Contains(it.TagText, StringComparison.Ordinal)) continue;
            var d = MathF.Sqrt(MathF.Pow(t.X + t.W * 0.5f - sx, 2) + MathF.Pow(t.Y + t.H * 0.5f - sy, 2));
            if (d < bestD) { bestD = d; best = i; }
        }
        if (best < 0) return null;
        used.Add(best);
        return tags[best];
    }

    /// <summary>A w×h box level with a tag, just right of it (else left), sliding outwards past whatever is there.</summary>
    private Vortice.RawRectF PlaceBeside(float tx, float ty, float tw, float th, float w, float h, float screenW)
    {
        const float gap = 6f;
        var top = ty + (th - h) * 0.5f;
        Vortice.RawRectF Box(float x) => new(x, top, x + w, top + h);
        Vortice.RawRectF? Slide(bool right)
        {
            var x = right ? tx + tw + gap : tx - gap - w;
            for (var i = 0; i < 4 && x >= 0 && x + w <= screenW; i++)
            {
                var box = Box(x);
                if (Blocking(box) is not { } o) return box;
                x = right ? o.Right + gap : o.Left - gap - w;
            }
            return null;
        }
        var placed = Slide(true) ?? Slide(false) ?? Box(tx + tw + gap);
        _taken.Add(placed);
        return placed;
    }

    /// <summary>A w×h box at (x, y), moved up or down (whichever is nearer) until it covers nothing.</summary>
    private Vortice.RawRectF PlaceNear(float x, float y, float w, float h, float screenH)
    {
        const float gap = 3f;
        float? Slide(bool up)
        {
            var t = y;
            for (var i = 0; i < 12 && t >= 0 && t + h <= screenH; i++)
            {
                if (Blocking(new Vortice.RawRectF(x, t, x + w, t + h)) is not { } o) return t;
                t = up ? o.Top - gap - h : o.Bottom + gap;
            }
            return null;
        }
        var above = Slide(true); var below = Slide(false);
        var top = above is { } a && below is { } b ? (y - a <= b - y ? a : b) : above ?? below ?? y;
        var placed = new Vortice.RawRectF(x, top, x + w, top + h);
        _taken.Add(placed);
        return placed;
    }

    /// <summary>Approximate label width in half-width units: CJK / full-width glyphs count as 2.</summary>
    private static int TextUnits(string s)
    {
        var n = 0;
        foreach (var c in s) n += c >= 0x1100 ? 2 : 1;
        return n;
    }

    private static readonly Color4 ColItemHi   = new(1.00f, 0.80f, 0.20f, 1.0f);  // gold — above-threshold name + border

    private void DrawStashValuation(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.StashValueConfig is not { Enabled: true } cfg || ctx.StashValue is not { } values) return;
        if (cfg.ShowSlotLabels)
        {
            foreach (var slot in values.Labels)
            {
                var w = MathF.Max(slot.W, slot.Text.Length * 7f + 4f);
                var x = Math.Clamp(slot.X + (slot.W - w) / 2f, 0f, MathF.Max(0, ctx.WindowWidth - w));
                var y = MathF.Max(0, slot.Y + slot.H - 15f);
                rt.FillRectangle(new Vortice.RawRectF(x, y, x + w, y + 15f), _bPanel!);
                _bStyle!.Color = slot.Highlight ? ColItemHi : ColItemText;
                if (slot.Highlight) rt.DrawRectangle(new Vortice.RawRectF(slot.X, slot.Y, slot.X + slot.W, slot.Y + slot.H), _bStyle, 2f);
                rt.DrawText(slot.Text, _tf!, new Rect(x + 2f, y, w - 4f, 15f), _bStyle, DrawTextOptions.Clip);
            }
        }
        if (!cfg.ShowPanel) return;
        var nextY = 40f;
        foreach (var p in values.Panels)
        {
            var inventory = p.Panel == POE2Radar.Core.Game.UiItemPanelKind.Inventory;
            var collapsed = inventory ? cfg.InventoryPanelCollapsed : cfg.PanelCollapsed;
            var w = MathF.Min(260f, MathF.Max(20f, ctx.WindowWidth - 8f));
            var h = collapsed ? 24f : 44f + p.Top.Count * 16f;
            var x = inventory ? MathF.Min(p.AnchorX - w, ctx.WindowWidth * .5f - w / 2f) :
                MathF.Max(p.AnchorX, ctx.WindowWidth * .5f - w / 2f);
            x = Math.Clamp(x, 4f, MathF.Max(4f, ctx.WindowWidth - w - 4f));
            var y = Math.Clamp(MathF.Max(nextY, p.AnchorY), 4f, MathF.Max(4f, ctx.WindowHeight - h - 4f));
            nextY = y + h + 6f;
            rt.FillRectangle(new Vortice.RawRectF(x, y, x + w, y + h), _bPanel!);
            _bStyle!.Color = ColItemHi;
            var title = $"{(collapsed ? ">" : "v")} {UiText.T(inventory ? "Inventory" : "Stash tab")}  {p.Total}{(p.Complete ? "" : " " + UiText.T("(partial)"))}";
            rt.DrawText(title, _tf!, new Rect(x + 5f, y + 4f, w - 10f, 17f), _bStyle, DrawTextOptions.Clip);
            _legendRowRects.Add((new Vortice.RawRectF(x, y, x + w, y + 24f), inventory ? "inventory-value-collapse" : "stash-collapse"));
            if (collapsed) continue;
            var detail = $"{UiText.T("Priced")} {p.Priced}/{p.Items}" + (p.Complete ? "" : " " + UiText.T("(partial scan)")) + (p.LowConfidence > 0 ? " ?" : "");
            rt.DrawText(detail, _tf!, new Rect(x + 5f, y + 25f, w - 10f, 16f), _bText!, DrawTextOptions.Clip);
            var rowY = y + 43f;
            foreach (var row in p.Top)
            {
                _bStyle.Color = row.Exalted >= cfg.HighlightMinEx && !row.LowConfidence ? ColItemHi : ColItemText;
                rt.DrawText(row.Value, _tf!, new Rect(x + 5f, rowY, 72f, 16f), _bStyle, DrawTextOptions.Clip);
                if (w > 84f) rt.DrawText(row.Stack > 1 ? $"{row.Stack}x {GameLocale.ItemName(row.Name)}" : GameLocale.ItemName(row.Name), _tf!, new Rect(x + 79f, rowY, w - 84f, 16f), _bText!, DrawTextOptions.Clip);
                rowY += 16f;
            }
        }
    }
    private static readonly Color4 ColItemText = new(0.92f, 0.92f, 0.92f, 1.0f);  // off-white — below-threshold label

    /// <summary>Rune-crafting reward prices: a small value box just outside the right edge of each visible
    /// reward row in the "Runeshape Combinations" panel. Rects are screen-space (already scaled in
    /// Poe2Runeforge); text + tier color are precomputed in RadarApp. Screen-space, so no world projection.</summary>
    private void DrawRuneforge(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.RuneLabels is not { Count: > 0 } labels) return;
        const float gap = 8f, boxW = 96f, boxH = 22f;
        foreach (var r in labels)
        {
            var lx = r.X + r.W + gap;             // just past the row's right edge
            var cy = r.Y + r.H * 0.5f;            // vertically centered on the row
            var box = new Vortice.RawRectF(lx, cy - boxH * 0.5f, lx + boxW, cy + boxH * 0.5f);
            rt.FillRectangle(box, _bPanel!);
            _bStyle!.Color = ColorFromU(r.Color);
            rt.DrawText(r.Text, _tf!, new Rect(lx + 5f, cy - boxH * 0.5f + 2f, lx + boxW - 2f, cy + boxH * 0.5f - 1f),
                _bStyle, DrawTextOptions.Clip);
        }
    }

    /// <summary>Ritual tribute-shop reward values: a value chip centered on the bottom edge of each reward
    /// tile in the open shop. Rects are screen-space (already scaled in Poe2Live.ReadRitualRewards); text +
    /// tier color are precomputed in RadarApp. High-value rewards get a gold border. No world projection.</summary>
    private void DrawRitualRewards(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.RitualRewards is not { Count: > 0 } labels) return;
        const float boxH = 20f;
        // Jackpot rewards (≥ the divine threshold) pulse ~1.2×/s so they catch the eye even in a full shop.
        var pulse = 0.55f + 0.45f * (0.5f + 0.5f * MathF.Sin(Environment.TickCount64 * 0.001f * MathF.PI * 2.4f));
        foreach (var r in labels)
        {
            if (r.Jackpot) { DrawRitualJackpot(rt, r, pulse); continue; }
            var boxW = MathF.Max(44f, 7.5f * (r.Text.Length + 1));
            var cx = r.X + r.W * 0.5f;
            var top = r.Y + r.H - boxH;            // sit on the tile's bottom edge
            var box = new Vortice.RawRectF(cx - boxW * 0.5f, top, cx + boxW * 0.5f, top + boxH);
            rt.FillRectangle(box, _bPanel!);
            if (r.Highlight) { _bStyle!.Color = ColItemHi; rt.DrawRectangle(box, _bStyle, 2f); }
            _bStyle!.Color = ColorFromU(r.Color);
            rt.DrawText(r.Text, _tf!, new Rect(box.Left + 3f, top + 1f, box.Right - 2f, top + boxH - 1f),
                _bStyle, DrawTextOptions.Clip);
        }
    }

    /// <summary>A reward at or above the divine threshold: a tinted tile with a thick pulsing frame in the tier
    /// colour and a white inner line, plus a larger chip filled with that colour and bold dark text, so it reads
    /// by shape, size and motion as well as colour.</summary>
    private void DrawRitualJackpot(ID2D1RenderTarget rt, RitualLabel r, float pulse)
    {
        var c = ColorFromU(r.Color);
        var tile = new Vortice.RawRectF(r.X, r.Y, r.X + r.W, r.Y + r.H);
        _bStyle!.Color = new Color4(c.R, c.G, c.B, 0.08f + 0.14f * pulse);
        rt.FillRectangle(tile, _bStyle);
        _bStyle.Color = new Color4(c.R, c.G, c.B, pulse);
        rt.DrawRectangle(new Vortice.RawRectF(tile.Left - 2f, tile.Top - 2f, tile.Right + 2f, tile.Bottom + 2f), _bStyle, 4f);
        _bStyle.Color = new Color4(1f, 1f, 1f, 0.9f);
        rt.DrawRectangle(new Vortice.RawRectF(tile.Left + 1.5f, tile.Top + 1.5f, tile.Right - 1.5f, tile.Bottom - 1.5f), _bStyle, 1f);

        const float boxH = 26f;
        var boxW = MathF.Max(64f, 10f * (r.Text.Length + 1));
        var cx = r.X + r.W * 0.5f;
        var top = r.Y + r.H - boxH * 0.5f;     // straddle the tile's bottom edge, larger than a normal chip
        var box = new Vortice.RawRectF(cx - boxW * 0.5f, top, cx + boxW * 0.5f, top + boxH);
        _bStyle.Color = new Color4(c.R, c.G, c.B, 1f);
        rt.FillRectangle(box, _bStyle);
        _bStyle.Color = new Color4(1f, 1f, 1f, 1f);
        rt.DrawRectangle(box, _bStyle, 2f);
        _bStyle.Color = new Color4(0.05f, 0.05f, 0.08f, 1f);
        rt.DrawText(r.Text, _tfJackpot ?? _tf!, new Rect(box.Left + 5f, top + 2f, box.Right - 3f, top + boxH - 1f),
            _bStyle, DrawTextOptions.Clip);
    }

    private void DrawBattlefield(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.BattlefieldPlan is not { } plan) return;
        foreach (var badge in plan.Badges)
        {
            var slot = badge.Slot;
            if (!float.IsFinite(slot.X) || !float.IsFinite(slot.Y) || slot.W < 1 || slot.H < 1) continue;
            var width = Math.Min(slot.W, 150f);
            var x = slot.X + (slot.W - width) / 2f;
            var y = slot.Y + slot.H - 32f;
            var rect = new Rect(x, y, x + width, y + 32f);
            rt.FillRectangle(rect, _bPanel!);
            _bStyle!.Color = badge.Grade switch
            {
                BattlefieldAdvisor.Grade.Strong => ColorFromU(0xFF66E066),
                BattlefieldAdvisor.Grade.Good => ColorFromU(0xFF8FE3FF),
                BattlefieldAdvisor.Grade.Weak => ColorFromU(0xFFE06666),
                _ => ColorFromU(0xFFE6C84D),
            };
            rt.DrawRectangle(rect, _bStyle, 1f);
            rt.DrawText(badge.TargetCode, _tf!, new Rect(x + 4, y + 1, x + width - 3, y + 16), _bStyle, DrawTextOptions.Clip);
            rt.DrawText(badge.Reason, _tf!, new Rect(x + 4, y + 16, x + width - 3, y + 31), _bText!, DrawTextOptions.Clip);
        }
        var right = ctx.WindowWidth - 10f;
        var panel = new Rect(Math.Max(4f, right - 330f), 10f, right, 127f);
        rt.FillRectangle(panel, _bPanel!);
        rt.DrawText("Battlefield placement suggestions", _tf!, new Rect(panel.Left + 5, 12, right - 4, 28), _bText!, DrawTextOptions.Clip);
        rt.DrawText($"Power {plan.PlayerPower:N0} vs {plan.EnemyPower:N0}", _tf!, new Rect(panel.Left + 5, 29, right - 4, 45), _bText!, DrawTextOptions.Clip);
        rt.DrawText("F front · B back · lane 1 top-left", _tf!, new Rect(panel.Left + 5, 46, right - 4, 64), _bText!, DrawTextOptions.Clip);
        var laneWidth = (right - panel.Left - 8f) / 4f;
        foreach (var enemy in plan.Enemies)
        {
            var x = panel.Left + 4f + enemy.Lane * laneWidth;
            var edge = x + laneWidth - 2f;
            rt.DrawText($"Lane {enemy.Lane + 1}", _tf!, new Rect(x, 65, edge, 81), _bText!, DrawTextOptions.Clip);
            foreach (var cell in plan.Cells.Where(c => c.Lane == enemy.Lane))
            {
                var y = cell.IsFront ? 81f : 97f;
                var unit = cell.IsSiege ? "Siege" : cell.Unit is { } squad ? $"#{squad.SlotIndex}" : "—";
                rt.DrawText($"{cell.Code} {unit}", _tf!, new Rect(x, y, edge, y + 16), _bText!, DrawTextOptions.Clip);
            }
            _bStyle!.Color = ColorFromU(0xFFE6C84D);
            rt.DrawText(enemy.FrontTag.Length > 0 ? enemy.FrontTag : enemy.BackTag, _tf!, new Rect(x, 112, edge, 126), _bStyle, DrawTextOptions.Clip);
        }
    }

    /// <summary>Value chips drawn ON the game's own loot tags. Each rect is the tag's LIVE screen rect
    /// (from Poe2Live.TryUiElementRect, re-read per frame in RadarApp) — game-computed, so the chip tracks
    /// the tag exactly with no world projection and no jitter. Covers items the game already names (currency,
    /// runes, essences, fragments, identified uniques); unidentified uniques use the world-projected reveal
    /// in DrawItemLabels. High-value matches get a gold border (same palette as the item labels).</summary>
    private void DrawLootTags(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.LootTags is not { Count: > 0 } labels) return;
        const float boxH = 18f;
        foreach (var t in labels)
        {
            var cy = t.Y + t.H * 0.5f;            // vertically centered on the tag
            var boxW = MathF.Max(40f, 7.5f * (t.Value.Length + 1));
            var box = PlaceBeside(t.X, t.Y, t.W, t.H, boxW, boxH, ctx.WindowWidth);   // just past the tag's right edge
            var lx = box.Left;
            rt.FillRectangle(box, _bPanel!);
            _bStyle!.Color = t.Color != 0 ? ColorFromU(t.Color) : t.Highlight ? ColItemHi : ColItemText;
            if (t.Highlight) rt.DrawRectangle(box, _bStyle, 2f);
            rt.DrawText(t.Value, _tf!, new Rect(lx + 4f, cy - boxH * 0.5f + 1f, lx + boxW - 2f, cy + boxH * 0.5f - 1f),
                _bStyle, DrawTextOptions.Clip);
        }
    }

    /// <summary>Price bar for the item under the cursor: a single-line styled bar aligned to the game
    /// tooltip's content box (same left + width), drawn just below the tooltip. If the tooltip sits near the
    /// bottom of the screen the bar snaps to just ABOVE its top edge instead. Border/emphasis when highlighted.</summary>
    private void DrawHoverPrice(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.HoverPrice is not { } hp) return;
        const float rowH = 17f, gap = 3f, pad = 7f, charW = 7.3f;  // charW ≈ Consolas 12px advance
        var twoRow = !string.IsNullOrEmpty(hp.Sub);
        var chipH = (twoRow ? 2f * rowH : rowH) + 6f;
        // Chip width fits the longer line (monospace ⇒ width ≈ char count); wide enough for all the text.
        var maxLen = Math.Max(TextUnits(hp.Text), TextUnits(hp.Sub));
        if (ctx.WindowWidth <= 4f) return;
        var w = Math.Min(ctx.WindowWidth - 4f, MathF.Max(56f, maxLen * charW + 2f * pad));

        // Anchor to the item icon: centre the chip on the slot, just below it; flip above if no room below,
        // and clamp inside the screen so it never runs off an edge.
        var x = hp.X + hp.W * 0.5f - w * 0.5f;
        x = Math.Clamp(x, 2f, ctx.WindowWidth - w - 2f);
        var y = hp.Y + hp.H + gap;
        if (y + chipH > ctx.WindowHeight - 2f) y = hp.Y - chipH - gap;
        if (y < 2f) y = 2f;

        var box = new Vortice.RawRectF(x, y, x + w, y + chipH);
        rt.FillRectangle(box, _bPanel!);
        _bStyle!.Color = hp.Color != 0 ? ColorFromU(hp.Color) : hp.Highlight ? ColItemHi : ColItemText;
        rt.DrawRectangle(box, _bStyle, hp.Highlight ? 2f : 1f);
        // Row 1: stack total (emphasis colour). Row 2 (stacks only): per-unit, in dimmer white.
        rt.DrawText(hp.Text, _tf!, new Rect(x + pad, y + 3f, x + w - pad, y + rowH + 3f), _bStyle, DrawTextOptions.Clip);
        if (twoRow)
            rt.DrawText(hp.Sub, _tf!, new Rect(x + pad, y + rowH + 3f, x + w - pad, y + chipH - 2f), _bText!, DrawTextOptions.Clip);
    }

    private void DrawItemHighlights(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.ItemHighlights is not { Count: > 0 } highlights) return;
        foreach (var slot in highlights)
        {
            var inner = new Vortice.RawRectF(slot.X + 1, slot.Y + 1, slot.X + slot.W - 1, slot.Y + slot.H - 1);
            _bStyle!.Color = ParseColor(slot.Color, 1f);
            rt.DrawRectangle(inner, _bStyle, 2f);
            if (slot.Badge.Length == 0) continue;
            var badgeW = Math.Min(slot.W - 4, slot.Badge.Length * 7f + 8);
            if (badgeW < 10 || slot.H < 18) continue;
            var box = new Vortice.RawRectF(slot.X + 2, slot.Y + 2, slot.X + 2 + badgeW, slot.Y + 18);
            rt.FillRectangle(box, _bPanel!);
            rt.DrawText(slot.Badge, _tf!, new Rect(box.Left + 2, box.Top, box.Right, box.Bottom), _bStyle, DrawTextOptions.Clip);
        }
    }

    /// <summary>Unpack a 0xAARRGGBB color (precomputed in RadarApp.BuildHpSpecs) to a Color4 — no string
    /// parse or allocation, runs per bar per frame.</summary>
    private static Color4 ColorFromU(uint u)
        => new(((u >> 16) & 0xFF) / 255f, ((u >> 8) & 0xFF) / 255f, (u & 0xFF) / 255f, ((u >> 24) & 0xFF) / 255f);

    /// <summary>Runeshape-monolith map markers: a value-coloured ring with the hole count N inside, and a
    /// "{best} ex · {reward}" label to the right. Drawn on the big map (grid → screen via the same
    /// projection as entity dots / landmarks). Augments the generic POI dot with the monolith's value.</summary>
    private void DrawMonoliths(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        if (ctx.Monoliths is not { Count: > 0 } monos) return;
        foreach (var m in monos)
        {
            var p = Project(new NumVec2(m.Grid.X, m.Grid.Y), player, center, scale);
            _bStyle!.Color = ColorFromU(m.Color);
            rt.DrawEllipse(new Ellipse(p, 9f, 9f), _bStyle, 2.4f);          // value-coloured ring
            rt.DrawText(m.Holes.ToString(), _tf!,                           // N badge (white) inside the ring
                new Rect(p.X - 4f, p.Y - 8f, p.X + 10f, p.Y + 8f), _bText!, DrawTextOptions.Clip);
            var label = m.BestEx > 0 ? $"{m.BestEx:F0}ex · {m.BestName}" : $"{m.AnchorName} {m.Holes}h";
            rt.DrawText(label, _tf!, new Rect(p.X + 13f, p.Y - 8f, p.X + 340f, p.Y + 9f), _bStyle, DrawTextOptions.Clip);
        }
    }

    /// <summary>The nearby-monolith reward panel: a screen-space list (top-right) of the area's monoliths
    /// sorted by best value, each with its anchor + N + top priced rewards. Draws even with the big map
    /// closed (the values are read area-wide off the persistent devices).</summary>
    private void DrawMonolithPanel(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (!ctx.ShowMonolithPanel || ctx.Monoliths is not { Count: > 0 } monos) return;
        const float w = 248f, pad = 6f, lineH = 15f, headH = 17f, titleH = 18f;
        float x = ctx.WindowWidth - w - 10f, y = 90f;

        // Title bar doubles as a click target ("> "/"v " caret like the nav menu) — clicking it toggles
        // the collapsed state (persisted by RadarApp). Registered after DrawNavMenu's rect clear, so it
        // survives and is hit-tested for both clicks and the click-through gate.
        var collapsed = ctx.MonolithPanelCollapsed;
        var caret = collapsed ? "> " : "v ";

        if (collapsed)
        {
            // Collapsed: just the clickable header bar, keeping the count visible for quick reference.
            float ch = pad * 2f + titleH;
            rt.FillRectangle(new Vortice.RawRectF(x, y, x + w, y + ch), _bPanel!);
            rt.DrawText(caret + UiText.T($"Monoliths ({monos.Count})"), _tf!, new Rect(x + pad, y + pad, x + w - pad, y + pad + titleH), _bText!, DrawTextOptions.Clip);
            _legendRowRects.Add((new Vortice.RawRectF(x, y, x + w, y + ch), "mono-collapse"));
            return;
        }

        var list = monos.OrderByDescending(m => m.BestEx).Take(6).ToList();

        float h = pad * 2f + titleH;
        foreach (var m in list)
        {
            var rows = 0; foreach (var r in m.Rewards) if (r.Ex > 0 && rows < 3) rows++;
            h += headH + lineH * rows;
        }
        rt.FillRectangle(new Vortice.RawRectF(x, y, x + w, y + h), _bPanel!);

        float cy = y + pad;
        rt.DrawText(caret + UiText.T($"Monoliths ({monos.Count})"), _tf!, new Rect(x + pad, cy, x + w - pad, cy + titleH), _bText!, DrawTextOptions.Clip);
        _legendRowRects.Add((new Vortice.RawRectF(x, cy, x + w, cy + titleH), "mono-collapse"));
        cy += titleH;
        foreach (var m in list)
        {
            _bStyle!.Color = ColorFromU(m.Color);
            var hdr = m.BestEx > 0 ? $"{m.BestEx:F0}ex · {m.AnchorName} {m.Holes}h" : $"{m.AnchorName} {m.Holes}h";
            rt.DrawText(hdr, _tf!, new Rect(x + pad, cy, x + w - pad, cy + headH), _bStyle, DrawTextOptions.Clip);
            cy += headH;
            var shown = 0;
            foreach (var r in m.Rewards)
            {
                if (r.Ex <= 0 || shown >= 3) continue;
                if (r.Color != 0) _bStyle!.Color = ColorFromU(r.Color);
                rt.DrawText($"  {r.Ex,4:F0}  {r.Name}", _tf!, new Rect(x + pad, cy, x + w - pad, cy + lineH),
                    r.Color != 0 ? _bStyle! : _bText!, DrawTextOptions.Clip);
                cy += lineH; shown++;
            }
        }
    }

    private static readonly Color4 ColExchangeRec = ColorFromU(0xFF66E066u);   // green — best ratio (top of book)
    private static readonly Color4 ColExchangeVol = ColorFromU(0xFFE6C84Du);   // amber — deepest tier (most volume)
    private static readonly Color4 ColExchangeDim = ColorFromU(0xFF9A9488u);   // warm grey — labels/secondary
    private static readonly Color4 ColExchangeFill = ColorFromU(0xFF8FE3FFu);  // cyan — the hero (your fill result)
    private static readonly Color4 ColExchangeGold = ColorFromU(0xFFC8A24Du);  // Kalguur gold — title accent rule
    private static readonly Color4 ColExchangeBar = ColorFromU(0xFF6E5A30u);   // muted bronze — depth bars

    /// <summary>Show available tiers in the same order as Market Ratio. Bars show the stock
    /// at each rate and the right column accumulates it in units of the requested currency.</summary>
    private void DrawCurrencyExchange(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (!ctx.ExchangeOpen) return;
        var sell = ctx.ExchangeOffered ?? (IReadOnlyList<ExchangeRow>)Array.Empty<ExchangeRow>();
        if (sell.Count == 0) return;

        const float pad = 10f, rowH = 16f, titleH = 17f, subH = 14f, heroH = 18f, headH = 14f, sepH = 6f;
        const float w = 320f, tabW = 122f, tabH = 22f;
        // Pin to the exchange window: the card/tab sits just LEFT of the panel, top-aligned (fall back to the
        // top-right corner when the panel screen rect isn't available).
        bool pinned = ctx.ExchangePanelX > 1f;
        float anchorY = pinned ? ctx.ExchangePanelY : 10f;

        // Collapsed → a small "expand" tab; clicking it reopens (action "exchange-collapse").
        if (ctx.ExchangeCollapsed)
        {
            float tx = pinned ? Math.Max(4f, ctx.ExchangePanelX - tabW - 8f) : ctx.WindowWidth - tabW - 10f;
            var tab = new Vortice.RawRectF(tx, anchorY, tx + tabW, anchorY + tabH);
            rt.FillRectangle(tab, _bPanel!);
            _bStyle!.Color = ColExchangeGold;
            rt.FillRectangle(new Vortice.RawRectF(tx, anchorY + tabH - 2f, tx + tabW, anchorY + tabH), _bStyle);  // gold underline
            _bStyle.Color = ColExchangeFill;
            rt.DrawText(UiText.T("+ Sell Guide"), _tf!, new Rect(tx + 7f, anchorY + 2f, tx + tabW - 4f, anchorY + tabH), _bStyle, DrawTextOptions.Clip);
            _legendRowRects.Add((tab, "exchange-collapse"));
            return;
        }

        var rowsShown = sell.Count;
        var hasFill = ctx.ExchangeHaveQty > 0 && !string.IsNullOrEmpty(ctx.ExchangeFillNote);
        // The deepest tier (max marginal volume) gets the amber bar; scale all bars to the largest tier.
        var deepIdx = 0; long maxStock = 1;
        for (var i = 0; i < rowsShown; i++) if (sell[i].Stock > maxStock) { maxStock = sell[i].Stock; deepIdx = i; }

        float h = pad * 2f + titleH + subH + (hasFill ? heroH + sepH : 0f) + sepH + headH + rowH * rowsShown;
        float x = pinned ? Math.Max(4f, ctx.ExchangePanelX - w - 8f) : ctx.WindowWidth - w - 10f;
        // Keep the order inputs accessible on narrow screens.
        float y = pinned && ctx.ExchangePanelX < w + 12f
            ? Math.Min(anchorY + 260f, ctx.WindowHeight - h - 4f) : anchorY;
        rt.FillRectangle(new Vortice.RawRectF(x, y, x + w, y + h), _bPanel!);
        float lx = x + pad, rx = x + w - pad, cy = y + pad;

        // X close button (collapses to the tab), top-right of the card.
        float bx = x + w - 17f;
        _bStyle!.Color = ColExchangeDim;
        rt.DrawText("X", _tf!, new Rect(bx, y + 2f, x + w, y + 18f), _bStyle, DrawTextOptions.Clip);
        _legendRowRects.Add((new Vortice.RawRectF(bx - 3f, y + 2f, x + w, y + 19f), "exchange-collapse"));

        // Title + Kalguur-gold accent rule (the signature PoE touch); leave room for the X.
        rt.DrawText(UiText.T("Currency Exchange"), _tf!, new Rect(lx, cy, bx - 4f, cy + titleH), _bText!, DrawTextOptions.Clip);
        cy += titleH;
        _bStyle.Color = ColExchangeGold;
        rt.FillRectangle(new Vortice.RawRectF(lx, cy + 1f, rx, cy + 2.5f), _bStyle);
        cy += 4f;

        // Subtitle: best sell/buy ratios + spread, at a glance (warm grey).
        _bStyle.Color = ColExchangeDim;
        var sub = UiText.T(ctx.ExchangeSummary ?? "");
        rt.DrawText(sub, _tf!, new Rect(lx, cy, rx, cy + subH), _bStyle, DrawTextOptions.Clip);
        cy += subH;

        // Hero — the recommended sale ratio for the user's quantity (cyan, the one bold element).
        if (hasFill)
        {
            cy += sepH;
            _bStyle.Color = ColExchangeFill;
            rt.DrawText(ctx.ExchangeFillNote!, _tf!, new Rect(lx, cy, rx, cy + heroH), _bStyle, DrawTextOptions.Clip);
            cy += heroH;
        }

        // Depth ladder header + bars (the signature). ratio | bar∝volume | cumulative.
        cy += sepH;
        _bStyle.Color = ColExchangeDim;
        rt.DrawText(UiText.T("want:have"), _tf!, new Rect(lx, cy, lx + 76f, cy + headH), _bStyle, DrawTextOptions.Clip);
        rt.DrawText(UiText.T("stock (total)"), _tf!, new Rect(rx - 96f, cy, rx, cy + headH), _bStyle, DrawTextOptions.Clip);
        cy += headH;

        const float ratioW = 76f, cumW = 74f, barGap = 6f;
        float barX = lx + ratioW + barGap, barMaxW = rx - cumW - barGap - barX;
        for (var i = 0; i < rowsShown; i++)
        {
            var r = sell[i];
            var rowCol = i == 0 ? ColExchangeRec : i == deepIdx ? ColExchangeVol : ColText;
            // bar ∝ this tier's marginal volume; best=green, deepest=amber, else bronze.
            var bw = Math.Max(2f, (float)r.Stock / maxStock * barMaxW);
            _bStyle.Color = i == 0 ? ColExchangeRec : i == deepIdx ? ColExchangeVol : ColExchangeBar;
            rt.FillRectangle(new Vortice.RawRectF(barX, cy + 2f, barX + bw, cy + rowH - 2f), _bStyle);
            _bStyle.Color = rowCol;
            rt.DrawText(ExchangeGuide.Rate(r), _tf!, new Rect(lx, cy, lx + ratioW, cy + rowH), _bStyle, DrawTextOptions.Clip);
            rt.DrawText(r.CumStock.ToString("N0"), _tf!, new Rect(rx - cumW, cy, rx, cy + rowH), _bStyle, DrawTextOptions.Clip);
            cy += rowH;
        }
    }

    /// <summary>Classic Expedition 3D world overlay: strictly explosive blast circles (with optional
    /// overlap merging), Detonator→#1→#N path polyline, numbered placement markers, and red X marks on
    /// bricking/avoided remnants (zero in-game settings/score UI).</summary>
    private void DrawExpeditionWorld(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.Expedition is not { } exp || ctx.CameraMatrix is not { } m) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        var playerWorld = ctx.PlayerWorld;

        NumVec2? Proj(float wx, float wy, float wz)
        {
            var cw = wx * m[3] + wy * m[7] + wz * m[11] + m[15];
            if (cw <= 0.0001f) return null;
            var cxp = wx * m[0] + wy * m[4] + wz * m[8] + m[12];
            var cyp = wx * m[1] + wy * m[5] + wz * m[9] + m[13];
            float sx = (cxp / cw / 2f + 0.5f) * W;
            float sy = (0.5f - cyp / cw / 2f) * H;
            return float.IsFinite(sx) && float.IsFinite(sy) ? new NumVec2(sx, sy) : null;
        }

        void DrawCircles(IReadOnlyList<POE2Radar.Core.Game.Vector3> centers, float radiusWorld, Color4 color, float stroke)
        {
            if (centers.Count == 0 || radiusWorld <= 1f) return;
            const int segs = 72;
            const float stepRad = MathF.PI * 2f / segs;
            float maxDist = 110f * Poe2.WorldToGridRatio + radiusWorld;
            float maxDistSq = maxDist * maxDist;
            float rSq = radiusWorld * radiusWorld;

            _bStyle!.Color = color;
            for (int c = 0; c < centers.Count; c++)
            {
                var pos = centers[c];
                if (playerWorld is { } pw)
                {
                    float pdx = pos.X - pw.X, pdy = pos.Y - pw.Y;
                    if (pdx * pdx + pdy * pdy > maxDistSq) continue;
                }

                for (int s = 0; s < segs; s++)
                {
                    float a1 = s * stepRad, a2 = (s + 1) * stepRad;
                    var (s1, c1) = MathF.SinCos(a1);
                    var (s2, c2) = MathF.SinCos(a2);
                    float x1 = pos.X + c1 * radiusWorld, y1 = pos.Y + s1 * radiusWorld;
                    float x2 = pos.X + c2 * radiusWorld, y2 = pos.Y + s2 * radiusWorld;

                    if (exp.MergeCircles && centers.Count > 1)
                    {
                        bool insideOther = false;
                        for (int o = 0; o < centers.Count; o++)
                        {
                            if (o == c) continue;
                            var op = centers[o];
                            float dx1 = x1 - op.X, dy1 = y1 - op.Y;
                            float dx2 = x2 - op.X, dy2 = y2 - op.Y;
                            if (dx1 * dx1 + dy1 * dy1 < rSq && dx2 * dx2 + dy2 * dy2 < rSq)
                            {
                                insideOther = true;
                                break;
                            }
                        }
                        if (insideOther) continue;
                    }

                    var p1 = Proj(x1, y1, pos.Z);
                    var p2 = Proj(x2, y2, pos.Z);
                    if (p1 is { } sp1 && p2 is { } sp2)
                    {
                        if ((sp1.X < -60f && sp2.X < -60f) || (sp1.X > W + 60f && sp2.X > W + 60f) ||
                            (sp1.Y < -60f && sp2.Y < -60f) || (sp1.Y > H + 60f && sp2.Y > H + 60f))
                            continue;
                        rt.DrawLine(sp1, sp2, _bStyle, stroke);
                    }
                }
            }
        }

        if (exp.ShowPlacedCircles && exp.PlacedExplosives.Count > 0)
            DrawCircles(exp.PlacedExplosives, exp.RadiusWorld, ParseColor(exp.PlacedCircleColor, 0.85f), 1.8f);

        if (exp.ShowPlannedCircles && exp.PlannedSteps.Count > 0)
        {
            var plannedWorlds = new POE2Radar.Core.Game.Vector3[exp.PlannedSteps.Count];
            for (int i = 0; i < exp.PlannedSteps.Count; i++) plannedWorlds[i] = exp.PlannedSteps[i].World;
            DrawCircles(plannedWorlds, exp.RadiusWorld, ParseColor(exp.PlannedCircleColor, 0.85f), 1.8f);
        }

        if (exp.ShowPathInWorld && exp.PlannedSteps.Count > 0)
        {
            _bStyle!.Color = ParseColor(exp.WorldPathColor, 0.90f);
            NumVec2? prev = Proj(exp.DetonatorWorld.X, exp.DetonatorWorld.Y, exp.DetonatorWorld.Z);
            foreach (var st in exp.PlannedSteps)
            {
                var cur = Proj(st.World.X, st.World.Y, st.World.Z);
                if (prev is { } pr && cur is { } cr)
                    rt.DrawLine(pr, cr, _bStyle, 2.2f);
                prev = cur;

                if (cur is { } sp && sp.X >= -40f && sp.X <= W + 40f && sp.Y >= -25f && sp.Y <= H + 25f)
                {
                    var label = st.PlacedNear ? $"#{st.Index} OK" : $"#{st.Index}";
                    float bw = label.Length * 7.4f + 10f, bh = 19f;
                    var box = new Vortice.RawRectF(sp.X - bw * 0.5f, sp.Y - bh * 0.5f, sp.X + bw * 0.5f, sp.Y + bh * 0.5f);
                    rt.FillRectangle(box, _bPanel!);
                    _bStyle.Color = st.PlacedNear ? new Color4(0.36f, 0.90f, 0.48f, 1f) : ParseColor(exp.WorldPathColor, 1f);
                    rt.DrawRectangle(box, _bStyle, 1.3f);
                    rt.DrawText(label, _tf!, new Rect(box.Left + 5f, box.Top + 1f, box.Right + 4f, box.Bottom), _bText!, DrawTextOptions.Clip);
                    _bStyle.Color = ParseColor(exp.WorldPathColor, 0.90f);
                }
            }
        }

        if (exp.ShowWarnings && exp.Warnings.Count > 0)
        {
            foreach (var w in exp.Warnings)
            {
                if (Proj(w.World.X, w.World.Y, w.World.Z) is not { } sp) continue;
                if (sp.X < -60f || sp.X > W + 60f || sp.Y < -40f || sp.Y > H + 40f) continue;

                const float r = 11f;
                _bStyle!.Color = new Color4(0.05f, 0.02f, 0.02f, 0.92f);
                rt.DrawLine(new NumVec2(sp.X - r, sp.Y - r), new NumVec2(sp.X + r, sp.Y + r), _bStyle, 5.5f);
                rt.DrawLine(new NumVec2(sp.X + r, sp.Y - r), new NumVec2(sp.X - r, sp.Y + r), _bStyle, 5.5f);

                _bStyle.Color = new Color4(1.0f, 0.22f, 0.22f, 1.0f);
                rt.DrawLine(new NumVec2(sp.X - r, sp.Y - r), new NumVec2(sp.X + r, sp.Y + r), _bStyle, 3.0f);
                rt.DrawLine(new NumVec2(sp.X + r, sp.Y - r), new NumVec2(sp.X - r, sp.Y + r), _bStyle, 3.0f);

                if (!string.IsNullOrEmpty(w.Reason))
                {
                    float tw = w.Reason.Length * 7.2f + 10f;
                    var tbox = new Vortice.RawRectF(sp.X - tw * 0.5f, sp.Y + r + 3f, sp.X + tw * 0.5f, sp.Y + r + 20f);
                    rt.FillRectangle(tbox, _bPanel!);
                    rt.DrawRectangle(tbox, _bStyle, 1f);
                    rt.DrawText(w.Reason, _tf!, new Rect(tbox.Left + 5f, tbox.Top, tbox.Right + 4f, tbox.Bottom), _bStyle, DrawTextOptions.Clip);
                }
            }
        }
    }

    /// <summary>Classic Expedition Large Map overlay: explosive blast circles, connecting path polyline,
    /// numbered #1..#N pips, and red X warning remnants in isometric map coordinates.</summary>
    private void DrawExpeditionMap(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        if (ctx.Expedition is not { } exp) return;

        void DrawMapCircles(IReadOnlyList<NumVec2> grids, float radiusGrid, Color4 color)
        {
            if (grids.Count == 0 || radiusGrid <= 1f) return;
            const int segs = 36;
            const float stepRad = MathF.PI * 2f / segs;
            float rSq = radiusGrid * radiusGrid;
            _bStyle!.Color = color;
            for (int c = 0; c < grids.Count; c++)
            {
                var g = grids[c];
                for (int s = 0; s < segs; s++)
                {
                    var (s1, c1) = MathF.SinCos(s * stepRad);
                    var (s2, c2) = MathF.SinCos((s + 1) * stepRad);
                    var g1 = new NumVec2(g.X + c1 * radiusGrid, g.Y + s1 * radiusGrid);
                    var g2 = new NumVec2(g.X + c2 * radiusGrid, g.Y + s2 * radiusGrid);
                    if (exp.MergeCircles && grids.Count > 1)
                    {
                        bool inside = false;
                        for (int o = 0; o < grids.Count; o++)
                        {
                            if (o == c) continue;
                            if (NumVec2.DistanceSquared(g1, grids[o]) < rSq && NumVec2.DistanceSquared(g2, grids[o]) < rSq)
                            { inside = true; break; }
                        }
                        if (inside) continue;
                    }
                    rt.DrawLine(Project(g1, player, center, scale), Project(g2, player, center, scale), _bStyle, 1.3f);
                }
            }
        }

        if (exp.ShowPlacedCircles && exp.PlacedExplosives.Count > 0)
        {
            var pg = new NumVec2[exp.PlacedExplosives.Count];
            for (int i = 0; i < pg.Length; i++)
                pg[i] = new NumVec2(exp.PlacedExplosives[i].X / Poe2.WorldToGridRatio, exp.PlacedExplosives[i].Y / Poe2.WorldToGridRatio);
            DrawMapCircles(pg, exp.RadiusGrid, ParseColor(exp.PlacedCircleColor, 0.70f));
        }

        if (exp.ShowPlannedCircles && exp.PlannedSteps.Count > 0)
        {
            var sg = new NumVec2[exp.PlannedSteps.Count];
            for (int i = 0; i < sg.Length; i++) sg[i] = exp.PlannedSteps[i].Grid;
            DrawMapCircles(sg, exp.RadiusGrid, ParseColor(exp.PlannedCircleColor, 0.70f));
        }

        if (exp.ShowPathOnMap && exp.PlannedSteps.Count > 0)
        {
            var lineCol = ParseColor(exp.MapPathColor, 0.95f);
            _bStyle!.Color = lineCol;
            var prev = Project(exp.DetonatorGrid, player, center, scale);
            foreach (var st in exp.PlannedSteps)
            {
                var p = Project(st.Grid, player, center, scale);
                rt.DrawLine(prev, p, _bStyle, 2.0f);
                prev = p;

                var pipCol = st.PlacedNear ? new Color4(0.36f, 0.90f, 0.48f, 1f) : lineCol;
                _bStyle.Color = pipCol;
                rt.FillEllipse(new Ellipse(p, 3.2f, 3.2f), _bStyle);
                rt.DrawText($"#{st.Index}", _tf!, new Rect(p.X + 4f, p.Y - 8f, p.X + 36f, p.Y + 8f), _bText!, DrawTextOptions.Clip);
                _bStyle.Color = lineCol;
            }
        }

        if (exp.ShowWarnings && exp.Warnings.Count > 0)
        {
            foreach (var w in exp.Warnings)
            {
                var p = Project(w.Grid, player, center, scale);
                const float r = 6.5f;
                _bStyle!.Color = new Color4(0.05f, 0.02f, 0.02f, 0.92f);
                rt.DrawLine(new NumVec2(p.X - r, p.Y - r), new NumVec2(p.X + r, p.Y + r), _bStyle, 4.0f);
                rt.DrawLine(new NumVec2(p.X + r, p.Y - r), new NumVec2(p.X - r, p.Y + r), _bStyle, 4.0f);
                _bStyle.Color = new Color4(1.0f, 0.22f, 0.22f, 1.0f);
                rt.DrawLine(new NumVec2(p.X - r, p.Y - r), new NumVec2(p.X + r, p.Y + r), _bStyle, 2.2f);
                rt.DrawLine(new NumVec2(p.X + r, p.Y - r), new NumVec2(p.X - r, p.Y + r), _bStyle, 2.2f);
            }
        }
    }

    /// <summary>
    /// Draw-only guidance routes rendered on the WORLD GROUND, shown when the big map is CLOSED.
    /// Each selected target's smoothed grid waypoints are converted to world space
    /// (grid × <see cref="GridConstants.GridToWorld"/>, at the player's world-Z plane) and projected
    /// via the camera WorldToScreen matrix — the same projection used for nameplates. Lines connect
    /// consecutive waypoints; a marker dot sits on each. Z is approximated by the player's height, so
    /// the line sits at the player's feet plane (it can float/sink on steep slopes — height TBD).
    /// </summary>
    private void DrawPathsWorld(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { } m || ctx.SelectedPaths.Count == 0) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;

        // Ground plane height = the LIVE player feet Z (read this frame, not from the world-rate entity
        // list — the local player is filtered out of that). Paths sit at the player's feet.
        var z = ctx.PlayerWorld?.Z ?? 0f;

        // Project a ground-plane world point to screen; null when it's behind the camera.
        NumVec2? Proj(float wx, float wy)
        {
            var cw = wx * m[3] + wy * m[7] + z * m[11] + m[15];
            if (cw <= 0.0001f) return null;
            var cxp = wx * m[0] + wy * m[4] + z * m[8] + m[12];
            var cyp = wx * m[1] + wy * m[5] + z * m[9] + m[13];
            return new NumVec2((cxp / cw / 2f + 0.5f) * W, (0.5f - cyp / cw / 2f) * H);
        }

        // The line head is pinned to the player's LIVE world position every frame, so the first segment is
        // always (you → next waypoint) and tracks you smoothly between world-rate path updates.
        NumVec2? anchor = ctx.PlayerWorld is { } pw ? Proj(pw.X, pw.Y) : null;

        foreach (var path in ctx.SelectedPaths)
        {
            if (path.Points.Count == 0) continue;
            _bPath!.Color = PathColor(path.ColorSlot);

            NumVec2? prev = anchor;
            foreach (var (gx, gy) in path.Points)
            {
                float wx = gx * GridConstants.GridToWorld, wy = gy * GridConstants.GridToWorld;
                if (Proj(wx, wy) is not { } p) { prev = null; continue; } // waypoint behind camera — break the line
                if (prev is { } pr) rt.DrawLine(pr, p, _bPath, 3f);
                rt.FillEllipse(new Ellipse(p, 4f, 4f), _bPath);
                prev = p;
            }
        }
    }

    /// <summary>
    /// The unit-space (≈[-1,1], centered) path geometry for a named library icon, built once and cached.
    /// Each library path's <c>d</c> is parsed (<see cref="SvgPath"/>) and normalized from its viewBox into
    /// the unit space the old hardcoded geometries used, so <see cref="DrawIcon"/> can stamp it with the
    /// same scale+translate transform. Unknown/unparseable names fall back to "Circle".
    /// </summary>
    private ID2D1PathGeometry? GetGeometry(string? name)
    {
        name ??= "Circle";
        if (_geoCache.TryGetValue(name, out var cached)) return cached;

        var built = BuildGeometry(name);
        if (built is null && !name.Equals("Circle", StringComparison.OrdinalIgnoreCase))
            built = GetGeometry("Circle"); // shared fallback instance (deduped on Dispose)
        _geoCache[name] = built;
        return built;
    }

    private ID2D1PathGeometry? BuildGeometry(string name)
    {
        if (!IconLibrary.Map.TryGetValue(name, out var def)) return null;

        // viewBox → unit space: center on the viewBox, uniform-scale so the larger half-extent maps to 1
        // (aspect-preserving; a square 0 0 24 24 box puts an edge point at ±1, matching the old shapes).
        float cx = def.VbX + def.VbW / 2f, cy = def.VbY + def.VbH / 2f;
        float scale = 2f / MathF.Max(def.VbW, def.VbH);
        NumVec2 N(NumVec2 p) => new((p.X - cx) * scale, (p.Y - cy) * scale);

        var factory = (ID2D1Factory)_window.RenderTarget.Factory;
        var geo = factory.CreatePathGeometry();
        bool any = false;
        using (var sink = geo.Open())
        {
            foreach (var d in def.Paths)
                foreach (var fig in SvgPath.Parse(d))
                {
                    sink.BeginFigure(N(fig.Start), FigureBegin.Filled);
                    foreach (var seg in fig.Segs)
                    {
                        switch (seg.Kind)
                        {
                            case SvgPath.SegKind.Line: sink.AddLine(N(seg.End)); break;
                            case SvgPath.SegKind.Cubic: sink.AddBezier(new BezierSegment { Point1 = N(seg.C1), Point2 = N(seg.C2), Point3 = N(seg.End) }); break;
                            case SvgPath.SegKind.Quad: sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = N(seg.C1), Point2 = N(seg.End) }); break;
                        }
                    }
                    sink.EndFigure(fig.Closed ? FigureEnd.Closed : FigureEnd.Open);
                    any = true;
                }
            sink.Close();
        }
        if (any) return geo;
        geo.Dispose();
        return null;
    }

    /// <summary>Draw a named library icon at screen point p with radius r, by stamping its cached unit
    /// geometry via a per-call scale+translate transform.</summary>
    private void DrawIcon(ID2D1RenderTarget rt, string shape, NumVec2 p, float r, ID2D1SolidColorBrush brush, bool filled)
    {
        var geo = GetGeometry(shape);
        if (geo is null) return;
        var prev = rt.Transform;
        rt.Transform = new Matrix3x2(r, 0f, 0f, r, p.X, p.Y);
        if (filled) rt.FillGeometry(geo, brush); else rt.DrawGeometry(geo, brush, 1.5f / r);
        rt.Transform = prev;
    }

    /// <summary>Parse a <c>#RRGGBB</c> color + 0..1 opacity into a Color4 (falls back to opaque white).</summary>
    private static Color4 ParseColor(string hex, float opacity)
    {
        var a = Math.Clamp(opacity, 0f, 1f);
        if (hex is { Length: >= 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            return new Color4(r / 255f, g / 255f, b / 255f, a);
        return new Color4(1f, 1f, 1f, a);
    }

    /// <summary>Clamp a 0..1 channel to a 0..255 byte (rounded).</summary>
    private static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);

    private void DrawMap(ID2D1RenderTarget rt, RenderContext ctx)
    {
        // MapCenter = window center + DefaultShift(0,-20) + Shift + manual offset.
        var center = new NumVec2(
            ctx.WindowWidth  * 0.5f + ctx.Map.ShiftX + ctx.OffsetX,
            ctx.WindowHeight * 0.5f + ctx.Map.ShiftY - 20f + ctx.OffsetY);
        var scale = ctx.Map.Zoom * (ctx.WindowHeight / 677f) * ctx.ScaleMul;
        var player = ctx.PlayerGrid;

        // Terrain bitmap, projected via the same affine grid→screen transform.
        if (ctx.ShowTerrain && ctx.Terrain is { } t)
        {
            _terrain ??= new TerrainBitmap(rt);
            var ci = ParseColor(ctx.TerrainStyle.InteriorColor, ctx.TerrainStyle.InteriorOpacity);
            var ce = ParseColor(ctx.TerrainStyle.EdgeColor, ctx.TerrainStyle.EdgeOpacity);
            var terrainStyle = new TerrainBitmap.TerrainStyle(
                ToByte(ci.B), ToByte(ci.G), ToByte(ci.R), ToByte(ci.A),
                ToByte(ce.B), ToByte(ce.G), ToByte(ce.R), ToByte(ce.A));
            _terrain.EnsureBuiltRaw(t.Walkable, t.Width, t.Height, ctx.AreaHash, inTransition: false, terrainStyle);
            if (_terrain.Bitmap is { } bmp)
            {
                var p00 = Project(new NumVec2(0, 0), player, center, scale);
                var p10 = Project(new NumVec2(t.Width, 0), player, center, scale);
                var p01 = Project(new NumVec2(0, t.Height), player, center, scale);
                var ex = (p10 - p00) / t.Width;
                var ey = (p01 - p00) / t.Height;
                var prev = rt.Transform;
                rt.Transform = new Matrix3x2(ex.X, ex.Y, ey.X, ey.Y, p00.X, p00.Y);
                rt.DrawBitmap(bmp, 1f, BitmapInterpolationMode.Linear, new Rect(0, 0, t.Width, t.Height));
                rt.Transform = prev;
            }
        }

        // Entity dots, decided by the UNIFIED display ruleset (single source of truth). Resolve picks
        // the first enabled rule that matches the entity (top-down, explicit precedence); null or a
        // Hide rule → not drawn; otherwise draw the rule's shape/color/size + optional label. (Junk is
        // still a pre-filter in Phase 1; the API serves every entity regardless for troubleshooting.)
        foreach (var e in ctx.Entities)
        {
            if (e.Category == Poe2Live.EntityCategory.Monster && !e.IsAlive) continue;
            if (ctx.HideJunk && JunkFilter.IsJunk(e.Metadata)) continue;
            if (ctx.CampaignMarkers?.SuppressedDuplicates.Contains(e.Id) == true) continue;

            var rule = ctx.Resolve?.Invoke(e);
            if (rule?.Hide == true) continue;
            var objective = ctx.CampaignMarkers?.Labels.GetValueOrDefault(e.Id);
            var fallback = ctx.Styles.Landmark;
            if (rule == null && (objective == null || !fallback.Enabled)) continue;

            var p = Project(new NumVec2(e.Grid.X, e.Grid.Y), player, center, scale);
            _bStyle!.Color = ParseColor(rule?.Color ?? fallback.Color, rule?.Opacity ?? fallback.Opacity);
            DrawIcon(rt, rule?.Shape ?? fallback.Shape, p, rule?.Size ?? fallback.Size, _bStyle, filled: true);
            var label = string.IsNullOrEmpty(rule?.Label) ? objective : UiText.T(rule.Label);   // built-in labels translate; user-typed ones pass through
            if (!string.IsNullOrEmpty(label))
                rt.DrawText(label, _tf!, new Rect(p.X + 7, p.Y - 7, p.X + 240, p.Y + 9), _bStyle, DrawTextOptions.Clip);
        }

        // Static tile landmarks (boss arena, treasure, …). Each is styled by its matching "Tile"
        // display rule (unified ruleset) when one applies — shape/color/size/label, or hidden; with no
        // matching tile rule it falls back to the default Landmark style. The layer draws when the
        // default style is enabled OR a tile resolver is wired (so tile rules work even if the default
        // landmark icon is turned off).
        var lmStyle = ctx.Styles.Landmark;
        if (lmStyle.Enabled || ctx.ResolveTile != null)
        {
            var defColor = ParseColor(lmStyle.Color, lmStyle.Opacity);
            foreach (var lm in ctx.Landmarks)
            {
                var tr = ctx.ResolveTile?.Invoke(lm.Path);
                if (tr is { Hide: true }) continue;                 // a tile rule hides this landmark
                if (tr is null && !lmStyle.Enabled) continue;       // no rule + default layer off → skip
                var shape = tr?.Shape ?? lmStyle.Shape;
                var color = tr != null ? ParseColor(tr.Color, tr.Opacity) : defColor;
                var size  = tr?.Size ?? lmStyle.Size;
                var p = Project(new NumVec2(lm.Center.X, lm.Center.Y), player, center, scale);
                _bStyle!.Color = color;
                DrawIcon(rt, shape, p, size, _bStyle, filled: true);
                // Rule label wins; else curated friendly label (if enabled); else the derived name.
                var label = tr?.Label is { Length: > 0 } rl ? UiText.T(rl)
                          : (ctx.UseCuratedLandmarks && lm.CuratedName is { } c ? GameLocale.Landmark(c) : lm.Name);
                rt.DrawText(label, _tf!, new Rect(p.X + 7, p.Y - 7, p.X + 240, p.Y + 9), _bStyle, DrawTextOptions.Clip);
            }
        }

        // Draw-only guidance routes: one full smoothed A* polyline per selected landmark, each in its
        // own legend color (precomputed by RadarApp). Drawn whenever a target is selected (selecting =
        // intent to navigate); not gated on ShowPath.
        DrawPaths(rt, ctx, player, center, scale);

        // Runeshape monoliths: value-coloured ring + N badge + value/reward label.
        DrawMonoliths(rt, ctx, player, center, scale);

        // Classic Expedition explosive placement rings, pathing polyline, and red X warning remnants.
        DrawExpeditionMap(rt, ctx, player, center, scale);

        // Player blip on top (toggleable — some prefer no self-marker).
        if (ctx.ShowPlayerBlip)
            rt.FillEllipse(new Ellipse(center, 5f, 5f), _bPlayer!);
    }

    /// <summary>
    /// Draw-only guidance routes. Each selected landmark gets its own smoothed walkable A* polyline
    /// (grid → screen), drawn in that landmark's legend color (<see cref="PathColor"/>). Routes are
    /// precomputed per-target by RadarApp; here we just project and stroke them.
    /// </summary>
    private void DrawPaths(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        foreach (var path in ctx.SelectedPaths)
        {
            if (path.Points.Count < 1) continue;
            _bPath!.Color = PathColor(path.ColorSlot);
            // Anchor the line head at the live player marker (center) so the route stays attached to the
            // player every frame, even between world-rate cursor updates / replans.
            NumVec2? prev = center;
            foreach (var (gx, gy) in path.Points)
            {
                var p = Project(new NumVec2(gx, gy), player, center, scale);
                if (prev is { } pr) rt.DrawLine(pr, p, _bPath, 2.4f);
                prev = p;
            }
        }
    }

    // ── Navigation-menu widget geometry (all in client/device pixels at 96 DPI). ──
    private const float NavPad = 6f, NavRowH = 18f, NavHeaderH = 22f, NavSwatch = 10f, NavPanelW = 230f;
    private const float NavMargin = 6f;                 // gap from the screen edge when pinned
    // ASCII corner buttons (Consolas lacks reliable ↖↗↙↘ glyphs, so we use these per spec).
    private static readonly (string Label, string Corner)[] NavCorners =
    {
        ("[TL]", "TopLeft"), ("[TR]", "TopRight"), ("[BL]", "BottomLeft"), ("[BR]", "BottomRight"),
    };

    /// <summary>
    /// The collapsible, corner-pinnable "POE2Radar" navigation menu. Always drawn (map open or not)
    /// while the overlay is Active + InGame; replaces the old status line AND the bottom-left legend.
    ///
    /// <para>COLLAPSED: a "POE2Radar" chip plus four corner buttons (<c>[TL] [TR] [BL] [BR]</c>).
    /// EXPANDED: the navigation targets (ctx.Legend) under the chip — a colored swatch + curated name
    /// per row; selected rows show a filled swatch in their route color + a highlight, unselected rows
    /// a dim outline swatch. No hotkey-hint line.</para>
    ///
    /// <para>Pinned via <see cref="RenderContext.NavMenuCorner"/>. The panel is anchored at the chosen
    /// corner and CLAMPED so the whole expanded dropdown stays on-screen: <c>*Right</c> right-aligns,
    /// <c>Bottom*</c> grows upward (chip pinned to the bottom edge, rows stacked above it). Every
    /// clickable rect is recorded into <see cref="LegendRowRects"/> with its Action string.</para>
    /// </summary>
    private void DrawNavMenu(ID2D1RenderTarget rt, RenderContext ctx)
    {
        _legendRowRects.Clear();

        var expanded = ctx.NavMenuExpanded;
        var controlsH = expanded && ctx.AutoRadar != null ? 2 * NavRowH : 0;
        var maxRows = Math.Max(0, (int)((ctx.WindowHeight - 2 * NavMargin - NavHeaderH - controlsH - 2 * NavPad) / NavRowH));
        var rowCount = expanded ? Math.Min(ctx.Legend.Count, maxRows) : 0;
        var clipped = expanded && rowCount < ctx.Legend.Count;
        var panelW   = NavPanelW;
        var panelH   = NavHeaderH + controlsH + rowCount * NavRowH + NavPad * 2;

        // Anchor at the chosen corner, then clamp so the whole panel (incl. dropdown) is on-screen.
        var corner   = ctx.NavMenuCorner;
        var isRight  = corner is "TopRight" or "BottomRight";
        var isBottom = corner is "BottomLeft" or "BottomRight";

        var left = isRight ? ctx.WindowWidth - NavMargin - panelW : NavMargin;
        var top  = isBottom ? ctx.WindowHeight - NavMargin - panelH : NavMargin;
        // Clamp into the window in case it's narrower/shorter than the panel.
        left = Math.Clamp(left, NavMargin, Math.Max(NavMargin, ctx.WindowWidth  - NavMargin - panelW));
        top  = Math.Clamp(top,  NavMargin, Math.Max(NavMargin, ctx.WindowHeight - NavMargin - panelH));

        rt.FillRectangle(new Vortice.RawRectF(left, top, left + panelW, top + panelH), _bPanel!);

        // Header row: when pinned to a Bottom corner the dropdown grows UPWARD, so the chip sits at
        // the BOTTOM of the panel and rows stack above it; otherwise the chip is at the top.
        var headerY = isBottom && expanded ? top + panelH - NavPad - NavHeaderH : top + NavPad;

        // "POE2Radar" chip (click → toggle dropdown). Sized to its text so the corner buttons sit after it.
        const string chip = "POE2Radar";
        var chipW = chip.Length * 7.3f + 8f;
        var chipRect = new Vortice.RawRectF(left + NavPad, headerY, left + NavPad + chipW, headerY + NavHeaderH - 2f);
        rt.FillRectangle(chipRect, _bPanel!);
        rt.DrawRectangle(chipRect, _bPlayer!, 1f);
        rt.DrawText((expanded ? "v " : "> ") + chip, _tf!,
            new Rect(chipRect.Left + 4f, headerY + 2f, chipRect.Right, headerY + NavHeaderH), _bText!, DrawTextOptions.Clip);
        _legendRowRects.Add((chipRect, "menu-toggle"));

        // Four corner buttons after the chip. The one matching the current corner is highlighted.
        var bx = chipRect.Right + 6f;
        foreach (var (label, c) in NavCorners)
        {
            var bw = label.Length * 7.3f + 4f;
            var bRect = new Vortice.RawRectF(bx, headerY, bx + bw, headerY + NavHeaderH - 2f);
            var sel = c == corner;
            rt.DrawText(label, _tf!, new Rect(bRect.Left, headerY + 2f, bRect.Right + 6f, headerY + NavHeaderH),
                sel ? _bPlayer! : _bOther!, DrawTextOptions.Clip);
            _legendRowRects.Add((bRect, "corner:" + c));
            bx += bw + 4f;
        }

        if (!expanded) return;

        // Dropdown rows. For Bottom corners the chip is at the bottom, so rows fill from the panel top.
        var rowTop = isBottom ? top + NavPad : headerY + NavHeaderH;
        var y = rowTop;
        if (ctx.AutoRadar is { } auto)
        {
            void DrawFilters((string Label, string Key, bool On)[] filters)
            {
                var x = left + NavPad;
                foreach (var (english, key, on) in filters)
                {
                    var label = UiText.T(english);
                    var width = TextUnits(label) * 7.3f + 10f;
                    var r = new Vortice.RawRectF(x, y + 1f, x + width, y + NavRowH - 1f);
                    var brush = on ? _bPlayer! : _bOther!;
                    rt.DrawRectangle(r, brush, 1f);
                    rt.DrawText(label, _tf!, new Rect(r.Left + 4, y, r.Right, y + NavRowH), brush, DrawTextOptions.Clip);
                    _legendRowRects.Add((r, "autoradar:" + key));
                    x += width + 3f;
                }
                y += NavRowH;
            }
            DrawFilters([(auto.Enabled ? "Auto on" : "Auto off", "enabled", auto.Enabled), ("Exit", "transitions", auto.Transitions),
                ("Boss", "bosses", auto.Bosses), ("WP", "waypoints", auto.Waypoints)]);
            DrawFilters([("Check", "checkpoints", auto.Checkpoints), ("Rewards", "rewards", auto.Rewards), ("Mechanics", "mechanics", auto.Mechanics)]);
        }
        // Keep selected targets accessible even when a large campaign area produces more rows than fit.
        var visible = clipped ? ctx.Legend.OrderByDescending(r => r.IsSelected).Take(Math.Max(0, rowCount - 1)) : ctx.Legend.AsEnumerable();
        foreach (var row in visible)
        {
            var rowRect = new Vortice.RawRectF(left, y, left + panelW, y + NavRowH);
            _legendRowRects.Add((rowRect, "target:" + row.Target.Id)); // click → TogglePathTarget(id)

            // Swatch: selected rows fill with their selection-order route color (matches DrawPaths);
            // unselected rows get just a dim outline so the click target is still visible.
            var swatchRect = new Vortice.RawRectF(left + NavPad, y + 3f, left + NavPad + NavSwatch, y + 3f + NavSwatch);
            if (row.IsSelected)
            {
                _bPath!.Color = PathColor(row.ColorSlot);
                rt.FillRectangle(swatchRect, _bPath);
            }
            else
            {
                _bPath!.Color = WithAlpha(_bOther!.Color, 0.45f);
                rt.DrawRectangle(swatchRect, _bPath, 1f);
            }

            // Selected rows get a "> " marker + the highlight color. Entity POIs get a "*" prefix so
            // they're distinguishable from tile landmarks at a glance. Name is already prettified/curated.
            var prefix = row.IsSelected ? "> " : (row.Target.IsEntity ? "* " : "  ");
            var text = prefix + row.Target.Name;
            var textBrush = row.IsSelected ? _bPlayer! : (row.Target.IsEntity ? _bLandmark! : _bText!);
            rt.DrawText(text, _tf!, new Rect(left + NavPad + NavSwatch + 5f, y, left + panelW - 4f, y + NavRowH), textBrush, DrawTextOptions.Clip);
            y += NavRowH;
        }
        if (clipped && rowCount > 0)
            rt.DrawText(UiText.T("More targets in dashboard"), _tf!, new Rect(left + NavPad, y, left + panelW - 4, y + NavRowH), _bOther!, DrawTextOptions.Clip);
    }

    private static Color4 WithAlpha(Color4 c, float a) => new(c.R, c.G, c.B, a);

    private static NumVec2 Project(NumVec2 cell, NumVec2 player, NumVec2 center, float scale)
    {
        var d = cell - player;
        var md = MapProjection.GridDeltaToMapDelta(new GameVec2 { X = d.X, Y = d.Y }, scale);
        return new NumVec2(center.X + md.X, center.Y + md.Y);
    }

    public void Dispose()
    {
        _bPlayer?.Dispose(); _bOther?.Dispose(); _bText?.Dispose(); _bPanel?.Dispose(); _bLandmark?.Dispose();
        _bPath?.Dispose(); _bStyle?.Dispose();
        foreach (var geo in _geoCache.Values.Where(g => g is not null).Distinct()) geo!.Dispose();
        _geoCache.Clear();
        _tf?.Dispose();
        _tfJackpot?.Dispose();
        _terrain?.Dispose();
        _atlasIcons?.Dispose();
    }
}
