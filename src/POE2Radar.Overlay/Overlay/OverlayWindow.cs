using System.Runtime.InteropServices;
using POE2Radar.Overlay.Native;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace POE2Radar.Overlay;

/// <summary>
/// Transparent, click-through, always-on-top overlay window with per-pixel alpha. Renders
/// via Direct2D (ID2D1DeviceContext) straight into a D3D11 flip-model composition swap chain
/// that DirectComposition presents behind a <c>WS_EX_NOREDIRECTIONBITMAP</c> window — no GDI
/// surface, no layered-window blit, no CPU readback. Every pixel can be drawn at arbitrary
/// premultiplied alpha and composites correctly with PoE underneath.
/// </summary>
public sealed class OverlayWindow : IDisposable
{
    /// <summary>
    /// Compatibility shim for renderer code that used to clear with a chroma key. With
    /// per-pixel alpha we clear with fully-transparent black instead.
    /// </summary>
    public static readonly Color4 ChromaKey = new(0f, 0f, 0f, 0f);

    private nint _hwnd;
    private nint _hInstance;
    private OverlayNative.WndProc _wndProcDelegate = null!;

    // Click-through state. The window is created WS_EX_TRANSPARENT (clicks pass through to PoE).
    // RadarApp flips this only while the cursor is over a clickable overlay region (the legend).
    // WS_EX_NOACTIVATE is set permanently so a captured click never steals focus from PoE.
    private bool _clickThrough = true;

    /// <summary>
    /// Raised on WM_LBUTTONDOWN with the click's CLIENT coordinates (x, y). The window only
    /// receives this message while it is NOT click-through (see <see cref="SetClickThrough"/>),
    /// i.e. only while the cursor is over a clickable overlay region. Purely local UI — nothing
    /// is ever sent to the game.
    /// </summary>
    public Action<int, int>? OnClientClick;

    private const uint WmTrayCallback = OverlayNative.WM_APP + 1;
    private const uint MenuExitId = 1;
    private bool _trayAdded;

    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1Factory1? _d2dFactory1;

    // GPU chain (rebuilt as a unit on device loss). Factories above survive a rebuild.
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDXGISwapChain1? _swapChain;
    private IDCompositionDevice? _dcompDevice;
    private IDCompositionTarget? _dcompTarget;
    private IDCompositionVisual? _dcompVisual;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private ID2D1Bitmap1? _targetBitmap;
    private long _lastRebuildTick; // throttles rebuild retries after a failed recovery

    public int Width { get; private set; } = 800;
    public int Height { get; private set; } = 600;
    public int OriginX { get; private set; }
    public int OriginY { get; private set; }
    public bool IsValid => _hwnd != 0 && _d2dContext != null && _targetBitmap != null;

    /// <summary>Bumped every time the GPU chain is rebuilt; device-dependent caches (brushes, bitmaps) must be recreated.</summary>
    public int Generation { get; private set; }

    /// <summary>The overlay's window handle (for client-coord conversion of the cursor, etc.).</summary>
    public nint Handle => _hwnd;

    /// <summary>
    /// The render target: a Direct2D device context targeting the composition swap chain's back
    /// buffer (ID2D1DeviceContext derives from ID2D1RenderTarget, so renderer code is unchanged).
    /// </summary>
    public ID2D1RenderTarget RenderTarget => _d2dContext!;
    public IDWriteFactory DWriteFactory => _dwriteFactory!;

    private OverlayWindow() { }

    public static OverlayWindow Create()
    {
        var ow = new OverlayWindow();
        ow.Initialize();
        return ow;
    }

    private void Initialize()
    {
        _hInstance = OverlayNative.GetModuleHandleW(null);
        _wndProcDelegate = WndProc;
        RegisterWindowClass();
        CreateOverlayHwnd();
        AddTrayIcon();
        InitializeDirect2D();
    }

    /// <summary>Add a system-tray icon so users have an obvious way to quit (right-click → Exit).</summary>
    private void AddTrayIcon()
    {
        var nid = new OverlayNative.NOTIFYICONDATAW
        {
            cbSize           = (uint)Marshal.SizeOf<OverlayNative.NOTIFYICONDATAW>(),
            hWnd             = _hwnd,
            uID              = 1,
            uFlags           = OverlayNative.NIF_MESSAGE | OverlayNative.NIF_ICON | OverlayNative.NIF_TIP,
            uCallbackMessage = WmTrayCallback,
            hIcon            = OverlayNative.LoadIconW(0, OverlayNative.IDI_APPLICATION),
            szTip            = "POE2Radar — right-click to Exit",
            szInfo           = "",
            szInfoTitle      = "",
        };
        _trayAdded = OverlayNative.Shell_NotifyIconW(OverlayNative.NIM_ADD, ref nid);
    }

    private void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        var nid = new OverlayNative.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<OverlayNative.NOTIFYICONDATAW>(),
            hWnd = _hwnd, uID = 1, szTip = "", szInfo = "", szInfoTitle = "",
        };
        OverlayNative.Shell_NotifyIconW(OverlayNative.NIM_DELETE, ref nid);
        _trayAdded = false;
    }

    private void ShowTrayMenu()
    {
        var menu = OverlayNative.CreatePopupMenu();
        if (menu == 0) return;
        OverlayNative.AppendMenuW(menu, OverlayNative.MF_STRING, MenuExitId, "Exit POE2Radar");
        OverlayNative.GetCursorPos(out var pt);
        OverlayNative.SetForegroundWindow(_hwnd); // standard tray-menu idiom so it dismisses correctly
        var cmd = OverlayNative.TrackPopupMenu(menu,
            OverlayNative.TPM_RIGHTBUTTON | OverlayNative.TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, 0);
        OverlayNative.DestroyMenu(menu);
        if (cmd == (int)MenuExitId) OverlayNative.PostQuitMessage(0);
    }

    private unsafe void RegisterWindowClass()
    {
        var className = "POE2RadarOverlay\0";
        fixed (char* pName = className)
        {
            var wc = new OverlayNative.WNDCLASSEXW
            {
                cbSize        = (uint)Marshal.SizeOf<OverlayNative.WNDCLASSEXW>(),
                style         = OverlayNative.CS_HREDRAW | OverlayNative.CS_VREDRAW,
                lpfnWndProc   = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance     = _hInstance,
                lpszClassName = (nint)pName,
            };
            OverlayNative.RegisterClassExW(&wc);
        }
    }

    private void CreateOverlayHwnd()
    {
        var exStyle = OverlayNative.WS_EX_TOPMOST
                    | OverlayNative.WS_EX_TRANSPARENT
                    | OverlayNative.WS_EX_LAYERED // required for WS_EX_TRANSPARENT to be click-through across processes
                    | OverlayNative.WS_EX_NOREDIRECTIONBITMAP
                    | OverlayNative.WS_EX_NOACTIVATE
                    | OverlayNative.WS_EX_TOOLWINDOW;

        _hwnd = OverlayNative.CreateWindowExW(
            exStyle,
            "POE2RadarOverlay",
            "POE2RadarOverlay",
            OverlayNative.WS_POPUP | OverlayNative.WS_VISIBLE,
            0, 0, 800, 600,
            0, 0, _hInstance, 0);

        if (_hwnd == 0)
            throw new InvalidOperationException("CreateWindowExW failed");

        // Content comes from a DirectComposition visual; full alpha just makes the layered window valid.
        OverlayNative.SetLayeredWindowAttributes(_hwnd, 0, 255, OverlayNative.LWA_ALPHA);
        OverlayNative.ShowWindow(_hwnd, OverlayNative.SW_SHOW);
    }

    private void InitializeDirect2D()
    {
        _d2dFactory1   = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        _d2dFactory    = _d2dFactory1;
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        CreateGpuChain(Width, Height);
    }

    /// <summary>
    /// Build D3D11 device -> composition swap chain -> DirectComposition visual on the HWND ->
    /// D2D device context targeting the back buffer. Throws on failure (caller decides).
    /// </summary>
    private void CreateGpuChain(int width, int height)
    {
        var levels = new[] { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0,
                             Vortice.Direct3D.FeatureLevel.Level_10_1, Vortice.Direct3D.FeatureLevel.Level_10_0 };
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
            out _d3dDevice, out _d3dContext).CheckError();

        using var dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice1>();
        dxgiDevice.MaximumFrameLatency = 1; // keep the flip queue short: no buffered frames behind the game

        using var dxgiFactory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        var desc = new SwapChainDescription1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
            Flags = SwapChainFlags.None,
        };
        _swapChain = dxgiFactory.CreateSwapChainForComposition(_d3dDevice, desc, null);

        _dcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcompDevice.CreateTargetForHwnd(_hwnd, true, out _dcompTarget).CheckError();
        _dcompVisual = _dcompDevice.CreateVisual();
        _dcompVisual.SetContent(_swapChain);
        _dcompTarget.SetRoot(_dcompVisual);
        _dcompDevice.Commit();

        _d2dDevice = _d2dFactory1!.CreateDevice(dxgiDevice);
        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        CreateTargetBitmap();

        Width = width;
        Height = height;
    }

    private void CreateTargetBitmap()
    {
        using var surface = _swapChain!.GetBuffer<IDXGISurface>(0);
        var props = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw);
        _targetBitmap = _d2dContext!.CreateBitmapFromDxgiSurface(surface, props);
        _d2dContext.Target = _targetBitmap;
    }

    private void DestroyGpuChain()
    {
        static void Try(Action a) { try { a(); } catch { /* device may already be gone */ } }
        Try(() => { if (_d2dContext != null) _d2dContext.Target = null; });
        Try(() => _targetBitmap?.Dispose());   _targetBitmap = null;
        Try(() => _d2dContext?.Dispose());     _d2dContext = null;
        Try(() => _d2dDevice?.Dispose());      _d2dDevice = null;
        Try(() => _dcompVisual?.Dispose());    _dcompVisual = null;
        Try(() => _dcompTarget?.Dispose());    _dcompTarget = null;
        Try(() => _dcompDevice?.Dispose());    _dcompDevice = null;
        Try(() => _swapChain?.Dispose());      _swapChain = null;
        Try(() => _d3dContext?.Dispose());     _d3dContext = null;
        Try(() => _d3dDevice?.Dispose());      _d3dDevice = null;
    }

    /// <summary>
    /// Resize the swap chain buffers to the new game-window size: release the D2D target, ResizeBuffers,
    /// recreate the target bitmap. Falls back to a full chain rebuild if anything fails.
    /// </summary>
    private void ResizeGpu(int width, int height)
    {
        try
        {
            _d2dContext!.Target = null;
            _targetBitmap?.Dispose();
            _targetBitmap = null;
            _swapChain!.ResizeBuffers(0, (uint)width, (uint)height, Vortice.DXGI.Format.Unknown, SwapChainFlags.None).CheckError();
            Width = width;
            Height = height;
            CreateTargetBitmap();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[overlay] swap-chain resize failed ({ex.Message}); rebuilding GPU chain");
            Width = width;
            Height = height;
            RebuildGpuChain();
        }
    }

    /// <summary>
    /// Device lost (DXGI_ERROR_DEVICE_REMOVED/RESET, D2DERR_RECREATE_TARGET): tear down and rebuild the whole
    /// GPU chain once. On failure the window stays invalid (renders are skipped) and a retry happens at most
    /// every 2 s. Never throws. Bumps <see cref="Generation"/> so the renderer re-creates its device resources.
    /// </summary>
    public void RebuildGpuChain()
    {
        var now = Environment.TickCount64;
        if (_lastRebuildTick != 0 && now - _lastRebuildTick < 2000) return;
        _lastRebuildTick = now;
        Console.WriteLine("[overlay] GPU device lost; rebuilding DirectComposition chain");
        DestroyGpuChain();
        try
        {
            CreateGpuChain(Width, Height);
            Generation++;
            Console.WriteLine("[overlay] GPU chain rebuilt");
        }
        catch (Exception ex)
        {
            DestroyGpuChain();
            Console.WriteLine($"[overlay] GPU chain rebuild failed: {ex.Message}");
        }
    }

    /// <summary>Call when a D2D EndDraw failed. Rebuilds the chain for device-lost codes; returns true if handled.</summary>
    public bool HandleDrawError(Exception ex)
    {
        if (ex is SharpGenException sg && IsDeviceLost(sg.ResultCode)) { RebuildGpuChain(); return true; }
        return false;
    }

    private static bool IsDeviceLost(Result r) =>
        r.Code == unchecked((int)0x887A0005) /* DXGI_ERROR_DEVICE_REMOVED */ ||
        r.Code == unchecked((int)0x887A0007) /* DXGI_ERROR_DEVICE_RESET */ ||
        r.Code == unchecked((int)0x88990001) /* D2DERR_RECREATE_TARGET */;

    /// <summary>
    /// Flip the finished frame to the compositor. Call after the renderer's <c>EndDraw</c>. Present(0,0):
    /// DirectComposition paces the visual on the DWM clock, so no vsync wait is needed (and waiting would
    /// stall the tick loop); the short frame latency set at device creation bounds the queue.
    /// </summary>
    public void Present()
    {
        if (_hwnd == 0 || _swapChain == null) return;
        try
        {
            var hr = _swapChain.Present(0, PresentFlags.None);
            if (hr.Failure)
            {
                if (IsDeviceLost(hr)) RebuildGpuChain();
                else Console.WriteLine($"[overlay] Present failed: 0x{hr.Code:X8}");
            }
        }
        catch (SharpGenException ex)
        {
            if (!HandleDrawError(ex)) Console.WriteLine($"[overlay] Present threw: {ex.Message}");
        }
    }

    /// <summary>Track the PoE window's screen rect; move/resize the window and swap chain if it changed.</summary>
    public bool TrackGameWindow(nint gameHwnd)
    {
        if (gameHwnd == 0) return false;
        if (!OverlayNative.GetWindowRect(gameHwnd, out var rect)) return false;

        var w = rect.Right  - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0) return false;

        if (_swapChain == null) { Width = w; Height = h; RebuildGpuChain(); } // retry after a failed recovery

        if (rect.Left != OriginX || rect.Top != OriginY || w != Width || h != Height)
        {
            bool resized = w != Width || h != Height;
            OriginX = rect.Left;
            OriginY = rect.Top;
            OverlayNative.SetWindowPos(_hwnd, 0, rect.Left, rect.Top, w, h,
                OverlayNative.SWP_NOZORDER | OverlayNative.SWP_NOACTIVATE);
            if (resized)
            {
                if (_swapChain != null) ResizeGpu(w, h);
                else { Width = w; Height = h; RebuildGpuChain(); }
            }
        }

        return true;
    }

    /// <summary>
    /// Toggle whether the overlay is click-through. When <paramref name="value"/> is true (default
    /// state) the window has <c>WS_EX_TRANSPARENT</c> and all clicks fall through to PoE; when false
    /// the window captures clicks (and receives <c>WM_LBUTTONDOWN</c>). <c>WS_EX_NOACTIVATE</c> stays
    /// set throughout, so capturing a click never steals keyboard focus from the game. Only touches
    /// this window's own ex-style — no input is ever sent to the game. No-ops when unchanged so we
    /// don't call SetWindowLongPtr every frame.
    /// </summary>
    public void SetClickThrough(bool value)
    {
        if (value == _clickThrough || _hwnd == 0) return;
        _clickThrough = value;

        var ex = (uint)OverlayNative.GetWindowLongPtrW(_hwnd, OverlayNative.GWL_EXSTYLE);
        ex = value
            ? ex | OverlayNative.WS_EX_TRANSPARENT
            : ex & ~OverlayNative.WS_EX_TRANSPARENT;
        OverlayNative.SetWindowLongPtrW(_hwnd, OverlayNative.GWL_EXSTYLE, (nint)ex);
    }

    public bool PumpMessages()
    {
        while (OverlayNative.PeekMessageW(out var msg, 0, 0, 0, OverlayNative.PM_REMOVE))
        {
            if (msg.message == OverlayNative.WM_QUIT) return false;
            OverlayNative.TranslateMessage(ref msg);
            OverlayNative.DispatchMessageW(ref msg);
        }
        return true;
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmTrayCallback)
        {
            var ev = (uint)(lParam & 0xFFFF);
            if (ev is OverlayNative.WM_RBUTTONUP or OverlayNative.WM_LBUTTONUP) ShowTrayMenu();
            return 0;
        }
        if (msg == OverlayNative.WM_LBUTTONDOWN)
        {
            // Only delivered while NOT click-through (cursor is over a clickable overlay region).
            // lParam packs client coords: low word = x, high word = y (both signed 16-bit).
            var x = (short)(lParam & 0xFFFF);
            var y = (short)((lParam >> 16) & 0xFFFF);
            OnClientClick?.Invoke(x, y);
            return 0;
        }
        if (msg == OverlayNative.WM_DESTROY)
        {
            OverlayNative.PostQuitMessage(0);
            return 0;
        }
        return OverlayNative.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        RemoveTrayIcon();
        DestroyGpuChain();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
        if (_hwnd != 0)
        {
            OverlayNative.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }
}
