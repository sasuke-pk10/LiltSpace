using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

public sealed class OverviewCallbacks
{
    public Action<string, int>? OnSelectSpace { get; set; }
    public Action<string, int>? OnOpenSpace { get; set; }
    public Action<string, int, string, int?>? OnMoveSpaceToMonitor { get; set; }
    public Action<string>? OnAddSpace { get; set; }
    public Action<string, int>? OnRemoveSpace { get; set; }
    public Action<string, int, int>? OnReorderSpace { get; set; }
    public Action<long>? OnFocusWindow { get; set; }
    public Func<long, string, int, bool>? OnMoveWindowToSpace { get; set; }
    public Func<long, string, int?, bool>? OnMoveWindowToNewSpace { get; set; }
    public Action<long, int>? OnMoveWindowToAdjacentMonitor { get; set; }
    public Action<string, int>? OnNavigateSpace { get; set; }
    public Action? OnRequestClose { get; set; }
}

/// <summary>
/// ウィンドウ D&amp;D およびスペースカード D&amp;D の両方に対応する独立トップモスト浮上ゴースト（Python v1.4.1 完全準拠）。
/// - ウィンドウモード: 140ms/16ms ease-out cubic で 0.48× 縮小・枠色＆透明度(242→208)補間・仮想画面外周クランプ
/// - スペースモード: 1.06× 浮き上がり・実小窓プレビュー・別モニター「→ モニター N」/バー外「キャンセル」(α=184)バッジ
/// </summary>
internal sealed class FloatingDragGhost : IDisposable
{
    private const int ShrinkDurationMs = 140;
    private const int ShrinkTickMs = 16;
    private const double WindowShrinkScale = 0.48;
    private const double SpaceLiftScale = 1.06;
    private const byte WindowAlphaFull = 242;
    private const byte WindowAlphaMini = 208;
    private const byte SpaceAlphaNormal = 240;
    private const byte SpaceAlphaCancel = 184;
    private const string TimerShrink = "drag_ghost_shrink";
    private const string TimerFlightFailsafe = "drag_ghost_flight_failsafe";
    private const string FlightClockKey = "drag_ghost_flight";
    private const int InterpolationHighQualityBilinear = 6;
    private const int PixelOffsetHalf = 4;
    private const int FlushSync = 1;

    private readonly ITimerScheduler _scheduler;
    private readonly SpaceSnapshotCache _cache;
    private readonly DesktopWallpaperCache _wallpapers;
    private readonly VsyncFrameClock _clock;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;
    private nuint _gdipToken;
    private bool _gdipStarted;
    private bool _classRegistered;
    private nint _hwnd;
    private string _themeId = ThemeCatalog.DefaultThemeId;

    private nint _memDc, _bitmap, _oldBitmap, _bits;
    private int _surfW, _surfH;

    private bool _visible;
    private bool _isSpaceMode;
    private long _dragHwnd;
    private int _dragSpaceId;
    private string _dragSpaceMonitorId = "";
    private int _dragSpaceNumber;
    private int _dragSpaceWindowCount;
    private (double X, double Y, double W, double H) _previewFrac = (0, 0, 1, 0.8);
    private long _dragSpaceFrontHwnd;
    private string _title = "";
    private int _fullW, _fullH;
    private double _curScale = 1.0;
    private double _startScale = 1.0;
    private double _targetScale = 1.0;
    private long _animStartTicks;
    private double _anchorFracX = 0.5;
    private double _anchorFracY = 0.5;
    private int _cursorX, _cursorY;
    private double _dpiScale = 1.0;
    private PixelRect _virtualBounds;
    private int _badgeMonitorNumber;
    private bool _badgeCancel;
    private byte _lastBaseAlpha = WindowAlphaFull;

    // 吸い込み中だけ使う。飛び始めに 1 回描いた絵（_flightMaster）を、固定サイズの描画面へ縮小して貼る
    private GhostFlight? _flight;
    private long _flightStartTicks;
    private nint _flightMaster;
    private nint _flightPixels;
    private nint _flightBitmap;
    private nint _flightGraphics;
    private byte _flightBaseAlpha;

    public FloatingDragGhost(ITimerScheduler scheduler, SpaceSnapshotCache cache, DesktopWallpaperCache wallpapers, string themeId, VsyncFrameClock clock)
    {
        _scheduler = scheduler;
        _cache = cache;
        _wallpapers = wallpapers;
        _clock = clock;
        _themeId = ThemeCatalog.Normalize(themeId);
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.DragGhost.{GetHashCode():x}";

        var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
        _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        if (_gdipStarted) CreateWindow();
    }

    public void SetTheme(string themeId) => _themeId = ThemeCatalog.Normalize(themeId);

    private void CreateWindow()
    {
        var hinst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hinst,
            lpszClassName = _className,
        };
        if (NativeMethods.RegisterClassExW(ref wc) == 0) return;
        _classRegistered = true;

        const uint ex = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
                        NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace DragGhost", NativeMethods.WS_POPUP, -10000, -10000, 120, 80, 0, 0, hinst, 0);
        if (_hwnd != 0)
        {
            try { NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
    }

    public void BeginWindow(
        long dragHwnd,
        string title,
        int cardW,
        int cardH,
        int grabOffsetX,
        int grabOffsetY,
        int cursorX,
        int cursorY,
        double dpiScale,
        PixelRect virtualBounds)
    {
        if (!_gdipStarted || _hwnd == 0) return;
        StopAnimations();
        _isSpaceMode = false;
        _dragHwnd = dragHwnd;
        _dragSpaceId = 0;
        _title = title;
        _dpiScale = Math.Clamp(dpiScale, 0.75, 4.0);
        _virtualBounds = virtualBounds;

        var srcW = Math.Max(1, cardW);
        var srcH = Math.Max(1, cardH);
        var minW = 140.0 * _dpiScale;
        var maxW = 360.0 * _dpiScale;
        var minH = 100.0 * _dpiScale;
        var maxH = 260.0 * _dpiScale;
        var fitScale = 1.0;
        if (srcW > maxW || srcH > maxH)
        {
            fitScale = Math.Min(maxW / srcW, maxH / srcH);
        }
        var scaledW = srcW * fitScale;
        var scaledH = srcH * fitScale;
        if (scaledW < minW && scaledH < minH)
        {
            var upScale = Math.Min(Math.Min(maxW / srcW, maxH / srcH), Math.Max(minW / srcW, minH / srcH));
            if (upScale > fitScale) fitScale = upScale;
        }
        _fullW = Math.Clamp((int)Math.Round(srcW * fitScale), (int)Math.Round(96 * _dpiScale), (int)Math.Round(maxW));
        _fullH = Math.Clamp((int)Math.Round(srcH * fitScale), (int)Math.Round(72 * _dpiScale), (int)Math.Round(maxH));

        _anchorFracX = Math.Clamp(grabOffsetX / (double)Math.Max(1, cardW), 0.05, 0.95);
        _anchorFracY = Math.Clamp(grabOffsetY / (double)Math.Max(1, cardH), 0.05, 0.95);
        _cursorX = cursorX;
        _cursorY = cursorY;
        _curScale = 1.0;
        _startScale = 1.0;
        _targetScale = 1.0;
        _badgeMonitorNumber = 0;
        _badgeCancel = false;
        _visible = true;
        RenderAndPosition(show: true);
    }

    public void BeginSpace(
        string sourceMonitorId,
        int spaceId,
        int spaceNumber,
        int windowCount,
        long frontHwnd,
        LayoutRect card,
        LayoutRect preview,
        int grabOffsetX,
        int grabOffsetY,
        int cursorX,
        int cursorY,
        double dpiScale,
        PixelRect virtualBounds)
    {
        if (!_gdipStarted || _hwnd == 0) return;
        StopAnimations();
        var (cardW, cardH) = (Math.Max(1, card.Width), Math.Max(1, card.Height));
        _previewFrac = ((preview.X - card.X) / (double)cardW, (preview.Y - card.Y) / (double)cardH, preview.Width / (double)cardW, preview.Height / (double)cardH);
        _isSpaceMode = true;
        _dragHwnd = 0;
        _dragSpaceMonitorId = sourceMonitorId;
        _dragSpaceId = spaceId;
        _dragSpaceNumber = spaceNumber;
        _dragSpaceWindowCount = windowCount;
        _dragSpaceFrontHwnd = frontHwnd;
        _title = $"スペース {spaceNumber}";
        _dpiScale = Math.Clamp(dpiScale, 0.75, 4.0);
        _virtualBounds = virtualBounds;

        _fullW = Math.Max(64, (int)Math.Round(cardW * SpaceLiftScale));
        _fullH = Math.Max(48, (int)Math.Round(cardH * SpaceLiftScale));
        _anchorFracX = Math.Clamp(grabOffsetX / (double)Math.Max(1, cardW), 0.05, 0.95);
        _anchorFracY = Math.Clamp(grabOffsetY / (double)Math.Max(1, cardH), 0.05, 0.95);
        _cursorX = cursorX;
        _cursorY = cursorY;
        _curScale = 1.0;
        _startScale = 1.0;
        _targetScale = 1.0;
        _badgeMonitorNumber = 0;
        _badgeCancel = false;
        _visible = true;
        RenderAndPosition(show: true);
    }

    public void MoveWindow(int cursorX, int cursorY, bool overSpacesBar)
    {
        if (!_visible || _isSpaceMode || _flight is not null) return;
        _cursorX = cursorX;
        _cursorY = cursorY;

        var desired = overSpacesBar ? WindowShrinkScale : 1.0;
        if (Math.Abs(desired - _targetScale) > 0.01)
        {
            _startScale = _curScale;
            _targetScale = desired;
            _animStartTicks = Stopwatch.GetTimestamp();
            _scheduler.SetInterval(TimerShrink, ShrinkTickMs, OnShrinkTick);
        }
        RenderAndPosition(show: false);
    }

    public void MoveSpace(int cursorX, int cursorY, int targetMonitorNumber, bool isCancel)
    {
        if (!_visible || !_isSpaceMode || _flight is not null) return;
        _cursorX = cursorX;
        _cursorY = cursorY;
        _badgeMonitorNumber = targetMonitorNumber;
        _badgeCancel = isCancel;
        RenderAndPosition(show: false);
    }

    private void OnShrinkTick()
    {
        if (!_visible || _isSpaceMode || _flight is not null)
        {
            _scheduler.Cancel(TimerShrink);
            return;
        }
        var elapsedMs = (Stopwatch.GetTimestamp() - _animStartTicks) * 1000.0 / Stopwatch.Frequency;
        var t = Math.Clamp(elapsedMs / ShrinkDurationMs, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
        _curScale = _startScale + (_targetScale - _startScale) * eased;
        RenderAndPosition(show: false);
        if (t >= 1.0)
        {
            _curScale = _targetScale;
            _scheduler.Cancel(TimerShrink);
        }
    }

    /// <summary>
    /// 移動が済んだウィンドウのゴーストを、移動先プレビュー（スクリーン座標）へ吸い込ませてから消す。
    /// 画面の更新ごとに進め、飛行中は描き直しも描画面の作り直しもしない。
    /// </summary>
    public void FlyTo(PixelRect target)
    {
        if (!_visible || _isSpaceMode)
        {
            End();
            return;
        }
        _scheduler.Cancel(TimerShrink);

        // いまの見た目をそのまま描いた描画面を、飛行の元絵として 1 回だけ写し取る
        RenderAndPosition(show: false);
        StartFlight(target, (fx, fy, fw, fh, t) => new GhostFlight(fx, fy, fw, fh, t));
    }

    /// <summary>
    /// 離した直後、移動を実行する前に呼ぶ。行き先の案内を消し、置いたあとの番号に描き直す。
    /// 移動するとスペースの画面の記録が消えるので、飛ばす絵はここで描いておく。
    /// </summary>
    public void PrepareLanding(int spaceNumber)
    {
        if (!_visible || !_isSpaceMode || _flight is not null) return;
        _title = $"スペース {spaceNumber}";
        _badgeMonitorNumber = 0;
        _badgeCancel = false;
        RenderAndPosition(show: false);
    }

    /// <summary>離したスペースのゴーストを、置き場所のカード（スクリーン座標）へ重ねてから消す。</summary>
    public void LandOn(PixelRect card)
    {
        if (!_visible || !_isSpaceMode)
        {
            End();
            return;
        }
        StartFlight(card, GhostFlight.Landing);
    }

    private void StartFlight(PixelRect target, Func<double, double, double, double, PixelRect, GhostFlight> create)
    {
        if (_hwnd == 0 || target.Width <= 0 || target.Height <= 0 || _flight is not null)
        {
            End();
            return;
        }
        var (x, y, w, h) = ComputeBody();
        if (!BeginFlightSurface())
        {
            End();
            return;
        }
        _flightBaseAlpha = _lastBaseAlpha;
        _flight = create(x + w / 2.0, y + h / 2.0, w, h, target);
        _flightStartTicks = 0;
        // 別モニターへ落とすと、移動先の一覧が前面に出てゴーストを覆うので、上へ戻してから飛ばす
        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        _clock.Subscribe(FlightClockKey, OnFlightFrame, defersWork: true);
        _scheduler.SetOnce(TimerFlightFailsafe, _flight.LengthMs + 400, End);
    }

    /// <summary>飛び始めの絵を複製し、以降のフレームで使う GDI+ の描画先を固定の描画面に 1 度だけ用意する。</summary>
    private bool BeginFlightSurface()
    {
        if (_memDc == 0 || _bits == 0 || _surfW <= 0 || _surfH <= 0) return false;
        var stride = _surfW * 4;
        // GDI+ の複製は元の画素メモリを共有し、描画面を消すと一緒に消えるので、画素を自前のメモリへ写す
        var size = stride * _surfH;
        _flightPixels = Marshal.AllocHGlobal(size);
        unsafe { Buffer.MemoryCopy((void*)_bits, (void*)_flightPixels, size, size); }
        if (NativeMethods.GdipCreateBitmapFromScan0(_surfW, _surfH, stride, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, _flightPixels, out _flightMaster) != 0 || _flightMaster == 0)
        {
            FreeFlightSurface();
            return false;
        }

        if (NativeMethods.GdipCreateBitmapFromScan0(_surfW, _surfH, stride, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, _bits, out _flightBitmap) != 0 || _flightBitmap == 0 ||
            NativeMethods.GdipGetImageGraphicsContext(_flightBitmap, out _flightGraphics) != 0 || _flightGraphics == 0)
        {
            FreeFlightSurface();
            return false;
        }
        NativeMethods.GdipSetInterpolationMode(_flightGraphics, InterpolationHighQualityBilinear);
        NativeMethods.GdipSetPixelOffsetMode(_flightGraphics, PixelOffsetHalf);
        return true;
    }

    private bool OnFlightFrame(long nowTicks)
    {
        if (!_visible || _flight is null || _flightGraphics == 0) return false;
        if (_flightStartTicks == 0) _flightStartTicks = nowTicks;
        var elapsedMs = (nowTicks - _flightStartTicks) * 1000.0 / Stopwatch.Frequency;
        if (_flight.IsFinished(elapsedMs))
        {
            End();
            return false;
        }
        DrawFlightFrame(_flight.At(elapsedMs));
        return true;
    }

    private void DrawFlightFrame(GhostFlightFrame frame)
    {
        // ウィンドウは整数位置にしか置けないので、端数は描画面の中で小数のまま吸収する
        var originX = (int)Math.Floor(frame.CenterX - _surfW / 2.0);
        var originY = (int)Math.Floor(frame.CenterY - _surfH / 2.0);
        var drawW = _surfW * frame.Scale;
        var drawH = _surfH * frame.Scale;
        NativeMethods.GdipGraphicsClear(_flightGraphics, 0x00000000);
        NativeMethods.GdipDrawImageRect(
            _flightGraphics,
            _flightMaster,
            (float)(frame.CenterX - originX - drawW / 2.0),
            (float)(frame.CenterY - originY - drawH / 2.0),
            (float)drawW,
            (float)drawH);
        NativeMethods.GdipFlush(_flightGraphics, FlushSync);

        var alpha = (byte)Math.Round(_flightBaseAlpha * Math.Clamp(frame.Opacity, 0.0, 1.0));
        var dst = new NativeMethods.POINT(originX, originY);
        var sz = new NativeMethods.SIZE(_surfW, _surfH);
        var src = new NativeMethods.POINT(0, 0);
        var blend = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, alpha, NativeMethods.AC_SRC_ALPHA);
        NativeMethods.UpdateLayeredWindow(_hwnd, 0, ref dst, ref sz, _memDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
    }

    private void FreeFlightSurface()
    {
        if (_flightGraphics != 0) { NativeMethods.GdipDeleteGraphics(_flightGraphics); _flightGraphics = 0; }
        if (_flightBitmap != 0) { NativeMethods.GdipDisposeImage(_flightBitmap); _flightBitmap = 0; }
        if (_flightMaster != 0) { NativeMethods.GdipDisposeImage(_flightMaster); _flightMaster = 0; }
        if (_flightPixels != 0) { Marshal.FreeHGlobal(_flightPixels); _flightPixels = 0; }
    }

    private void StopAnimations()
    {
        _scheduler.Cancel(TimerShrink);
        _scheduler.Cancel(TimerFlightFailsafe);
        _clock.Unsubscribe(FlightClockKey);
        _flight = null;
        FreeFlightSurface();
    }

    public void End()
    {
        StopAnimations();
        _visible = false;
        _dragHwnd = 0;
        _dragSpaceId = 0;
        if (_hwnd != 0)
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        }
    }

    /// <summary>ドラッグ中のウィンドウの絵の中心（スクリーン座標）。大きさが変わる途中でも、落ち着いた先の位置を返す。</summary>
    public int? WindowCenterX
    {
        get
        {
            if (!_visible || _isSpaceMode || _flight is not null) return null;
            var (x, _, w, _) = ComputeBody(_targetScale);
            return x + w / 2;
        }
    }

    private (int X, int Y, int W, int H) ComputeBody() => ComputeBody(_curScale);

    private (int X, int Y, int W, int H) ComputeBody(double scale)
    {
        var w = Math.Max(56, (int)Math.Round(_fullW * scale));
        var h = Math.Max(40, (int)Math.Round(_fullH * scale));
        var rawX = _cursorX - (int)Math.Round(w * _anchorFracX);
        var rawY = _cursorY - (int)Math.Round(h * _anchorFracY);
        if (_virtualBounds.Width > w && _virtualBounds.Height > h)
        {
            rawX = Math.Clamp(rawX, _virtualBounds.Left, _virtualBounds.Right - w);
            rawY = Math.Clamp(rawY, _virtualBounds.Top, _virtualBounds.Bottom - h);
        }
        return (rawX, rawY, w, h);
    }

    private void RenderAndPosition(bool show)
    {
        if (_hwnd == 0) return;
        var (rawX, rawY, w, h) = ComputeBody();
        var pad = SoftShadow.Extent(GhostShadow, _dpiScale);
        var surfW = w + pad * 2;
        var surfH = h + pad * 2;

        EnsureSurface(surfW, surfH);
        if (_memDc == 0 || _bits == 0) return;

        var theme = ThemeCatalog.Get(_themeId);
        var s = (float)_dpiScale;
        byte windowAlpha;

        if (NativeMethods.GdipCreateBitmapFromScan0(_surfW, _surfH, _surfW * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, _bits, out var gBmp) != 0 || gBmp == 0)
        {
            return;
        }
        nint g = 0;
        try
        {
            if (NativeMethods.GdipGetImageGraphicsContext(gBmp, out g) != 0 || g == 0) return;
            NativeMethods.GdipSetSmoothingMode(g, 4);
            NativeMethods.GdipSetPixelOffsetMode(g, PixelOffsetHalf);
            NativeMethods.GdipSetTextRenderingHint(g, GdiPlusHelper.TextOnTransparent);
            NativeMethods.GdipGraphicsClear(g, 0x00000000);
            NativeMethods.GdipFlush(g, FlushSync);

            if (_isSpaceMode)
            {
                windowAlpha = _badgeCancel ? SpaceAlphaCancel : SpaceAlphaNormal;
                DrawSpaceGhost(g, pad, w, h, s, theme);
            }
            else
            {
                var shrinkT = Math.Clamp((1.0 - _curScale) / (1.0 - WindowShrinkScale), 0.0, 1.0);
                windowAlpha = (byte)Math.Round(WindowAlphaFull + (WindowAlphaMini - WindowAlphaFull) * shrinkT);
                DrawWindowGhost(g, pad, w, h, s, theme);
            }
        }
        finally
        {
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            NativeMethods.GdipDisposeImage(gBmp);
        }

        _lastBaseAlpha = windowAlpha;
        var posX = rawX - pad;
        var posY = rawY - pad;

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            var dst = new NativeMethods.POINT(posX, posY);
            var sz = new NativeMethods.SIZE(_surfW, _surfH);
            var src = new NativeMethods.POINT(0, 0);
            var blend = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, windowAlpha, NativeMethods.AC_SRC_ALPHA);
            NativeMethods.UpdateLayeredWindow(_hwnd, sdc, ref dst, ref sz, _memDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
            if (show)
            {
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    /// <summary>持ち上げた面の影。一覧に置いてある窓より近くにあるので、少し濃く締まった影にする。</summary>
    private static readonly ShadowLayer[] GhostShadow = [new(0, 0.5, 0x38), new(6, 9, 0x70)];

    private void DrawWindowGhost(nint g, int pad, int w, int h, float s, ThemeSpec theme)
    {
        var rad = Math.Max(4f, 6f * s * (float)_curScale);
        var body = new LayoutRect(pad, pad, w, h);
        SoftShadow.Paint(_bits, _surfW, _surfH, body, rad, GhostShadow, s);
        if (_dragHwnd != 0 && _cache.GetWindowThumbnail(_dragHwnd) is { } tb &&
            GdiPlusHelper.DrawRoundedDibCover(g, body, tb.Bits, tb.Width, tb.Height, rad))
        {
            return;
        }
        GdiPlusHelper.DrawRoundedBox(g, body, rad, 0xF21B1F26);
        WithFont(fam => GdiPlusHelper.DrawText(g, fam, _title, new LayoutRect(pad + 8, pad, Math.Max(16, w - 16), h),
            Math.Max(9f, 13f * s * (float)_curScale), theme.TextPrimaryArgb, align: 1));
    }

    private void DrawSpaceGhost(nint g, int pad, int w, int h, float s, ThemeSpec theme)
    {
        var rad = 5.6f * s;
        // 一覧のカードと同じ並び（小窓の下に名前）。着地のときにぴったり重なるよう、小窓の位置もカードから写す
        var prevBox = new LayoutRect(
            pad + (int)Math.Round(_previewFrac.X * w), pad + (int)Math.Round(_previewFrac.Y * h),
            Math.Max(10, (int)Math.Round(_previewFrac.W * w)), Math.Max(10, (int)Math.Round(_previewFrac.H * h)));
        SoftShadow.Paint(_bits, _surfW, _surfH, prevBox, rad, GhostShadow, s);

        var drawn = false;
        if (_dragSpaceWindowCount > 0)
        {
            if (_dragSpaceId > 0 && _cache.GetThumbnail(_dragSpaceId) is { } desk)
            {
                drawn = GdiPlusHelper.DrawRoundedDibCover(g, prevBox, desk.Bits, desk.Width, desk.Height, rad);
            }
            if (!drawn && _dragSpaceFrontHwnd > 0 && _cache.GetWindowThumbnail(_dragSpaceFrontHwnd) is { } front)
            {
                drawn = GdiPlusHelper.DrawRoundedDibCover(g, prevBox, front.Bits, front.Width, front.Height, rad);
            }
        }
        if (!drawn)
        {
            var wp = !string.IsNullOrEmpty(_dragSpaceMonitorId) ? _wallpapers.GetMiniPreview(_dragSpaceMonitorId) : null;
            if (wp is not { } wpDib || !GdiPlusHelper.DrawRoundedDibCover(g, prevBox, wpDib.Bits, wpDib.Width, wpDib.Height, rad))
            {
                GdiPlusHelper.DrawRoundedBox(g, prevBox, rad, 0xFF1D2129);
            }
        }
        GdiPlusHelper.DrawRing(g, prevBox, rad, 0, 2f * s, _badgeCancel ? 0x70FFFFFFu : theme.AccentArgb);

        var badge = OverviewLayoutCalculator.FitSpaceGhostBadge(w, _badgeMonitorNumber, _badgeCancel, _dpiScale);
        var labelY = prevBox.Bottom + (int)Math.Round(5 * s);
        var label = new LayoutRect(pad, labelY, w, Math.Max(14, pad + h - labelY));
        WithFont(fam =>
        {
            var font = 12.8f * s;
            if (string.IsNullOrEmpty(badge))
            {
                GdiPlusHelper.DrawFloatingText(g, fam, _title, label, font, theme.TextPrimaryArgb);
                return;
            }
            var badgeW = Math.Min(w, GdiPlusHelper.MeasureText(g, fam, badge, font) + (int)Math.Round(16 * s));
            var pill = new LayoutRect(pad + (w - badgeW) / 2, label.Y, badgeW, label.Height);
            GdiPlusHelper.DrawRoundedBox(g, pill, pill.Height / 2f, _badgeCancel ? 0xE61B1F26u : theme.AccentArgb);
            GdiPlusHelper.DrawText(g, fam, badge, pill, font, _badgeCancel ? theme.TextPrimaryArgb : theme.AccentFgArgb, align: 1);
        });
    }

    private static void WithFont(Action<nint> draw)
    {
        var fam = GdiPlusHelper.CreateUiFontFamily();
        try { draw(fam); }
        finally { if (fam != 0) NativeMethods.GdipDeleteFontFamily(fam); }
    }

    private void EnsureSurface(int w, int h)
    {
        if (_memDc != 0 && _surfW == w && _surfH == h) return;
        FreeSurface();
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            _memDc = NativeMethods.CreateCompatibleDC(sdc);
            if (_memDc == 0) return;
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
            _bitmap = NativeMethods.CreateDIBSection(_memDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _bits, 0, 0);
            if (_bitmap == 0 || _bits == 0) { FreeSurface(); return; }
            _oldBitmap = NativeMethods.SelectObject(_memDc, _bitmap);
            _surfW = w;
            _surfH = h;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private void FreeSurface()
    {
        if (_memDc != 0 && _oldBitmap != 0) NativeMethods.SelectObject(_memDc, _oldBitmap);
        if (_bitmap != 0) NativeMethods.DeleteObject(_bitmap);
        if (_memDc != 0) NativeMethods.DeleteDC(_memDc);
        _memDc = _bitmap = _oldBitmap = _bits = 0;
        _surfW = _surfH = 0;
    }

    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam) =>
        NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);

    public void Dispose()
    {
        End();
        FreeSurface();
        if (_hwnd != 0) { NativeMethods.DestroyWindow(_hwnd); _hwnd = 0; }
        if (_classRegistered) { NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); _classRegistered = false; }
        if (_gdipStarted) { NativeMethods.GdiplusShutdown(_gdipToken); _gdipStarted = false; }
    }
}

/// <summary>
/// 1 モニター分の「スペース一覧（Spaces Overview）」フルスクリーンオーバーレイ（Python v1.4.1 完全準拠）。
/// </summary>
internal sealed partial class Win32MonitorOverviewOverlay : IDisposable
{
    internal const int OpenAnimMs = 230;
    internal const int CloseAnimMs = 210;
    private const int SlideTickMs = 16;
    private const double SlideTauSec = 0.045;
    private const int MaxMiniThumbs = 6;
    private const int LiveThumbCaptureDelayMs = 100;

    private readonly MultiMonitorOverview _owner;
    private readonly ITimerScheduler _scheduler;
    private readonly SpaceSnapshotCache _cache;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;
    private readonly string _liveThumbTimerName;
    private readonly string _slideTimerName;
    private readonly string _appearClockKey;
    private readonly string _appearFailsafeTimerName;
    private bool _liveThumbQueued;
    private nuint _gdipToken;
    private bool _gdipStarted;
    private bool _classRegistered;
    private nint _hwnd;
    private string _themeId;

    private OverviewState? _state;
    private OverviewLayout? _layout;
    private bool _visible;
    private bool _trackingMouse;
    private HitTarget _hover = new("background", 0);
    private int _visibleCloseSpaceId;

    // ドラッグドロップ状態
    private bool _pointerDown;
    private bool _draggingWindow;
    private bool _draggingSpace;
    private int _downX, _downY;
    private HitTarget _downHit = new("background", 0);
    private long _downHwnd;
    private int _downSpaceId;
    private int _downSpaceIndex = -1;
    private int _reorderTargetIndex = -1;
    private bool _draggedToOtherMonitor;
    private int _incomingSpaceSlot = -1;
    private int _returningSpaceId;

    // 周囲スペースカードの指数減衰スライド補間
    private readonly Dictionary<int, double> _slideCurrent = [];
    private readonly Dictionary<int, double> _slideTarget = [];
    private double _addSlideCurrent;
    private double _addSlideTarget;
    private long _lastSlideTick;
    private LayoutRect? _spacePocketRect;

    // スペース追加時の出現アニメーション（ドラッグ時のスライドとは独立）
    private SpaceAppearAnimation? _appear;
    private long _appearStartTicks;
    private long _appearNowTicks;
    private int _landingSpaceId;

    // 外部（ウィンドウ D&D）からのドロップ強調
    private WindowDropTarget _externalDrop = new("none");

    // 背景ブラー DIB + シャープ原本 DIB + UI 描画 DIB + 合成ブレンド DIB
    private nint _sharpBgDc, _sharpBgBmp, _sharpBgOld;
    private nint _bgDc, _bgBmp, _bgOldBmp;
    private int _bgW, _bgH;
    private uint _veilArgb = ThemeCatalog.OverviewVeilArgb;
    private nint _bufDc, _bufBmp, _bufOldBmp, _bufBits;
    private int _bufW, _bufH;
    private nint _blendDc, _blendBmp, _blendOldBmp, _blendBits;
    private int _blendW, _blendH;

    // DWM ライブサムネイル（中央ウィンドウ + 上部小窓ミニサムネイル）
    private readonly Dictionary<long, nint> _thumbs = [];
    private readonly Dictionary<long, (int W, int H)> _thumbSourceSizes = [];
    private readonly Dictionary<long, nint> _miniThumbs = [];
    private readonly HashSet<int> _miniThumbSpaces = [];

    // 開閉アニメーション状態
    private bool _animating;
    private bool _animClosing;
    private bool _crossfadeEnabled;
    private double _animAlpha = 1.0;
    private long _closingFocusHwnd;
    private readonly Dictionary<long, LayoutRect> _animFromRects = [];
    private readonly Dictionary<long, LayoutRect> _animToRects = [];

    public string MonitorId => _state?.Monitor.Id ?? "";
    public OverviewState? State => _state;
    public OverviewLayout? Layout => _layout;
    public bool IsVisible => _visible;
    public bool IsInteracting => _pointerDown || _draggingWindow || _draggingSpace;
    public bool IsAnimating => _animating;
    public bool IsClosing => _animating && _animClosing;
    public nint Hwnd => _hwnd;

    public Win32MonitorOverviewOverlay(MultiMonitorOverview owner, ITimerScheduler scheduler, SpaceSnapshotCache cache, string themeId)
    {
        _owner = owner;
        _scheduler = scheduler;
        _cache = cache;
        _themeId = ThemeCatalog.Normalize(themeId);
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.Overview.{GetHashCode():x}";
        _liveThumbTimerName = $"overview_livethumb_{GetHashCode():x}";
        _slideTimerName = $"overview_spaceslide_{GetHashCode():x}";
        _appearClockKey = $"overview_spaceappear_{GetHashCode():x}";
        _appearFailsafeTimerName = $"overview_spaceappear_failsafe_{GetHashCode():x}";

        var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
        _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        if (_gdipStarted) CreateWindow();
    }

    public void SetTheme(string themeId)
    {
        _themeId = ThemeCatalog.Normalize(themeId);
        if (_visible) Redraw();
    }

    private void CreateWindow()
    {
        var hinst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hinst,
            hCursor = NativeMethods.LoadCursorW(0, new nint(NativeMethods.IDC_ARROW)),
            lpszClassName = _className,
        };
        if (NativeMethods.RegisterClassExW(ref wc) == 0) return;
        _classRegistered = true;

        const uint ex = NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW;
        _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace Overview", NativeMethods.WS_POPUP, -10000, -10000, 320, 240, 0, 0, hinst, 0);
        if (_hwnd != 0)
        {
            try { _excludedFromCapture = NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
    }

    /// <summary>表示前に一括キャプチャする（全モニター同時表示時に互いが写り込まないようにするため）。</summary>
    public void CaptureBackdropBeforeOpen(OverviewState state, IReadOnlyList<MonitorInfo> allMonitors)
    {
        CaptureFrostedBackdrop(state.Monitor.WorkArea, state, allMonitors, captureThumbnailsBeforeBlur: true);
    }

    public void OpenPrepared(OverviewState state, IReadOnlyList<MonitorInfo> allMonitors, bool focusWindow, bool animate)
    {
        if (!_gdipStarted || _hwnd == 0) return;
        FinishSpaceSlide(present: false);
        FreeExpandClose();
        _sharpBgStale = false;
        _state = state;
        _layout = OverviewLayoutCalculator.Compute(state);
        _hover = new HitTarget("background", 0);
        _visibleCloseSpaceId = 0;
        if (ResetDragState()) _owner.CancelAllDrags();
        ClearSpaceSlideState();
        StopAppearAnimation();

        var wa = state.Monitor.WorkArea;
        if (_bgDc == 0 || _bgW != wa.Width || _bgH != wa.Height)
        {
            CaptureFrostedBackdrop(wa, state, allMonitors, captureThumbnailsBeforeBlur: true);
        }

        // 先に DWM サムネイル登録（非表示 HWND でも登録可能）を済ませてから
        // PrepareOpenAnimation / RenderUiBuffer を描画し、SWP_SHOWWINDOW で表示する
        _visible = true;
        SyncThumbnails();

        if (animate)
        {
            PrepareOpenAnimation();
        }
        else
        {
            _animating = false;
            _animAlpha = 1.0;
            RenderUiBuffer();
        }

        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, wa.Left, wa.Top, wa.Width, wa.Height,
            (focusWindow ? 0u : NativeMethods.SWP_NOACTIVATE) | NativeMethods.SWP_SHOWWINDOW);
        if (focusWindow)
        {
            NativeMethods.SetForegroundWindow(_hwnd);
        }

        if (!animate)
        {
            PositionThumbnailsAtLayout(opacity: 255);
            SyncMiniThumbnails();
            Redraw();
        }
    }

    public void UpdateState(OverviewState state, IReadOnlyList<MonitorInfo> allMonitors)
    {
        if (!_visible) return;
        var slideDirection = SpaceSlideDirection(state);
        if (slideDirection == 0) FinishSpaceSlide(present: false);
        else PrepareOutgoingSpaceFace();
        _animating = false;
        _animClosing = false;
        _animAlpha = 1.0;
        var oldMonitor = _state?.Monitor;
        var activeSpaceChanged = _state?.Spaces.FirstOrDefault(s => s.IsActive)?.SpaceId
                                 != state.Spaces.FirstOrDefault(s => s.IsActive)?.SpaceId;
        var prevState = _state;
        var prevLayout = _layout;
        _state = state;
        _layout = OverviewLayoutCalculator.Compute(state);
        _hover = new HitTarget("background", 0);
        _visibleCloseSpaceId = 0;
        var shownLayout = prevLayout is null ? null : SpaceAppearAnimation.Displaced(prevLayout, _slideCurrent, _addSlideCurrent);
        var shownDx = _draggingSpace || _returningSpaceId != 0 || slideDirection != 0 ? null : new Dictionary<int, double>(_slideCurrent);
        var shownAddDx = _addSlideCurrent;
        ClearSpaceSlideState();
        if (_appear is not null && _appear.TargetsSameLayout(_layout))
        {
            _appear.Retarget(_layout);
        }
        else
        {
            StartAppearAnimation(
                SpaceAppearAnimation.TryLand(prevState, shownLayout, state, _layout, _landingSpaceId)
                ?? SpaceAppearAnimation.TryStart(prevState, shownLayout, state, _layout));
        }
        if (_appear is null && shownDx is not null && prevLayout is not null) SettleSpaceSlide(prevLayout, shownDx, shownAddDx);

        // 開いたときの画面は切替前のスペースなので、閉じる直前に切替先の画面へ撮り直すまでクロスフェードに使わない
        if (activeSpaceChanged)
        {
            _crossfadeEnabled = false;
            _sharpBgStale = true;
        }

        var wa = state.Monitor.WorkArea;
        if (oldMonitor is null || oldMonitor.WorkArea != wa)
        {
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, wa.Left, wa.Top, wa.Width, wa.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            CaptureFrostedBackdrop(wa, state, allMonitors, captureThumbnailsBeforeBlur: false);
        }

        _scheduler.SetOnce(_liveThumbTimerName, LiveThumbCaptureDelayMs, CaptureActiveSpaceLiveThumbnail);

        SyncThumbnails();
        if (slideDirection != 0)
        {
            SyncMiniThumbnails();
            if (StartSpaceSlide(slideDirection))
            {
                return;
            }
        }
        FinishSpaceSlide(present: false);
        PositionThumbnailsAtLayout(opacity: 255);
        SyncMiniThumbnails();
        Redraw();
    }

    private void CaptureActiveSpaceLiveThumbnail()
    {
        if (!_visible || _state is null || _animating || !_excludedFromCapture) return;
        if (_owner.Clock.IsDeferringWork)
        {
            // 全画面の撮影は重いので、吸い込み・出現アニメの途中では行わない
            if (_liveThumbQueued) return;
            _liveThumbQueued = true;
            _owner.RunAfterFrameAnimations(() =>
            {
                _liveThumbQueued = false;
                CaptureActiveSpaceLiveThumbnail();
            });
            return;
        }
        var activeSpace = _state.Spaces.FirstOrDefault(s => s.IsActive);
        if (activeSpace is null) return;
        var wa = _state.Monitor.WorkArea;
        if (wa.Width <= 0 || wa.Height <= 0) return;

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            _cache.StoreFromDc(activeSpace.SpaceId, _state.Monitor.Id, wa,
                activeSpace.WindowHandles ?? _state.Windows.Select(w => w.Hwnd).ToList(),
                sdc, wa.Left, wa.Top, storeFull: false);
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
        SyncMiniThumbnails();
        Redraw();
    }

    public bool PrepareCloseAnimation(long focusHwnd)
    {
        if (!_visible || _layout is null || _state is null) return false;
        FinishSpaceSlide(present: false);
        FreeExpandClose();
        if (ResetDragState()) _owner.CancelAllDrags();
        ClearSpaceSlideState();
        StopAppearAnimation();
        UnregisterMiniThumbnails();
        RefreshCrossfadeSourceAfterSwitch();
        AnimationDurationMs = CloseAnimMs;

        _closingFocusHwnd = focusHwnd;
        if (focusHwnd != 0 && _thumbs.ContainsKey(focusHwnd))
        {
            BringThumbnailToFront(focusHwnd);
        }

        _animFromRects.Clear();
        _animToRects.Clear();
        var wa = _state.Monitor.WorkArea;
        var winByHwnd = _state.Windows.ToDictionary(w => w.Hwnd);

        foreach (var card in _layout.WindowCards)
        {
            var fitted = FitForThumbnail(card.Hwnd, card.ThumbRect);
            _animFromRects[card.Hwnd] = fitted;
            if (winByHwnd.TryGetValue(card.Hwnd, out var info) && info.ScreenRect is { Width: > 0, Height: > 0 } sr)
            {
                var rel = new LayoutRect(sr.Left - wa.Left, sr.Top - wa.Top, Math.Max(40, sr.Width), Math.Max(30, sr.Height));
                _animToRects[card.Hwnd] = FitForThumbnail(card.Hwnd, rel);
            }
            else
            {
                _animToRects[card.Hwnd] = ExpandRectAroundCenter(fitted, 1.28);
            }
        }

        _animating = true;
        _animClosing = true;
        _animAlpha = 1.0;
        RenderUiBuffer();
        return true;
    }

    private void PrepareOpenAnimation()
    {
        if (_layout is null || _state is null) return;
        UnregisterMiniThumbnails();
        _animFromRects.Clear();
        _animToRects.Clear();
        var wa = _state.Monitor.WorkArea;
        var winByHwnd = _state.Windows.ToDictionary(w => w.Hwnd);

        foreach (var card in _layout.WindowCards)
        {
            var fittedTo = FitForThumbnail(card.Hwnd, card.ThumbRect);
            _animToRects[card.Hwnd] = fittedTo;
            if (winByHwnd.TryGetValue(card.Hwnd, out var info) && info.ScreenRect is { Width: > 0, Height: > 0 } sr)
            {
                var rel = new LayoutRect(sr.Left - wa.Left, sr.Top - wa.Top, Math.Max(40, sr.Width), Math.Max(30, sr.Height));
                _animFromRects[card.Hwnd] = FitForThumbnail(card.Hwnd, rel);
            }
            else
            {
                _animFromRects[card.Hwnd] = ExpandRectAroundCenter(fittedTo, 1.28);
            }
        }

        _crossfadeEnabled = _sharpBgDc != 0;
        AnimationDurationMs = OpenAnimMs;
        _animating = true;
        _animClosing = false;
        _animAlpha = 0.0;
        RenderUiBuffer();
        ApplyAnimationFrame(0.0);
    }

    public void ApplyAnimationFrame(double progress)
    {
        if (!_visible || !_animating) return;
        if (_expandClose is not null)
        {
            ApplyExpandCloseFrame(progress);
            return;
        }
        var eased = Win32SlideTransition.CubicBezier(progress, 0.25, 0.08, 0.22, 1.0);
        _animAlpha = _animClosing ? (1.0 - eased) : eased;

        foreach (var (hwnd, thumb) in _thumbs)
        {
            if (!_animFromRects.TryGetValue(hwnd, out var from) || !_animToRects.TryGetValue(hwnd, out var to))
                continue;
            var rx = (int)Math.Round(from.X + (to.X - from.X) * eased);
            var ry = (int)Math.Round(from.Y + (to.Y - from.Y) * eased);
            var rw = Math.Max(8, (int)Math.Round(from.Width + (to.Width - from.Width) * eased));
            var rh = Math.Max(8, (int)Math.Round(from.Height + (to.Height - from.Height) * eased));
            // DWM サムネイルは開閉とも常時不透明 255
            UpdateDwmThumbnailDirect(thumb, new LayoutRect(rx, ry, rw, rh), opacity: 255, visible: true);
        }

        PresentBufferWithCrossfade();
    }

    public void FinishOpenAnimation()
    {
        _animating = false;
        _animClosing = false;
        _animAlpha = 1.0;
        if (!_visible) return;
        PositionThumbnailsAtLayout(opacity: 255);
        SyncMiniThumbnails();
        Redraw();
    }

    public void HideImmediate()
    {
        FinishSpaceSlide(present: false);
        FreeExpandClose();
        _scheduler.Cancel(_liveThumbTimerName);
        _scheduler.Cancel(_slideTimerName);
        StopAppearAnimation();
        _animating = false;
        _animClosing = false;
        if (ResetDragState()) _owner.CancelAllDrags();
        ClearSpaceSlideState();
        StopAppearAnimation();
        UnregisterAllThumbnails();
        _visible = false;
        _externalDrop = new WindowDropTarget("none");
        if (_hwnd != 0)
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        }
    }

    public bool TryGetFreshBackdropForWindow(long hwnd, out nint sharpBgDc, out PixelRect workArea)
    {
        sharpBgDc = 0;
        workArea = default;
        if (!_visible || _sharpBgStale || _sharpBgDc == 0 || _state is null) return false;
        if (!_state.Windows.Any(w => w.Hwnd == hwnd)) return false;
        sharpBgDc = _sharpBgDc;
        workArea = _state.Monitor.WorkArea;
        return true;
    }

    public bool CanCaptureScreenBehind(long hwnd) =>
        _visible && _excludedFromCapture && _state is not null && _state.Windows.Any(w => w.Hwnd == hwnd);

    public void RestoreFocus()
    {
        if (_visible && _hwnd != 0)
        {
            NativeMethods.SetForegroundWindow(_hwnd);
        }
    }

    public void SetExternalWindowDrop(WindowDropTarget target)
    {
        if (_externalDrop == target) return;
        _externalDrop = target;
        if (_visible)
        {
            SyncMiniThumbnails();
            Redraw();
        }
    }

    /// <summary>候補地を空けている差し込み先（-1 はなし）。</summary>
    public int IncomingSpaceSlot => _incomingSpaceSlot;

    public void SetIncomingSpaceSlot(int slot)
    {
        if (_incomingSpaceSlot == slot) return;
        if (slot >= 0) FinishAppearAnimation();
        _incomingSpaceSlot = slot;
        UpdateSpaceSlideTargets();
    }

    public bool TryGetScreenPoint(int screenX, int screenY, out int localX, out int localY)
    {
        localX = localY = 0;
        if (!_visible || _state is null) return false;
        var wa = _state.Monitor.WorkArea;
        if (screenX < wa.Left || screenX >= wa.Right || screenY < wa.Top || screenY >= wa.Bottom) return false;
        localX = screenX - wa.Left;
        localY = screenY - wa.Top;
        return true;
    }

    public bool IsScreenPointOverSpacesBar(int screenX, int screenY)
    {
        if (!TryGetScreenPoint(screenX, screenY, out _, out var ly) || _layout is null) return false;
        return ly >= 0 && ly < _layout.TopBarRect.Bottom;
    }

    private static LayoutRect ExpandRectAroundCenter(LayoutRect r, double factor)
    {
        var nw = Math.Max(16, (int)Math.Round(r.Width * factor));
        var nh = Math.Max(16, (int)Math.Round(r.Height * factor));
        return new LayoutRect(r.CenterX - nw / 2, r.CenterY - nh / 2, nw, nh);
    }

    // --- スペースカード周囲の 16ms / tau=0.045s スライド補間 ---

    private double AppearProgress() =>
        _appear is null ? 1.0
        : _appearStartTicks == 0 ? 0.0
        : (_appearNowTicks - _appearStartTicks) * 1000.0 / Stopwatch.Frequency / _appear.LengthMs;

    private bool OnAppearFrame(long nowTicks)
    {
        if (!_visible || _appear is null)
        {
            FinishAppearAnimation();
            return false;
        }
        if (_appearStartTicks == 0) _appearStartTicks = nowTicks;
        _appearNowTicks = nowTicks;
        if (AppearProgress() >= 1.0)
        {
            FinishAppearAnimation();
            return false;
        }
        Redraw();
        return true;
    }

    private void StartAppearAnimation(SpaceAppearAnimation? animation)
    {
        StopAppearAnimation();
        if (animation is null) return;
        _appear = animation;
        // 次の画面更新から動かす。同じドロップで飛ぶゴーストと同じフレームで始まる
        _owner.Clock.Subscribe(_appearClockKey, OnAppearFrame, defersWork: true);
        _scheduler.SetOnce(_appearFailsafeTimerName, animation.LengthMs + 400, FinishAppearAnimation);
    }

    /// <summary>離したスペースを移す間だけ指定する。次の状態更新を、そのスペースの着地として動かす（0 で解除）。</summary>
    public void ExpectLanding(int spaceId) => _landingSpaceId = spaceId;

    /// <summary>元と同じ場所で離したとき。順番は変えず、そのカードへ着地させる。</summary>
    public void LandInPlace(int spaceId)
    {
        if (!_visible || _state is null || _layout is null) return;
        var shown = SpaceAppearAnimation.Displaced(_layout, _slideCurrent, _addSlideCurrent);
        ClearSpaceSlideState();
        StartAppearAnimation(SpaceAppearAnimation.TryLand(_state, shown, _state, _layout, spaceId));
        SyncMiniThumbnails();
        Redraw();
    }

    private void StopAppearAnimation()
    {
        _owner.Clock.Unsubscribe(_appearClockKey);
        _scheduler.Cancel(_appearFailsafeTimerName);
        _appear = null;
        _appearStartTicks = 0;
    }

    /// <summary>出現アニメーションを最終位置で確定し、外していたミニサムネイルを戻す。</summary>
    public void FinishAppearAnimation()
    {
        if (_appear is null) return;
        StopAppearAnimation();
        if (!_visible) return;
        SyncMiniThumbnails();
        Redraw();
    }

    private bool _slideTimerRunning;

    private void ClearSpaceSlideState()
    {
        _scheduler.Cancel(_slideTimerName);
        _slideTimerRunning = false;
        _slideCurrent.Clear();
        _slideTarget.Clear();
        _addSlideCurrent = 0;
        _addSlideTarget = 0;
        _spacePocketRect = null;
        _incomingSpaceSlot = -1;
        _returningSpaceId = 0;
    }

    /// <summary>カードの並びが変わらない更新では、よけていたカードを飛ばさず、いまの位置から元の位置へ戻す。</summary>
    private void SettleSpaceSlide(OverviewLayout previous, Dictionary<int, double> cardDx, double addDx)
    {
        if (_layout is null || (addDx == 0 && cardDx.Values.All(dx => dx == 0))) return;
        if (!previous.SpaceCards.Select(c => (c.SpaceId, c.Rect)).SequenceEqual(_layout.SpaceCards.Select(c => (c.SpaceId, c.Rect)))) return;
        foreach (var (id, dx) in cardDx) _slideCurrent[id] = dx;
        _addSlideCurrent = addDx;
        StartSpaceSlideTimer();
    }

    private void StartSpaceSlideTimer()
    {
        if (_slideTimerRunning) return;
        _lastSlideTick = Stopwatch.GetTimestamp();
        _slideTimerRunning = true;
        _scheduler.SetInterval(_slideTimerName, SlideTickMs, OnSpaceSlideTick);
    }

    private void UpdateSpaceSlideTargets()
    {
        if (_layout is null) return;
        var draggedFrom = _draggingSpace ? _downSpaceIndex : -1;
        var (targets, addTarget, pocket) = OverviewLayoutCalculator.ComputeSpaceDragTargets(
            _layout,
            draggedFromIndex: draggedFrom,
            reorderTargetIndex: _reorderTargetIndex,
            draggedToOtherMonitor: _draggedToOtherMonitor,
            incomingInsertSlot: _incomingSpaceSlot);

        var changed = _spacePocketRect != pocket || Math.Abs(_addSlideTarget - addTarget) > 0.01;
        if (!changed)
        {
            foreach (var sp in _layout.SpaceCards)
            {
                var nextDx = targets.TryGetValue(sp.SpaceId, out var dx) ? dx : 0.0;
                if (!_slideTarget.TryGetValue(sp.SpaceId, out var prevDx) || Math.Abs(prevDx - nextDx) > 0.01)
                {
                    changed = true;
                    break;
                }
            }
        }
        if (!changed)
        {
            // スライド不要のままドラッグが解除された場合も _returningSpaceId を確実に復帰させる
            if (!_slideTimerRunning && !_draggingSpace && _incomingSpaceSlot < 0 && _returningSpaceId != 0)
            {
                _returningSpaceId = 0;
                _spacePocketRect = null;
                SyncMiniThumbnails();
                Redraw();
            }
            return;
        }

        _spacePocketRect = pocket;
        _slideTarget.Clear();
        foreach (var sp in _layout.SpaceCards)
        {
            _slideTarget[sp.SpaceId] = targets.TryGetValue(sp.SpaceId, out var dx) ? dx : 0.0;
            _slideCurrent.TryAdd(sp.SpaceId, 0.0);
        }
        _addSlideTarget = addTarget;
        UnregisterMiniThumbnails();
        StartSpaceSlideTimer();
        Redraw();
    }

    private void OnSpaceSlideTick()
    {
        if (!_visible || _layout is null)
        {
            _scheduler.Cancel(_slideTimerName);
            _slideTimerRunning = false;
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - _lastSlideTick) / (double)Stopwatch.Frequency, 0.001, 0.1);
        _lastSlideTick = now;
        var alpha = 1.0 - Math.Exp(-dt / SlideTauSec);

        var anyMoving = false;
        foreach (var sp in _layout.SpaceCards)
        {
            var cur = _slideCurrent.GetValueOrDefault(sp.SpaceId, 0.0);
            var tgt = _slideTarget.GetValueOrDefault(sp.SpaceId, 0.0);
            var diff = tgt - cur;
            if (Math.Abs(diff) < 0.5)
            {
                _slideCurrent[sp.SpaceId] = tgt;
            }
            else
            {
                _slideCurrent[sp.SpaceId] = cur + diff * alpha;
                anyMoving = true;
            }
        }

        var addDiff = _addSlideTarget - _addSlideCurrent;
        if (Math.Abs(addDiff) < 0.5)
        {
            _addSlideCurrent = _addSlideTarget;
        }
        else
        {
            _addSlideCurrent += addDiff * alpha;
            anyMoving = true;
        }

        if (!anyMoving)
        {
            _scheduler.Cancel(_slideTimerName);
            _slideTimerRunning = false;
            if (!_draggingSpace && _incomingSpaceSlot < 0)
            {
                _returningSpaceId = 0;
                _spacePocketRect = null;
                SyncMiniThumbnails();
            }
        }
        Redraw();
    }

    // --- DWM サムネイル管理（中央ウィンドウ＋上部アクティブ小窓ミニサムネイル）---

    private void SyncThumbnails()
    {
        UnregisterAllThumbnails();
        if (_hwnd == 0 || _layout is null) return;
        // 背面→前面の順に登録し、フォーカス中 (IsFocused) を最後に登録して最前面保証
        var nonFocused = _layout.WindowCards.Where(c => !c.IsFocused && !c.IsMinimized).Reverse();
        var focused = _layout.WindowCards.Where(c => c.IsFocused && !c.IsMinimized);
        foreach (var card in nonFocused.Concat(focused))
        {
            if (NativeMethods.DwmRegisterThumbnail(_hwnd, new nint(card.Hwnd), out var thumb) == 0 && thumb != 0)
            {
                _thumbs[card.Hwnd] = thumb;
                if (NativeMethods.DwmQueryThumbnailSourceSize(thumb, out var srcSz) == 0 && srcSz.cx > 0 && srcSz.cy > 0)
                {
                    _thumbSourceSizes[card.Hwnd] = (srcSz.cx, srcSz.cy);
                }
            }
        }
    }

    private void SyncMiniThumbnails()
    {
        UnregisterMiniThumbnails();
        if (!_visible || _hwnd == 0 || _layout is null || _state is null || _animating) return;

        var suppressAll = _draggingSpace || _incomingSpaceSlot >= 0 || _slideTimerRunning || _returningSpaceId != 0 || _appear is not null;
        if (suppressAll) return;

        var wa = _state.Monitor.WorkArea;
        var liveVisible = new HashSet<long>();
        foreach (var sp in _layout.SpaceCards)
        {
            if (sp.WindowRects is null) continue;
            foreach (var (wHwnd, _) in sp.WindowRects)
            {
                if (wHwnd <= 0 || liveVisible.Contains(wHwnd)) continue;
                var h = new nint(wHwnd);
                if (!NativeMethods.IsWindow(h) || !NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h)) continue;
                if (NativeMethods.DwmGetWindowAttribute(h, NativeMethods.DWMWA_CLOAKED, out var cloaked, sizeof(uint)) == 0 && cloaked != 0)
                {
                    continue;
                }
                liveVisible.Add(wHwnd);
            }
        }

        var placements = OverviewPreviewPlanner.SelectMiniThumbCandidates(
            _layout,
            liveVisible,
            sp => _cache.IsThumbnailFresh(sp.SpaceId, _state.Monitor.Id, wa, sp.WindowHandles ?? []),
            _visibleCloseSpaceId,
            _externalDrop,
            suppressAll: false,
            maxPerActiveSpace: MaxMiniThumbs);

        foreach (var group in placements.GroupBy(p => p.SpaceId))
        {
            var spCard = _layout.SpaceCards.FirstOrDefault(c => c.SpaceId == group.Key);
            var requiredFront = spCard?.FrontWindowHwnd ?? 0;
            var staged = new List<(long Hwnd, nint Thumb, LayoutRect Dst)>();
            var frontOk = requiredFront <= 0;

            foreach (var p in group)
            {
                if (_miniThumbs.ContainsKey(p.Hwnd))
                {
                    if (p.Hwnd == requiredFront) frontOk = true;
                    continue;
                }
                if (NativeMethods.DwmRegisterThumbnail(_hwnd, new nint(p.Hwnd), out var thumb) == 0 && thumb != 0)
                {
                    if (NativeMethods.DwmQueryThumbnailSourceSize(thumb, out var srcSz) != 0 || srcSz.cx <= 0 || srcSz.cy <= 0)
                    {
                        try { NativeMethods.DwmUnregisterThumbnail(thumb); } catch { }
                        continue;
                    }
                    var dst = OverviewLayoutCalculator.ProjectWindowToSpacePreview(p.WindowRect, wa, p.PreviewRect);
                    staged.Add((p.Hwnd, thumb, dst));
                    if (p.Hwnd == requiredFront) frontOk = true;
                }
            }

            if (!frontOk || staged.Count == 0)
            {
                foreach (var (_, thumb, _) in staged)
                {
                    try { NativeMethods.DwmUnregisterThumbnail(thumb); } catch { }
                }
                continue;
            }

            foreach (var (hwnd, thumb, dst) in staged)
            {
                _miniThumbs[hwnd] = thumb;
                UpdateDwmThumbnailDirect(thumb, dst, opacity: 245, visible: true);
            }
            _miniThumbSpaces.Add(group.Key);
        }
    }

    private void BringThumbnailToFront(long hwnd)
    {
        if (!_thumbs.TryGetValue(hwnd, out var oldThumb)) return;
        NativeMethods.DwmUnregisterThumbnail(oldThumb);
        _thumbs.Remove(hwnd);
        if (NativeMethods.DwmRegisterThumbnail(_hwnd, new nint(hwnd), out var newThumb) == 0 && newThumb != 0)
        {
            _thumbs[hwnd] = newThumb;
            if (NativeMethods.DwmQueryThumbnailSourceSize(newThumb, out var srcSz) == 0 && srcSz.cx > 0 && srcSz.cy > 0)
            {
                _thumbSourceSizes[hwnd] = (srcSz.cx, srcSz.cy);
            }
        }
    }

    private void UnregisterMiniThumbnails()
    {
        foreach (var thumb in _miniThumbs.Values)
        {
            try { NativeMethods.DwmUnregisterThumbnail(thumb); } catch { }
        }
        _miniThumbs.Clear();
        _miniThumbSpaces.Clear();
    }

    private void UnregisterAllThumbnails()
    {
        UnregisterMiniThumbnails();
        foreach (var thumb in _thumbs.Values)
        {
            try { NativeMethods.DwmUnregisterThumbnail(thumb); } catch { }
        }
        _thumbs.Clear();
        _thumbSourceSizes.Clear();
    }

    private LayoutRect FitForThumbnail(long hwnd, LayoutRect dest)
    {
        return _thumbSourceSizes.TryGetValue(hwnd, out var src) && src.W > 0 && src.H > 0
            ? OverviewLayoutCalculator.FitThumbnailRect(dest, src.W, src.H)
            : dest;
    }

    private void PositionThumbnailsAtLayout(byte opacity, long dimmedHwnd = 0)
    {
        if (_layout is null) return;
        foreach (var card in _layout.WindowCards)
        {
            if (!_thumbs.TryGetValue(card.Hwnd, out var thumb)) continue;
            var op = card.Hwnd == dimmedHwnd ? (byte)90 : opacity;
            UpdateDwmThumbnailDirect(thumb, FitForThumbnail(card.Hwnd, card.ThumbRect), op, visible: true);
        }
    }

    private static void UpdateDwmThumbnailDirect(nint thumb, LayoutRect dstRect, byte opacity, bool visible, LayoutRect? source = null)
    {
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_OPACITY | NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY
                      | (source is null ? 0 : NativeMethods.DWM_TNP_RECTSOURCE),
            rcDestination = new NativeMethods.RECT(dstRect.X, dstRect.Y, dstRect.Right, dstRect.Bottom),
            rcSource = source is { } src ? new NativeMethods.RECT(src.X, src.Y, src.Right, src.Bottom) : default,
            opacity = opacity,
            fVisible = visible ? 1 : 0,
            fSourceClientAreaOnly = 0,
        };
        NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
    }

    // --- モニター壁紙ベース背景 + 開閉クロスフェード用実画面 (_sharpBgDc) ---

    private void CaptureFrostedBackdrop(PixelRect wa, OverviewState state, IReadOnlyList<MonitorInfo> allMonitors, bool captureThumbnailsBeforeBlur)
    {
        FreeBackdrop();
        if (wa.Width <= 0 || wa.Height <= 0) return;

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            if (!AllocDibSurface(sdc, wa.Width, wa.Height, out _sharpBgDc, out _sharpBgBmp, out _sharpBgOld)) return;
            if (!AllocDibSurface(sdc, wa.Width, wa.Height, out _bgDc, out _bgBmp, out _bgOldBmp, out var bgBits)) { FreeBackdrop(); return; }
            _bgW = wa.Width;
            _bgH = wa.Height;

            // 1. 開閉クロスフェード・スペースサムネ撮影用の実画面を _sharpBgDc に保持
            NativeMethods.BitBlt(_sharpBgDc, 0, 0, wa.Width, wa.Height, sdc, wa.Left, wa.Top, NativeMethods.SRCCOPY);

            if (captureThumbnailsBeforeBlur)
            {
                var activeSpace = state.Spaces.FirstOrDefault(s => s.IsActive);
                if (activeSpace is not null)
                {
                    _cache.StoreFromDc(activeSpace.SpaceId, state.Monitor.Id, wa,
                        activeSpace.WindowHandles ?? state.Windows.Select(w => w.Hwnd).ToList(),
                        _sharpBgDc, 0, 0, storeFull: true);
                }
            }

            // 2. スペース一覧の背景 (_bgDc) はモニターのデスクトップ壁紙をぼかしたもの
            var wp = _owner.Wallpapers.GetOrUpdate(state.Monitor, allMonitors);
            if (wp is { } backdrop && backdrop.BlurredDc != 0 && backdrop.Width == wa.Width && backdrop.Height == wa.Height)
            {
                NativeMethods.BitBlt(_bgDc, 0, 0, wa.Width, wa.Height, backdrop.BlurredDc, 0, 0, NativeMethods.SRCCOPY);
                NativeMethods.GdiFlush();
            }
            else
            {
                // フォールバック: 壁紙取得が完全に失敗した環境のみ実画面を滑らかにぼかす
                DesktopWallpaperCache.ApplySmoothBlur(sdc, _sharpBgDc, _bgDc, bgBits, wa.Width, wa.Height);
            }
            _veilArgb = WallpaperBlur.ReadableVeil(bgBits, wa.Width, wa.Height, ThemeCatalog.OverviewVeilArgb);
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private static void HalftoneStretch(nint dstDc, int dw, int dh, nint srcDc, int sw, int sh)
    {
        NativeMethods.SetStretchBltMode(dstDc, NativeMethods.HALFTONE);
        NativeMethods.SetBrushOrgEx(dstDc, 0, 0, 0);
        NativeMethods.StretchBlt(dstDc, 0, 0, dw, dh, srcDc, 0, 0, sw, sh, NativeMethods.SRCCOPY);
    }

    private static bool AllocDibSurface(nint sdc, int w, int h, out nint dc, out nint bmp, out nint oldBmp) =>
        AllocDibSurface(sdc, w, h, out dc, out bmp, out oldBmp, out _);

    private static bool AllocDibSurface(nint sdc, int w, int h, out nint dc, out nint bmp, out nint oldBmp, out nint bits)
    {
        dc = bmp = oldBmp = bits = 0;
        dc = NativeMethods.CreateCompatibleDC(sdc);
        if (dc == 0) return false;
        var bmi = new NativeMethods.BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
        bmp = NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out bits, 0, 0);
        if (bmp == 0) { NativeMethods.DeleteDC(dc); dc = 0; return false; }
        oldBmp = NativeMethods.SelectObject(dc, bmp);
        if (oldBmp == 0) { NativeMethods.DeleteObject(bmp); NativeMethods.DeleteDC(dc); dc = bmp = 0; return false; }
        return true;
    }

    private void FreeBackdrop()
    {
        if (_sharpBgDc != 0 && _sharpBgOld != 0) NativeMethods.SelectObject(_sharpBgDc, _sharpBgOld);
        if (_sharpBgBmp != 0) NativeMethods.DeleteObject(_sharpBgBmp);
        if (_sharpBgDc != 0) NativeMethods.DeleteDC(_sharpBgDc);
        _sharpBgDc = _sharpBgBmp = _sharpBgOld = 0;

        if (_bgDc != 0 && _bgOldBmp != 0) NativeMethods.SelectObject(_bgDc, _bgOldBmp);
        if (_bgBmp != 0) NativeMethods.DeleteObject(_bgBmp);
        if (_bgDc != 0) NativeMethods.DeleteDC(_bgDc);
        _bgDc = _bgBmp = _bgOldBmp = 0;
        _bgW = _bgH = 0;
    }

    private void EnsureBackBuffer(int w, int h)
    {
        if (_bufDc != 0 && _bufW == w && _bufH == h) return;
        FreeBackBuffer();
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            if (AllocDibSurface(sdc, w, h, out _bufDc, out _bufBmp, out _bufOldBmp, out _bufBits))
            {
                _bufW = w;
                _bufH = h;
            }
            if (AllocDibSurface(sdc, w, h, out _blendDc, out _blendBmp, out _blendOldBmp, out _blendBits))
            {
                _blendW = w;
                _blendH = h;
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private void FreeBackBuffer()
    {
        if (_bufDc != 0 && _bufOldBmp != 0) NativeMethods.SelectObject(_bufDc, _bufOldBmp);
        if (_bufBmp != 0) NativeMethods.DeleteObject(_bufBmp);
        if (_bufDc != 0) NativeMethods.DeleteDC(_bufDc);
        _bufDc = _bufBmp = _bufOldBmp = _bufBits = 0;
        _bufW = _bufH = 0;

        if (_blendDc != 0 && _blendOldBmp != 0) NativeMethods.SelectObject(_blendDc, _blendOldBmp);
        if (_blendBmp != 0) NativeMethods.DeleteObject(_blendBmp);
        if (_blendDc != 0) NativeMethods.DeleteDC(_blendDc);
        _blendDc = _blendBmp = _blendOldBmp = _blendBits = 0;
        _blendW = _blendH = 0;
    }

    // --- UI 描画 ---

    private void Redraw()
    {
        if (!_visible || _hwnd == 0 || _layout is null || _state is null) return;
        if (_spaceSlide is not null)
        {
            // 横スライド中は描き直さない（ホバーなどは止まってから反映する）
            _redrawAfterSlide = true;
            return;
        }
        RenderUiBuffer();
        PresentBufferWithCrossfade();
    }

    /// <summary>GDI+ の描画先と、影を直接重ねるための画素。</summary>
    private readonly record struct Canvas(nint Graphics, nint Bits, int Width, int Height)
    {
        public void Shadow(LayoutRect box, float radius, ReadOnlySpan<ShadowLayer> layers, float scale)
        {
            NativeMethods.GdipFlush(Graphics, NativeMethods.FlushIntentionSync);
            SoftShadow.Paint(Bits, Width, Height, box, radius, layers, scale);
        }
    }

    private const float SpacePreviewRadiusDip = 5.6f;

    private void DrawSpaceCard(
        Canvas canvas, nint family, SpaceCardLayout sp, LayoutRect r, LayoutRect spPrevR, LayoutRect? closeR,
        ThemeSpec theme, float s, bool winDragActive, bool isSameMonWinDrag)
    {
        var g = canvas.Graphics;
        var isDropTarget = _externalDrop.Kind == "space" && _externalDrop.SpaceId == sp.SpaceId;
        var canAcceptWinDrop = winDragActive && (!isSameMonWinDrag || !sp.IsActive);
        var isCardHover = !_draggingWindow && !_draggingSpace &&
                          ((_hover.Kind == "space" && _hover.Value == sp.SpaceId) ||
                           (_hover.Kind == "close_space" && _hover.Value == sp.SpaceId));
        var rad = SpacePreviewRadiusDip * s;

        canvas.Shadow(spPrevR, rad, SoftShadow.Preview, s);
        DrawSpaceCardPreview(g, sp, spPrevR, s, theme);
        // 行き先は小窓ごとテーマ色に染めて、輪郭だけの「今いるスペース」と見分ける
        if (isDropTarget) GdiPlusHelper.DrawRoundedBox(g, spPrevR, rad, theme.AccentSoftArgb);

        if (isDropTarget || sp.IsActive)
        {
            GdiPlusHelper.DrawRing(g, spPrevR, rad, 2f * s, 2.4f * s, theme.AccentArgb);
        }
        else if (isCardHover || canAcceptWinDrop)
        {
            GdiPlusHelper.DrawRing(g, spPrevR, rad, 2f * s, 1.6f * s, isCardHover ? 0x80FFFFFFu : 0x40FFFFFFu);
        }

        GdiPlusHelper.DrawFloatingText(g, family, $"スペース {sp.Index + 1}",
            new LayoutRect(r.X, spPrevR.Bottom + (int)Math.Round(5 * s), r.Width, Math.Max(14, r.Bottom - spPrevR.Bottom - (int)Math.Round(5 * s))),
            12.8f * s, sp.IsActive || isDropTarget ? theme.TextPrimaryArgb : ThemeCatalog.OverviewLabelArgb);

        // 削除ボタン（ホバー中のカードだけに出す）
        if (closeR is { } closeBox && _visibleCloseSpaceId == sp.SpaceId && !winDragActive && !_draggingSpace)
        {
            var closeHov = _hover.Kind == "close_space" && _hover.Value == sp.SpaceId;
            GdiPlusHelper.DrawRoundedBox(g, closeBox, closeBox.Width * 0.5f, closeHov ? theme.DangerFillArgb : 0xD91B1F26u);
            GdiPlusHelper.DrawCross(g, closeBox.X + closeBox.Width / 2f, closeBox.Y + closeBox.Height / 2f, closeBox.Width * 0.2f, theme.TextPrimaryArgb, 1.4f * s);
        }
    }

    /// <summary>新しいカードは別バッファに等倍で描き、縮小・半透明のまま GdiAlphaBlend で重ねる。</summary>
    private void DrawAppearingSpaceCard(
        nint g, nint family, SpaceCardLayout sp, double t, ThemeSpec theme, float s, bool winDragActive, bool isSameMonWinDrag)
    {
        var alpha = _appear!.NewCardAlpha(t);
        if (alpha == 0 || sp.Rect.Width <= 0 || sp.Rect.Height <= 0) return;
        var dest = _appear.NewCardRect(t);
        var pad = SoftShadow.Extent(SoftShadow.Preview, s);
        var srcW = sp.Rect.Width + pad * 2;
        var srcH = sp.Rect.Height + pad * 2;

        var memDc = NativeMethods.CreateCompatibleDC(_bufDc);
        if (memDc == 0) return;
        nint dib = 0, oldBmp = 0;
        try
        {
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = srcW;
            bmi.bmiHeader.biHeight = -srcH;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
            dib = NativeMethods.CreateDIBSection(memDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, 0, 0);
            if (dib == 0 || bits == 0) return;
            oldBmp = NativeMethods.SelectObject(memDc, dib);

            if (NativeMethods.GdipCreateBitmapFromScan0(srcW, srcH, srcW * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, bits, out var cardBmp) != 0 || cardBmp == 0) return;
            nint cg = 0;
            try
            {
                if (NativeMethods.GdipGetImageGraphicsContext(cardBmp, out cg) != 0 || cg == 0) return;
                NativeMethods.GdipSetSmoothingMode(cg, 4);
                NativeMethods.GdipSetPixelOffsetMode(cg, 4);
                NativeMethods.GdipSetTextRenderingHint(cg, GdiPlusHelper.TextOnTransparent);
                NativeMethods.GdipGraphicsClear(cg, 0x00000000);
                var dx = pad - sp.Rect.X;
                var dy = pad - sp.Rect.Y;
                var r = new LayoutRect(pad, pad, sp.Rect.Width, sp.Rect.Height);
                var prev = new LayoutRect(sp.PreviewRect.X + dx, sp.PreviewRect.Y + dy, sp.PreviewRect.Width, sp.PreviewRect.Height);
                DrawSpaceCard(new Canvas(cg, bits, srcW, srcH), family, sp, r, prev, null, theme, s, winDragActive, isSameMonWinDrag);
            }
            finally
            {
                if (cg != 0) NativeMethods.GdipDeleteGraphics(cg);
                NativeMethods.GdipDisposeImage(cardBmp);
            }

            NativeMethods.GdipFlush(g, NativeMethods.FlushIntentionSync);
            var scale = dest.Width / (double)sp.Rect.Width;
            var destPad = (int)Math.Round(pad * scale);
            var blend = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, alpha, NativeMethods.AC_SRC_ALPHA);
            NativeMethods.GdiAlphaBlend(
                _bufDc, dest.X - destPad, dest.Y - destPad, dest.Width + destPad * 2, dest.Height + destPad * 2,
                memDc, 0, 0, srcW, srcH, blend);
        }
        finally
        {
            if (oldBmp != 0) NativeMethods.SelectObject(memDc, oldBmp);
            if (dib != 0) NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(memDc);
        }
    }

    private void RenderUiBuffer()
    {
        if (_layout is null || _state is null) return;
        var w = _state.Monitor.WorkArea.Width;
        var h = _state.Monitor.WorkArea.Height;
        if (w <= 0 || h <= 0) return;

        EnsureBackBuffer(w, h);
        if (_bufDc == 0) return;

        if (_bgDc != 0 && _bgW == w && _bgH == h)
        {
            NativeMethods.BitBlt(_bufDc, 0, 0, w, h, _bgDc, 0, 0, NativeMethods.SRCCOPY);
        }

        if (NativeMethods.GdipCreateFromHDC(_bufDc, out var g) != 0 || g == 0) return;
        nint family = 0;
        try
        {
            NativeMethods.GdipSetSmoothingMode(g, 4);
            // 整数の座標を画素の境目に合わせる（既定では半画素ずれ、面の縁がにじんで画面の端に塗り残しが出る）
            NativeMethods.GdipSetPixelOffsetMode(g, 4);
            NativeMethods.GdipSetTextRenderingHint(g, GdiPlusHelper.TextOnOpaque);

            var theme = ThemeCatalog.Get(_themeId);
            var s = (float)_layout.DpiScale;
            var canvas = new Canvas(g, _bufBits, _bufW, _bufH);
            family = GdiPlusHelper.CreateUiFontFamily();

            // 1. ぼかした壁紙の上に薄い暗幕と、もう一段だけ暗いスペースの帯
            GdiPlusHelper.DrawRoundedBox(g, 0, 0, w, h, 0, _veilArgb);
            var bar = _layout.TopBarRect;
            GdiPlusHelper.DrawRoundedBox(g, bar.X, bar.Y, bar.Width, bar.Height, 0, theme.OverviewBarBgArgb);
            GdiPlusHelper.DrawRoundedBox(g, 0, bar.Bottom - 1, w, 1, 0, theme.OverviewBarBorderArgb);

            // 2. 閉じるボタンとページ送り
            var close = _layout.CloseOverlayRect;
            var closeHovered = _hover.Kind == "close_overlay" && !IsInteracting;
            if (closeHovered) GdiPlusHelper.DrawRoundedBox(g, close, close.Width / 2f, 0x26FFFFFFu);
            GdiPlusHelper.DrawCross(g, close.X + close.Width / 2f, close.Y + close.Height / 2f, 5.6f * s,
                closeHovered ? theme.TextPrimaryArgb : 0xD0F3F3F3u, 1.5f * s);

            void DrawPageButton(LayoutRect r, int hidden, int direction)
            {
                var hovered = _hover.Kind == (direction < 0 ? "prev_page" : "next_page") && !IsInteracting;
                GdiPlusHelper.DrawRoundedBox(g, r, r.Height / 2f, hovered ? 0x30FFFFFFu : 0x14FFFFFFu);
                var arrowW = r.Width / 3;
                var arrowX = direction < 0 ? r.X + arrowW * 0.75f : r.Right - arrowW * 0.75f;
                GdiPlusHelper.DrawChevron(g, arrowX, r.Y + r.Height / 2f, 4f * s, direction, theme.TextPrimaryArgb, s);
                GdiPlusHelper.DrawText(g, family, hidden.ToString(), new LayoutRect(direction < 0 ? r.X + arrowW : r.X, r.Y, r.Width - arrowW, r.Height),
                    12.8f * s, theme.TextPrimaryArgb, align: 1);
            }
            if (_layout.PrevPageRect is { } prevR) DrawPageButton(prevR, _layout.HiddenLeftCount, -1);
            if (_layout.NextPageRect is { } nextR) DrawPageButton(nextR, _layout.HiddenRightCount, +1);

            var winDragActive = _owner.IsAnyWindowDragging;

            // 離したときに入る場所。ウィンドウの行き先が既存スペースや「+」の間は、隙間だけ残して隠す
            var pocketRect = winDragActive && _externalDrop.Kind != "insert_space" ? null : _spacePocketRect;
            var pocketIsNarrow = pocketRect is { } pr && _layout.SpaceCards.Count > 0 && pr.Width < _layout.SpaceCards[0].Rect.Width / 2;
            if (pocketRect is { } pocket && !pocketIsNarrow)
            {
                var like = _layout.SpaceCards.Count > 0 ? _layout.SpaceCards[0].PreviewRect : pocket;
                var slotW = Math.Min(like.Width, pocket.Width);
                var slot = new LayoutRect(pocket.CenterX - slotW / 2, like.Y, slotW, like.Height);
                GdiPlusHelper.DrawRoundedBox(g, slot, SpacePreviewRadiusDip * s, 0x24FFFFFFu);
                GdiPlusHelper.DrawRing(g, slot, SpacePreviewRadiusDip * s, 0, 1.6f * s, theme.AccentArgb);
            }

            // 3. スペースカード列
            var dragSrcMonitorId = _owner.ActiveWindowDragMonitorId;
            var isSameMonWinDrag = winDragActive && string.Equals(dragSrcMonitorId, _state.Monitor.Id, StringComparison.Ordinal);

            var appearT = AppearProgress();
            SpaceCardLayout? appearing = null;
            foreach (var sp in _layout.SpaceCards)
            {
                if ((_draggingSpace && sp.SpaceId == _downSpaceId) || (_returningSpaceId != 0 && sp.SpaceId == _returningSpaceId))
                {
                    continue; // 掴み中または戻り途中のカードはバー内で非表示
                }
                if (_appear is not null && sp.SpaceId == _appear.NewSpaceId)
                {
                    appearing = sp;
                    continue;
                }

                var slideDx = (int)Math.Round(_slideCurrent.GetValueOrDefault(sp.SpaceId, 0.0));
                var cardBase = _appear?.CardRect(sp, appearT) ?? sp.Rect;
                var prevBase = _appear?.PreviewRect(sp, appearT) ?? sp.PreviewRect;
                var r = new LayoutRect(cardBase.X + slideDx, cardBase.Y, cardBase.Width, cardBase.Height);
                var spPrevR = new LayoutRect(prevBase.X + slideDx, prevBase.Y, prevBase.Width, prevBase.Height);
                var closeDx = slideDx + (cardBase.Right - sp.Rect.Right);
                var closeR = sp.CloseRect is { } cr ? new LayoutRect(cr.X + closeDx, cr.Y, cr.Width, cr.Height) : (LayoutRect?)null;
                DrawSpaceCard(canvas, family, sp, r, spPrevR, closeR, theme, s, winDragActive, isSameMonWinDrag);
            }
            if (appearing is not null)
            {
                DrawAppearingSpaceCard(g, family, appearing, appearT, theme, s, winDragActive, isSameMonWinDrag);
            }

            // カードがよけきれず隙間が狭いときは、カードに隠れないよう上から細い印を描く
            if (pocketRect is { } mark && pocketIsNarrow)
            {
                var markW = Math.Max(4, (int)Math.Round(5 * s));
                GdiPlusHelper.DrawRoundedBox(g, new LayoutRect(mark.CenterX - markW / 2, mark.Y, markW, mark.Height), markW / 2f,
                    theme.AccentArgb);
            }

            // 「+」追加ボタン（小窓と中心をそろえた円。押せる範囲はカードと同じ高さ）
            if ((_appear is not null ? _appear.AddSpaceRect(appearT) : _layout.AddSpaceRect) is { } addBase)
            {
                var addDx = (int)Math.Round(_addSlideCurrent);
                var addR = new LayoutRect(addBase.X + addDx, addBase.Y, addBase.Width, addBase.Height);
                var addDrop = _externalDrop.Kind == "add_space";
                var addHover = !IsInteracting && _hover.Kind == "add_space";
                var preview = _layout.SpaceCards.Count > 0 ? _layout.SpaceCards[0].PreviewRect : addR;
                var size = Math.Min(addR.Width, (int)Math.Round(45 * s));
                var circle = new LayoutRect(addR.CenterX - size / 2, preview.CenterY - size / 2, size, size);
                GdiPlusHelper.DrawRoundedBox(g, circle, size / 2f, addDrop ? theme.AccentArgb : addHover ? 0x38FFFFFFu : 0x1CFFFFFFu);
                if (winDragActive && !addDrop) GdiPlusHelper.DrawRing(g, circle, size / 2f, 0, 1.6f * s, 0x40FFFFFFu);
                GdiPlusHelper.DrawPlus(g, circle.X + size / 2f, circle.Y + size / 2f, 8.5f * s, addDrop ? theme.AccentFgArgb : theme.TextPrimaryArgb, 1.5f * s);
                if (winDragActive)
                {
                    GdiPlusHelper.DrawFloatingText(g, family, "新規",
                        new LayoutRect(addR.X, preview.Bottom + (int)Math.Round(5 * s), addR.Width, Math.Max(14, addR.Bottom - preview.Bottom - (int)Math.Round(5 * s))),
                        12.8f * s, theme.TextPrimaryArgb);
                }
            }

            // 4. 警告バナー
            if (_layout.WarningRect is { } warnR && !string.IsNullOrWhiteSpace(_state.WarningMessage))
            {
                GdiPlusHelper.DrawRoundedBox(g, warnR, 8f * s, 0xE63B2A14u);
                GdiPlusHelper.DrawText(g, family, _state.WarningMessage!, warnR, 13f * s, 0xFFFDE68Au, align: 1);
            }

            // 5. ステージ受け入れ枠強調（別モニターへのステージドロップ中）
            if (_externalDrop.IsStageDrop)
            {
                var st = _layout.StageRect;
                var veil = (theme.AccentArgb & 0x00FFFFFFu) | 0x16000000u;
                GdiPlusHelper.DrawRoundedBox(g, st, 12f * s, veil, theme.AccentSoftArgb, Math.Max(1.8f, 2.0f * s));
            }

            // 6. ウィンドウ。影は後から描く窓の題名に掛からないよう、先にまとめて敷く
            if (_layout.WindowCards.Count == 0)
            {
                GdiPlusHelper.DrawFloatingText(g, family, "ウィンドウはありません", _layout.StageRect, 16f * s, ThemeCatalog.OverviewLabelArgb);
            }
            foreach (var card in _layout.WindowCards)
            {
                if (_draggingWindow && card.Hwnd == _downHwnd) continue;
                canvas.Shadow(ShownWindowRect(card), WindowCornerRadiusDip * s, SoftShadow.Window, s);
            }
            foreach (var card in _layout.WindowCards)
            {
                DrawWindowCard(g, family, card, s, theme);
            }

            if (_layout.OverflowBannerRect is { } ovR && _layout.OverflowCount > 0)
            {
                GdiPlusHelper.DrawFloatingText(g, family, $"ほか {_layout.OverflowCount} 件のウィンドウ", ovR, 13f * s, ThemeCatalog.OverviewLabelArgb);
            }

            // 7. ドラッグ中だけ、離すとどうなるかを下に出す
            if (DropHint() is { } hint)
            {
                var hr = _layout.HintRect;
                var hintH = Math.Min(hr.Height, (int)Math.Round(30 * s));
                var hintW = Math.Min(hr.Width, GdiPlusHelper.MeasureText(g, family, hint, 13f * s) + (int)Math.Round(24 * s));
                var pill = new LayoutRect(hr.CenterX - hintW / 2, hr.Y, hintW, hintH);
                GdiPlusHelper.DrawRoundedBox(g, pill, pill.Height / 2f, ThemeCatalog.OverviewPanelArgb);
                GdiPlusHelper.DrawText(g, family, hint, pill, 13f * s, theme.TextPrimaryArgb, align: 1);
            }
        }
        finally
        {
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
            NativeMethods.GdipDeleteGraphics(g);
        }
    }

    private const float WindowCornerRadiusDip = 6f;

    /// <summary>ウィンドウの絵が実際に見える範囲。</summary>
    private LayoutRect ShownWindowRect(WindowCardLayout card) =>
        !card.IsMinimized && _thumbs.ContainsKey(card.Hwnd) ? FitForThumbnail(card.Hwnd, card.ThumbRect) : card.ThumbRect;

    private void DrawSpaceCardWallpaperBase(nint g, LayoutRect prevR, float rad)
    {
        var wp = _state is not null ? _owner.Wallpapers.GetMiniPreview(_state.Monitor.Id) : null;
        if (wp is { } dib && GdiPlusHelper.DrawRoundedDibCover(g, prevR, dib.Bits, dib.Width, dib.Height, rad))
        {
            return;
        }
        GdiPlusHelper.DrawRoundedBox(g, prevR, rad, 0xFF1A1E24u);
    }

    private void DrawSpaceCardPreview(nint g, SpaceCardLayout sp, LayoutRect prevR, float s, ThemeSpec theme)
    {
        var rad = SpacePreviewRadiusDip * s;
        if (sp.WindowCount == 0)
        {
            // 空スペースは残像防止のため常にモニター壁紙（取得不能時は空デスクトップ面）
            DrawSpaceCardWallpaperBase(g, prevR, rad);
            return;
        }

        // ミニ DWM サムネイル表示中なら壁紙ベース面のみ描く（DWM が上に合成される）
        if (_miniThumbSpaces.Contains(sp.SpaceId))
        {
            DrawSpaceCardWallpaperBase(g, prevR, rad);
            return;
        }

        // ① 鮮度一致デスクトップキャッシュ
        var wa = _state!.Monitor.WorkArea;
        var fresh = _cache.GetFreshThumbnail(sp.SpaceId, _state.Monitor.Id, wa, sp.WindowHandles ?? []);
        if (fresh is { } f)
        {
            if (GdiPlusHelper.DrawRoundedDibThumbnail(g, prevR, f.Bits, f.Width, f.Height, rad)) return;
        }

        // ② 個別ウィンドウキャッシュの実配置投影（最大 6 窓・前面ウィンドウを最前面へ）
        // 実サムネイルが 1 件も無い場合は ③ の旧デスクトップキャッシュを優先し、どちらも無ければ壁紙＋シルエット矩形を描く
        if (sp.WindowRects is { Count: > 0 })
        {
            var projectedRects = sp.WindowRects.Take(MaxMiniThumbs).Reverse().ToList();
            var hasAnyWindowThumb = projectedRects.Any(item => _cache.GetWindowThumbnail(item.Hwnd) is not null);
            if (hasAnyWindowThumb)
            {
                DrawSpaceCardWallpaperBase(g, prevR, rad);
                foreach (var (wHwnd, wRect) in projectedRects)
                {
                    var wt = _cache.GetWindowThumbnail(wHwnd);
                    var dst = OverviewLayoutCalculator.ProjectWindowToSpacePreview(wRect, wa, prevR);
                    if (wt is { } wtb && GdiPlusHelper.DrawRoundedDibThumbnail(g, dst, wtb.Bits, wtb.Width, wtb.Height, 2f))
                    {
                        continue;
                    }
                    GdiPlusHelper.DrawRoundedBox(g, dst, 2f, 0xCC3A404Cu, 0x44FFFFFFu, 1f);
                }
                return;
            }
        }

        // ③ 旧デスクトップキャッシュ
        var stale = _cache.GetThumbnail(sp.SpaceId);
        if (stale is { } st)
        {
            if (GdiPlusHelper.DrawRoundedDibThumbnail(g, prevR, st.Bits, st.Width, st.Height, rad)) return;
        }

        // ④ 壁紙下地 + 実配置シルエット（または抽象ミニ矩形フォールバック）
        DrawSpaceCardWallpaperBase(g, prevR, rad);
        if (sp.WindowRects is { Count: > 0 })
        {
            foreach (var (_, wRect) in sp.WindowRects.Take(MaxMiniThumbs).Reverse())
            {
                var dst = OverviewLayoutCalculator.ProjectWindowToSpacePreview(wRect, wa, prevR);
                GdiPlusHelper.DrawRoundedBox(g, dst, 2f, 0xCC3A404Cu, 0x44FFFFFFu, 1f);
            }
            return;
        }
        var miniW = Math.Max(12, prevR.Width / 2);
        var miniH = Math.Max(8, prevR.Height / 2);
        GdiPlusHelper.DrawRoundedBox(g, prevR.X + (prevR.Width - miniW) / 2, prevR.Y + (prevR.Height - miniH) / 2, miniW, miniH, 2.5f, 0x883A4252u, 0x44FFFFFFu, 1f);
    }

    private void DrawWindowCard(nint g, nint family, WindowCardLayout card, float s, ThemeSpec theme)
    {
        var isDraggedSelf = _draggingWindow && card.Hwnd == _downHwnd;
        var isHovered = !_draggingWindow && !_draggingSpace &&
                        _hover.Kind is "window" or "move_left" or "move_right" && _hover.Value == card.Hwnd;
        var shown = ShownWindowRect(card);
        var rad = WindowCornerRadiusDip * s;
        var icon = _owner.Icons.Get(card.Hwnd);

        if (card.IsMinimized || !_thumbs.ContainsKey(card.Hwnd))
        {
            DrawWindowPlaceholder(g, family, card, shown, rad, icon, s);
        }
        if (isHovered)
        {
            GdiPlusHelper.DrawRing(g, shown, rad, 1.6f * s, 2.4f * s, theme.AccentArgb);
        }
        DrawWindowTitle(g, family, card, icon, isDraggedSelf ? 0x70E3E6EAu : theme.TextPrimaryArgb, isHovered, s);

        // 隣のスペースへ移すボタン（ホバー中だけ）
        if (!isHovered) return;
        void DrawMoveButton(LayoutRect r, string kind, int direction, int number)
        {
            var hot = _hover.Kind == kind;
            var ink = hot ? theme.AccentFgArgb : theme.TextPrimaryArgb;
            GdiPlusHelper.DrawRoundedBox(g, r, r.Height / 2f, hot ? theme.AccentArgb : 0x38FFFFFFu);
            var withNumber = r.Width >= (int)Math.Round(36 * s);
            var arrowX = withNumber ? r.X + r.Width / 2f + direction * 9f * s : r.X + r.Width / 2f;
            GdiPlusHelper.DrawArrow(g, arrowX, r.Y + r.Height / 2f, 4.4f * s, direction, ink, 0.8f * s);
            if (!withNumber) return;
            var numberW = (int)Math.Round(20 * s);
            GdiPlusHelper.DrawText(g, family, number.ToString(),
                new LayoutRect((int)Math.Round(r.X + r.Width / 2f - direction * 8f * s) - numberW / 2, r.Y, numberW, r.Height), 12f * s, ink, align: 1);
        }
        if (card.MoveLeftRect is { } ml) DrawMoveButton(ml, "move_left", -1, card.MoveLeftSpaceNumber);
        if (card.MoveRightRect is { } mr) DrawMoveButton(mr, "move_right", +1, card.MoveRightSpaceNumber);
    }

    /// <summary>窓の下に、アプリのアイコンと題名を中央ぞろえで置く。ホバーでボタンが出て重なるときだけ、空いている側へ寄せる。</summary>
    private static void DrawWindowTitle(
        nint g, nint family, WindowCardLayout card, (nint Bits, int Size)? icon, uint argb, bool avoidButtons, float s)
    {
        var title = !string.IsNullOrWhiteSpace(card.Title) ? card.Title
            : !string.IsNullOrWhiteSpace(card.ProcessName) ? card.ProcessName : "(無題)";
        var font = Math.Min(13.6f * s, Math.Max(9f, card.TitleRect.Height * 0.6f));
        var iconSize = icon is null ? 0 : (int)Math.Round(font * 1.1f);
        var gap = icon is null ? 0 : (int)Math.Round(font * 0.3f);
        var needed = iconSize + gap + GdiPlusHelper.MeasureText(g, family, title, font);

        var row = card.TitleRect with { Width = card.CaptionRect.Width };
        var width = Math.Min(needed, row.Width);
        var x = row.X + (row.Width - width) / 2;
        if (avoidButtons && x + width > card.TitleRect.Right)
        {
            row = card.TitleRect;
            width = Math.Min(needed, row.Width);
            x = row.X + (row.Width - width) / 2;
        }
        if (width < iconSize + gap + 8) return;
        if (icon is { } ic) DrawIcon(g, ic, new LayoutRect(x, row.CenterY - iconSize / 2, iconSize, iconSize));
        GdiPlusHelper.DrawFloatingText(g, family, title, new LayoutRect(x + iconSize + gap, row.Y, width - iconSize - gap, row.Height), font, argb, align: 0);
    }

    /// <summary>最小化中やライブ表示できない窓の代わりの面。</summary>
    private void DrawWindowPlaceholder(
        nint g, nint family, WindowCardLayout card, LayoutRect r, float rad, (nint Bits, int Size)? icon, float s)
    {
        if (!card.IsMinimized && _cache.GetWindowThumbnail(card.Hwnd) is { } cached &&
            GdiPlusHelper.DrawRoundedDibThumbnail(g, r, cached.Bits, cached.Width, cached.Height, rad))
        {
            return;
        }
        GdiPlusHelper.DrawRoundedBox(g, r, rad, ThemeCatalog.OverviewPanelArgb);
        var note = card.IsMinimized ? "最小化中" : "プレビューなし";
        var noteH = (int)Math.Round(20 * s);
        var iconSize = icon is null ? 0 : (int)Math.Round(32 * s);
        var gap = icon is null ? 0 : (int)Math.Round(6 * s);
        if (r.Height < iconSize + gap + noteH + 8) (iconSize, gap) = (0, 0);
        var y = r.Y + (r.Height - iconSize - gap - noteH) / 2;
        if (icon is { } ic && iconSize > 0) DrawIcon(g, ic, new LayoutRect(r.CenterX - iconSize / 2, y, iconSize, iconSize));
        GdiPlusHelper.DrawText(g, family, note, new LayoutRect(r.X + 4, y + iconSize + gap, r.Width - 8, noteH), 12f * s, ThemeCatalog.OverviewLabelArgb, align: 1);
    }

    private static void DrawIcon(nint g, (nint Bits, int Size) icon, LayoutRect at)
    {
        if (NativeMethods.GdipCreateBitmapFromScan0(icon.Size, icon.Size, icon.Size * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, icon.Bits, out var img) != 0 || img == 0) return;
        try
        {
            NativeMethods.GdipSetInterpolationMode(g, NativeMethods.INTERPOLATION_HIGH_QUALITY_BICUBIC);
            NativeMethods.GdipDrawImageRectI(g, img, at.X, at.Y, at.Width, at.Height);
        }
        finally
        {
            NativeMethods.GdipDisposeImage(img);
        }
    }

    /// <summary>ドラッグ中のウィンドウを今ここで離すとどうなるか。行き先が決まっていなければ何も出さない。</summary>
    private string? DropHint()
    {
        if (_externalDrop.IsStageDrop)
        {
            return $"ここで離すと、このモニターのスペース {(_state?.Spaces.FirstOrDefault(sp => sp.IsActive)?.Index ?? 0) + 1} へ移動";
        }
        return _externalDrop.Kind switch
        {
            "insert_space" => $"ここで離すと、新しいスペース {_externalDrop.SpaceIndex + 1} を作って移動",
            "space" => $"ここで離すと、スペース {_externalDrop.SpaceIndex + 1} へ移動",
            _ => null,
        };
    }

    private void PresentBufferWithCrossfade()
    {
        if (_hwnd == 0 || _bufDc == 0) return;
        var hdc = NativeMethods.GetDC(_hwnd);
        if (hdc == 0) return;
        try
        {
            if (_animating && _crossfadeEnabled && _sharpBgDc != 0 && _blendDc != 0 && _animAlpha < 0.999)
            {
                NativeMethods.BitBlt(_blendDc, 0, 0, _bufW, _bufH, _sharpBgDc, 0, 0, NativeMethods.SRCCOPY);
                var alphaByte = (byte)Math.Clamp((int)Math.Round(_animAlpha * 255.0), 0, 255);
                if (alphaByte > 0)
                {
                    var bf = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, alphaByte, 0);
                    NativeMethods.GdiAlphaBlend(_blendDc, 0, 0, _bufW, _bufH, _bufDc, 0, 0, _bufW, _bufH, bf);
                }
                NativeMethods.BitBlt(hdc, 0, 0, _bufW, _bufH, _blendDc, 0, 0, NativeMethods.SRCCOPY);
            }
            else
            {
                NativeMethods.BitBlt(hdc, 0, 0, _bufW, _bufH, _bufDc, 0, 0, NativeMethods.SRCCOPY);
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(_hwnd, hdc);
        }
    }

    // --- 入力処理 ---

    /// <summary>
    /// ドラッグ状態を初期化しキャプチャを手放す。自分で手放したキャプチャを WM_CAPTURECHANGED で
    /// キャンセルと誤認しないよう、先にポインター押下を下ろしてから ReleaseCapture する。
    /// </summary>
    /// <returns>ドラッグ中だったか（呼び出し側で中止として扱うかの判断材料）。</returns>
    private bool ResetDragState()
    {
        var hadCapture = _pointerDown;
        var wasDragging = _pointerDown && (_draggingWindow || _draggingSpace);
        _pointerDown = false;
        _draggingWindow = false;
        _draggingSpace = false;
        _downHwnd = 0;
        _downSpaceId = 0;
        _downSpaceIndex = -1;
        _reorderTargetIndex = -1;
        _draggedToOtherMonitor = false;
        _downHit = new HitTarget("background", 0);
        if (hadCapture)
        {
            try { NativeMethods.ReleaseCapture(); } catch { }
        }
        return wasDragging;
    }

    internal void AbortDrag() => ResetDragState();

    private int DragThresholdPx => Math.Max(6, (int)Math.Round(6 * (_layout?.DpiScale ?? 1.0)));

    private void OnKeyDown(int vk)
    {
        if (!_visible || _state is null) return;
        if (_animating && _animClosing)
        {
            if (vk == NativeMethods.VK_ESCAPE) _owner.CancelCloseAnimation();
            return;
        }
        if (_animating && !_animClosing)
        {
            _owner.SnapOpenAnimation();
        }
        if (vk == NativeMethods.VK_ESCAPE || vk == NativeMethods.VK_RETURN)
        {
            FinishSpaceSlide(present: true);
            _owner.Callbacks.OnRequestClose?.Invoke();
        }
        else if (vk == NativeMethods.VK_LEFT)
        {
            _owner.Callbacks.OnNavigateSpace?.Invoke(_state.Monitor.Id, -1);
        }
        else if (vk == NativeMethods.VK_RIGHT)
        {
            _owner.Callbacks.OnNavigateSpace?.Invoke(_state.Monitor.Id, +1);
        }
    }

    private void OnLButtonDown(int lx, int ly)
    {
        if (!_visible || _layout is null || _state is null) return;
        if (_animating && _animClosing) return;
        FinishSpaceSlide(present: true);
        if (_animating && !_animClosing)
        {
            _owner.SnapOpenAnimation();
        }

        // ホバー更新後の可視 × のみ close_space として受理
        var hit = OverviewLayoutCalculator.HitTest(_layout, lx, ly, _visibleCloseSpaceId);
        _pointerDown = true;
        _draggingWindow = false;
        _draggingSpace = false;
        _downX = lx;
        _downY = ly;
        _downHit = hit;
        _hover = hit;
        _downHwnd = hit.Kind == "window" ? hit.Value : 0;
        _downSpaceId = hit.Kind == "space" ? (int)hit.Value : 0;
        _downSpaceIndex = hit.Kind == "space"
            ? (_layout.SpaceCards.FirstOrDefault(s => s.SpaceId == (int)hit.Value)?.Index ?? -1)
            : -1;
        NativeMethods.SetCapture(_hwnd);
    }

    private void OnMouseMove(int lx, int ly)
    {
        if (!_visible || _layout is null || _state is null) return;
        if (!_trackingMouse)
        {
            var tme = new NativeMethods.TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                dwFlags = NativeMethods.TME_LEAVE,
                hwndTrack = _hwnd,
            };
            _trackingMouse = NativeMethods.TrackMouseEvent(ref tme);
        }

        var wa = _state.Monitor.WorkArea;
        var sx = wa.Left + lx;
        var sy = wa.Top + ly;

        if (_pointerDown)
        {
            var dist = Math.Sqrt((double)(lx - _downX) * (lx - _downX) + (double)(ly - _downY) * (ly - _downY));

            if (!_draggingWindow && !_draggingSpace && dist >= DragThresholdPx)
            {
                if (_downHit.Kind == "window" && _downHwnd > 0)
                {
                    var card = _layout.WindowCards.FirstOrDefault(c => c.Hwnd == _downHwnd);
                    if (card is not null)
                    {
                        _draggingWindow = true;
                        var winInfo = _state.Windows.FirstOrDefault(w => w.Hwnd == _downHwnd);
                        if (!_sharpBgStale && _sharpBgDc != 0)
                        {
                            _cache.CaptureWindowThumbnail(_downHwnd, winInfo?.ScreenRect, _sharpBgDc, wa);
                        }
                        else if (_excludedFromCapture)
                        {
                            var sdc = NativeMethods.GetDC(0);
                            if (sdc != 0)
                            {
                                try { _cache.CaptureWindowThumbnail(_downHwnd, winInfo?.ScreenRect, sdc, wa, fallbackIsScreenDc: true); }
                                finally { NativeMethods.ReleaseDC(0, sdc); }
                            }
                            else
                            {
                                _cache.CaptureWindowThumbnail(_downHwnd, winInfo?.ScreenRect);
                            }
                        }
                        else
                        {
                            _cache.CaptureWindowThumbnail(_downHwnd, winInfo?.ScreenRect);
                        }
                        PositionThumbnailsAtLayout(opacity: 255, dimmedHwnd: _downHwnd);
                        var grabbed = ShownWindowRect(card);
                        _owner.BeginWindowDrag(
                            _state.Monitor.Id,
                            card.Hwnd,
                            card.Title,
                            grabbed.Width,
                            grabbed.Height,
                            _downX - grabbed.X,
                            _downY - grabbed.Y,
                            sx,
                            sy,
                            _layout.DpiScale);
                        Redraw();
                    }
                }
                else if (_downHit.Kind == "space" && _downSpaceIndex >= 0 &&
                         (_state.Spaces.Count > 1 || _owner.VisibleOverlayCount > 1))
                {
                    var sp = _layout.SpaceCards.FirstOrDefault(c => c.SpaceId == _downSpaceId);
                    if (sp is not null)
                    {
                        _draggingSpace = true;
                        _reorderTargetIndex = _downSpaceIndex;
                        _draggedToOtherMonitor = false;
                        _owner.BeginSpaceDrag(
                            _state.Monitor.Id,
                            sp,
                            _downX - sp.Rect.X,
                            _downY - sp.Rect.Y,
                            sx,
                            sy,
                            _layout.DpiScale);
                        UpdateSpaceSlideTargets();
                    }
                }
            }

            if (_draggingWindow)
            {
                _owner.MoveWindowDrag(sx, sy);
            }
            else if (_draggingSpace)
            {
                var (toOther, targetMonNum, isCancel) = _owner.MoveSpaceDrag(_state.Monitor.Id, sx, sy);
                _draggedToOtherMonitor = toOther;
                if (!toOther)
                {
                    _reorderTargetIndex = OverviewLayoutCalculator.HitTestSpaceReorderTarget(_layout, lx, ly);
                }
                else
                {
                    _reorderTargetIndex = -1;
                }
                UpdateSpaceSlideTargets();
            }
            return;
        }

        // 通常ホバー（押下中は他要素を誤点灯させない）
        var nextHit = OverviewLayoutCalculator.HitTest(_layout, lx, ly, _visibleCloseSpaceId);
        var nextCloseSpaceId = nextHit.Kind is "space" or "close_space" ? (int)nextHit.Value : 0;
        if (nextHit != _hover || nextCloseSpaceId != _visibleCloseSpaceId)
        {
            var closeChanged = nextCloseSpaceId != _visibleCloseSpaceId;
            _hover = nextHit;
            _visibleCloseSpaceId = nextCloseSpaceId;
            if (closeChanged) SyncMiniThumbnails();
            Redraw();
        }
    }

    private void OnLButtonUp(int lx, int ly)
    {
        if (!_pointerDown || _layout is null || _state is null)
        {
            ResetDragState();
            return;
        }

        var wasDraggingWin = _draggingWindow;
        var wasDraggingSpace = _draggingSpace;
        var downHit = _downHit;
        var downHwnd = _downHwnd;
        var downSpaceId = _downSpaceId;
        var downSpaceIdx = _downSpaceIndex;
        var wa = _state.Monitor.WorkArea;
        var sx = wa.Left + lx;
        var sy = wa.Top + ly;

        ResetDragState();

        if (wasDraggingWin)
        {
            var moved = _owner.EndWindowDrag(sx, sy, downHwnd);
            if (!moved && _visible)
            {
                PositionThumbnailsAtLayout(opacity: 255);
                Redraw();
            }
            return;
        }

        if (wasDraggingSpace)
        {
            var actionTaken = _owner.EndSpaceDrag(_state.Monitor.Id, downSpaceId, downSpaceIdx, sx, sy);
            if (!actionTaken && _visible)
            {
                // キャンセル: 周囲カードが元の位置へ戻る間、掴んでいたカードの元スロットを空けて重なりを防ぐ
                _returningSpaceId = downSpaceId;
                _reorderTargetIndex = -1;
                _draggedToOtherMonitor = false;
                UpdateSpaceSlideTargets();
            }
            return;
        }

        // クリック確定
        var hit = OverviewLayoutCalculator.HitTest(_layout, lx, ly, _visibleCloseSpaceId);
        if (hit != downHit) return;

        switch (hit.Kind)
        {
            case "close_overlay":
            case "background":
                _owner.Callbacks.OnRequestClose?.Invoke();
                break;
            case "prev_page":
                if (_layout.FirstVisibleSpaceIndex > 0)
                {
                    var prevSp = _state.Spaces[_layout.FirstVisibleSpaceIndex - 1];
                    _owner.Callbacks.OnSelectSpace?.Invoke(_state.Monitor.Id, prevSp.SpaceId);
                }
                break;
            case "next_page":
                {
                    var nextIdx = _layout.FirstVisibleSpaceIndex + _layout.SpaceCards.Count;
                    if (nextIdx < _state.Spaces.Count)
                    {
                        _owner.Callbacks.OnSelectSpace?.Invoke(_state.Monitor.Id, _state.Spaces[nextIdx].SpaceId);
                    }
                }
                break;
            case "add_space":
                _owner.Callbacks.OnAddSpace?.Invoke(_state.Monitor.Id);
                break;
            case "close_space":
                _owner.Callbacks.OnRemoveSpace?.Invoke(_state.Monitor.Id, (int)hit.Value);
                break;
            case "space":
                _owner.Callbacks.OnOpenSpace?.Invoke(_state.Monitor.Id, (int)hit.Value);
                break;
            case "window":
                _owner.Callbacks.OnFocusWindow?.Invoke(hit.Value);
                break;
            case "move_left":
            case "move_right":
                {
                    var activeIdx = _state.Spaces.ToList().FindIndex(s => s.IsActive);
                    var targetIdx = hit.Kind == "move_left" ? activeIdx - 1 : activeIdx + 1;
                    if (targetIdx >= 0 && targetIdx < _state.Spaces.Count)
                    {
                        _owner.Callbacks.OnMoveWindowToSpace?.Invoke(hit.Value, _state.Monitor.Id, _state.Spaces[targetIdx].SpaceId);
                    }
                }
                break;
        }
    }

    private void OnCaptureChanged()
    {
        if (!_pointerDown) return;
        var wasWin = _draggingWindow;
        var wasSpace = _draggingSpace;
        var spId = _downSpaceId;
        ResetDragState();
        if (wasWin)
        {
            _owner.CancelAllDrags();
            if (_visible)
            {
                PositionThumbnailsAtLayout(opacity: 255);
                Redraw();
            }
        }
        else if (wasSpace)
        {
            _owner.CancelAllDrags();
            if (_visible)
            {
                _returningSpaceId = spId;
                _reorderTargetIndex = -1;
                _draggedToOtherMonitor = false;
                UpdateSpaceSlideTargets();
            }
        }
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            return WndProcCore(hwnd, msg, wParam, lParam);
        }
        catch
        {
            return 0;
        }
    }

    private nint WndProcCore(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        FrontCard.StayBehind(msg, lParam);
        if (msg == NativeMethods.WM_ERASEBKGND) return 1;
        if (msg == NativeMethods.WM_PAINT)
        {
            var hdc = NativeMethods.BeginPaint(hwnd, out var ps);
            try
            {
                if (hdc != 0 && _bufDc != 0)
                {
                    if ((_spaceSlide is not null || _expandClose is not null) && _blendDc != 0)
                    {
                        NativeMethods.BitBlt(hdc, 0, 0, _blendW, _blendH, _blendDc, 0, 0, NativeMethods.SRCCOPY);
                    }
                    else if (_animating && _crossfadeEnabled && _blendDc != 0 && _animAlpha < 0.999)
                    {
                        NativeMethods.BitBlt(hdc, 0, 0, _blendW, _blendH, _blendDc, 0, 0, NativeMethods.SRCCOPY);
                    }
                    else
                    {
                        NativeMethods.BitBlt(hdc, 0, 0, _bufW, _bufH, _bufDc, 0, 0, NativeMethods.SRCCOPY);
                    }
                }
            }
            finally
            {
                NativeMethods.EndPaint(hwnd, ref ps);
            }
            return 0;
        }
        if (msg == NativeMethods.WM_SETCURSOR)
        {
            if (((long)lParam & 0xFFFF) == NativeMethods.HTCLIENT)
            {
                var hand = _draggingWindow || _draggingSpace || _hover.Kind != "background";
                NativeMethods.SetCursor(NativeMethods.LoadCursorW(0, new nint(hand ? NativeMethods.IDC_HAND : NativeMethods.IDC_ARROW)));
                return 1;
            }
        }
        if (msg == NativeMethods.WM_KEYDOWN)
        {
            OnKeyDown((int)wParam);
            return 0;
        }
        if (msg == NativeMethods.WM_LBUTTONDOWN)
        {
            OnLButtonDown(NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            return 0;
        }
        if (msg == NativeMethods.WM_MOUSEMOVE)
        {
            OnMouseMove(NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            return 0;
        }
        if (msg == NativeMethods.WM_LBUTTONUP)
        {
            OnLButtonUp(NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            return 0;
        }
        if (msg == NativeMethods.WM_CAPTURECHANGED)
        {
            OnCaptureChanged();
            return 0;
        }
        if (msg == NativeMethods.WM_MOUSELEAVE)
        {
            _trackingMouse = false;
            if (!_pointerDown && (_hover.Kind != "background" || _visibleCloseSpaceId != 0))
            {
                _hover = new HitTarget("background", 0);
                _visibleCloseSpaceId = 0;
                SyncMiniThumbnails();
                Redraw();
            }
            return 0;
        }
        if (msg == NativeMethods.WM_DESTROY)
        {
            _visible = false;
            _hwnd = 0;
            return 0;
        }
        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        HideImmediate();
        FreeBackdrop();
        FreeBackBuffer();
        if (_hwnd != 0) { NativeMethods.DestroyWindow(_hwnd); _hwnd = 0; }
        if (_classRegistered) { _classRegistered = false; NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); }
        if (_gdipStarted) { _gdipStarted = false; NativeMethods.GdiplusShutdown(_gdipToken); }
    }
}

/// <summary>
/// 全モニター同時にスペース一覧（Spaces Overview）を表示・単一同期 VSync 駆動・クロスモニター D&amp;D 連携する統括クラス。
/// </summary>
public sealed class MultiMonitorOverview : IDisposable
{
    private const string TimerAnimFailsafe = "overview_anim_failsafe";
    private const string OpenCloseClockKey = "overview_open_close";

    private readonly ITimerScheduler _scheduler;
    private readonly SpaceSnapshotCache _cache;
    private readonly DesktopWallpaperCache _wallpapers = new();
    private readonly VsyncFrameClock _clock;
    private readonly FloatingDragGhost _ghost;
    private readonly Dictionary<string, Win32MonitorOverviewOverlay> _overlays = new(StringComparer.Ordinal);
    private string _themeId;
    private string? _activeMonitorId;
    private bool _disposed;

    // クロスモニタードラッグ状態
    private bool _windowDragging;
    private string _windowDragSourceMonitorId = "";

    // ウィンドウを上部バーで止めたとき、新しいスペースの候補地を開くまでの待ち
    private const string TimerWindowDwell = "overview_window_dwell";
    private const int WindowDwellMs = 300;
    private const int WindowDwellSlopDip = 10;
    private bool _dwelling;
    private int _dwellX, _dwellY;
    private int _dragX, _dragY;

    // 全モニターの開閉を画面更新に合わせて同じフレームで進める
    private bool _animActive;
    private bool _animClosing;
    private long _animStartTicks;
    private int _animDurationMs;
    private Action? _pendingBeforeHide;

    public OverviewCallbacks Callbacks { get; } = new();
    public Action? OnAllHidden { get; set; }
    public bool IsVisible => _overlays.Values.Any(o => o.IsVisible);
    public bool IsInteracting => _overlays.Values.Any(o => o.IsInteracting);
    public bool IsAnimating => _animActive || _clock.IsDeferringWork;
    internal int VisibleOverlayCount => _overlays.Values.Count(o => o.IsVisible);
    internal bool IsAnyWindowDragging => _windowDragging;
    internal string ActiveWindowDragMonitorId => _windowDragSourceMonitorId;

    public MultiMonitorOverview(ITimerScheduler scheduler, SpaceSnapshotCache cache, string themeId = ThemeCatalog.DefaultThemeId)
    {
        _scheduler = scheduler;
        _cache = cache;
        _themeId = ThemeCatalog.Normalize(themeId);
        _clock = new VsyncFrameClock(scheduler);
        _ghost = new FloatingDragGhost(scheduler, cache, _wallpapers, _themeId, _clock);
    }

    internal VsyncFrameClock Clock => _clock;
    internal DesktopWallpaperCache Wallpapers => _wallpapers;
    internal AppIconCache Icons { get; } = new();

    public bool TryGetFreshBackdropForWindow(long hwnd, out nint sharpBgDc, out PixelRect workArea)
    {
        foreach (var ov in _overlays.Values)
        {
            if (ov.TryGetFreshBackdropForWindow(hwnd, out sharpBgDc, out workArea)) return true;
        }
        sharpBgDc = 0;
        workArea = default;
        return false;
    }

    public bool CanCaptureScreenBehind(long hwnd) =>
        _overlays.Values.Any(ov => ov.CanCaptureScreenBehind(hwnd));

    /// <summary>吸い込み・出現アニメが終わってから実行する。動いていなければすぐ実行する。</summary>
    public void RunAfterFrameAnimations(Action action) => _clock.RunWhenIdle(action);

    public void SetTheme(string themeId)
    {
        _themeId = ThemeCatalog.Normalize(themeId);
        _ghost.SetTheme(_themeId);
        foreach (var ov in _overlays.Values) ov.SetTheme(_themeId);
    }

    public void Open(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
    {
        if (states.Count == 0) return;
        StopSyncAnimation(invokeBeforeHide: false);
        _activeMonitorId = activeMonitorId ?? states[0].Monitor.Id;
        Icons.Reset();

        var validIds = states.Select(s => s.Monitor.Id).ToHashSet(StringComparer.Ordinal);
        _wallpapers.Prune(validIds);
        var allMonitors = states.Select(s => s.Monitor).ToList();
        foreach (var stale in _overlays.Keys.Where(k => !validIds.Contains(k)).ToList())
        {
            _overlays[stale].Dispose();
            _overlays.Remove(stale);
        }

        // 1. 全モニターの背景を表示前に一括キャプチャ
        foreach (var st in states)
        {
            if (!_overlays.TryGetValue(st.Monitor.Id, out var ov))
            {
                ov = new Win32MonitorOverviewOverlay(this, _scheduler, _cache, _themeId);
                _overlays[st.Monitor.Id] = ov;
            }
            ov.CaptureBackdropBeforeOpen(st, allMonitors);
        }

        // 2. 非フォーカスモニター → フォーカスモニターの順に表示
        var ordered = states.OrderBy(s => string.Equals(s.Monitor.Id, _activeMonitorId, StringComparison.Ordinal) ? 1 : 0).ToList();
        foreach (var st in ordered)
        {
            var isFocus = string.Equals(st.Monitor.Id, _activeMonitorId, StringComparison.Ordinal);
            _overlays[st.Monitor.Id].OpenPrepared(st, allMonitors, focusWindow: isFocus, animate: true);
        }

        StartSyncAnimation(closing: false, durationMs: Win32MonitorOverviewOverlay.OpenAnimMs, onBeforeHide: null);
    }

    public void Update(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
    {
        if (states.Count == 0)
        {
            Close(animate: false);
            return;
        }
        // クローズアニメーション中に遅延更新タイマー等が割り込んで一覧を再表示させない
        if (_animActive && _animClosing)
        {
            return;
        }
        StopSyncAnimation(invokeBeforeHide: false);
        if (!string.IsNullOrEmpty(activeMonitorId))
        {
            _activeMonitorId = activeMonitorId;
        }

        var visible = _overlays.Where(kv => kv.Value.IsVisible && kv.Value.State is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value.State!.Monitor.WorkArea, StringComparer.Ordinal);
        var monitorsChanged = visible.Count != states.Count ||
                              states.Any(st => !visible.TryGetValue(st.Monitor.Id, out var wa) || wa != st.Monitor.WorkArea);
        if (monitorsChanged)
        {
            foreach (var ov in _overlays.Values) ov.AbortDrag();
            CancelAllDrags();
        }

        var validIds = states.Select(s => s.Monitor.Id).ToHashSet(StringComparer.Ordinal);
        _wallpapers.Prune(validIds);
        var allMonitors = states.Select(s => s.Monitor).ToList();
        foreach (var stale in _overlays.Keys.Where(k => !validIds.Contains(k)).ToList())
        {
            _overlays[stale].Dispose();
            _overlays.Remove(stale);
        }

        foreach (var st in states)
        {
            if (_overlays.TryGetValue(st.Monitor.Id, out var ov) && ov.IsVisible)
            {
                ov.UpdateState(st, allMonitors);
            }
            else
            {
                ov ??= new Win32MonitorOverviewOverlay(this, _scheduler, _cache, _themeId);
                _overlays[st.Monitor.Id] = ov;
                ov.CaptureBackdropBeforeOpen(st, allMonitors);
                ov.OpenPrepared(st, allMonitors, focusWindow: string.Equals(st.Monitor.Id, _activeMonitorId, StringComparison.Ordinal), animate: false);
            }
        }

        if (_activeMonitorId is null || !_overlays.ContainsKey(_activeMonitorId))
        {
            _activeMonitorId = states[0].Monitor.Id;
        }
        RestoreFocus();
    }

    public void Close(bool animate = true, long focusHwnd = 0, Action? onBeforeHide = null)
    {
        _ghost.End();
        _windowDragging = false;
        ClearAllExternalHighlights();

        var visibleList = _overlays.Values.Where(o => o.IsVisible).ToList();
        if (visibleList.Count == 0)
        {
            onBeforeHide?.Invoke();
            return;
        }

        if (_animActive && _animClosing)
        {
            CancelCloseAnimation();
            onBeforeHide?.Invoke();
            return;
        }

        StopSyncAnimation(invokeBeforeHide: false);

        if (!animate)
        {
            onBeforeHide?.Invoke();
            foreach (var ov in visibleList) ov.HideImmediate();
            OnAllHidden?.Invoke();
            return;
        }

        foreach (var ov in visibleList)
        {
            ov.PrepareCloseAnimation(focusHwnd);
        }
        // 収束アニメーション完了直後・HideImmediate 実行直前に onBeforeHide（ウィンドウ前面化）を実行
        StartSyncAnimation(closing: true, durationMs: Win32MonitorOverviewOverlay.CloseAnimMs, onBeforeHide: onBeforeHide);
    }

    /// <summary>
    /// クリックしたスペースのカードから、そのスペースの画面全体へ広げて閉じる。ほかのモニターは同時に通常どおり閉じる。
    /// <paramref name="states"/> は切替後の状態。
    /// </summary>
    public void CloseIntoSpace(IReadOnlyList<OverviewState> states, string monitorId, int spaceId, long focusHwnd, Action? onBeforeHide)
    {
        var state = states.FirstOrDefault(st => string.Equals(st.Monitor.Id, monitorId, StringComparison.Ordinal));
        if (state is null || !_overlays.TryGetValue(monitorId, out var target) || !target.IsVisible || (_animActive && _animClosing))
        {
            Close(animate: true, focusHwnd, onBeforeHide);
            return;
        }

        _ghost.End();
        _windowDragging = false;
        ClearAllExternalHighlights();
        StopSyncAnimation(invokeBeforeHide: false);
        if (!target.PrepareExpandClose(state, spaceId))
        {
            // 広げられないときは切替後の状態を映してから通常どおり閉じる
            Update(states, monitorId);
            Close(animate: true, focusHwnd, onBeforeHide);
            return;
        }

        var durationMs = target.AnimationDurationMs;
        foreach (var ov in _overlays.Values.Where(o => o.IsVisible && !ReferenceEquals(o, target)).ToList())
        {
            if (ov.PrepareCloseAnimation(focusHwnd)) durationMs = Math.Max(durationMs, ov.AnimationDurationMs);
        }
        StartSyncAnimation(closing: true, durationMs: durationMs, onBeforeHide: onBeforeHide);
    }

    public void RestoreFocus()
    {
        if (_activeMonitorId is not null && _overlays.TryGetValue(_activeMonitorId, out var ov) && ov.IsVisible)
        {
            ov.RestoreFocus();
            return;
        }
        var first = _overlays.Values.FirstOrDefault(o => o.IsVisible);
        first?.RestoreFocus();
    }

    public void CancelCloseAnimation()
    {
        if (!_animActive || !_animClosing) return;
        StopSyncAnimation(invokeBeforeHide: false);
        foreach (var ov in _overlays.Values)
        {
            if (ov.IsVisible) ov.HideImmediate();
        }
        OnAllHidden?.Invoke();
        try { NativeMethods.DwmFlush(); } catch { }
    }

    internal void SnapOpenAnimation()
    {
        if (!_animActive || _animClosing) return;
        StopSyncAnimation(invokeBeforeHide: false);
        foreach (var ov in _overlays.Values)
        {
            if (ov.IsVisible) ov.FinishOpenAnimation();
        }
    }

    private void StartSyncAnimation(bool closing, int durationMs, Action? onBeforeHide)
    {
        var anchorOv = (_activeMonitorId is not null && _overlays.TryGetValue(_activeMonitorId, out var a) && a.Hwnd != 0)
            ? a
            : _overlays.Values.FirstOrDefault(o => o.IsVisible && o.Hwnd != 0);
        if (anchorOv is null)
        {
            if (closing)
            {
                onBeforeHide?.Invoke();
                foreach (var ov in _overlays.Values) ov.HideImmediate();
                OnAllHidden?.Invoke();
            }
            return;
        }

        _animActive = true;
        _animClosing = closing;
        _animDurationMs = durationMs;
        _animStartTicks = Stopwatch.GetTimestamp();
        _pendingBeforeHide = onBeforeHide;

        _scheduler.SetOnce(TimerAnimFailsafe, durationMs + 250, CompleteSyncAnimation);
        _clock.Subscribe(OpenCloseClockKey, OnOpenCloseFrame, defersWork: false);
    }

    private bool OnOpenCloseFrame(long nowTicks)
    {
        if (!_animActive) return false;
        var elapsedMs = (nowTicks - _animStartTicks) * 1000.0 / Stopwatch.Frequency;
        foreach (var ov in _overlays.Values.ToList())
        {
            if (ov.IsVisible && ov.IsAnimating)
            {
                // カードから広げる面だけ少し長いので、モニターごとの長さで進める
                ov.ApplyAnimationFrame(Math.Clamp(elapsedMs / Math.Max(1, ov.AnimationDurationMs), 0.0, 1.0));
            }
        }
        if (elapsedMs >= _animDurationMs)
        {
            CompleteSyncAnimation();
            return false;
        }
        return true;
    }

    private void CompleteSyncAnimation()
    {
        if (!_animActive) return;
        var wasClosing = _animClosing;
        var cb = _pendingBeforeHide;
        StopSyncAnimation(invokeBeforeHide: false);

        if (wasClosing)
        {
            // 収束アニメ完了直後・HideImmediate 直前に前面化コールバックを実行
            cb?.Invoke();
            foreach (var ov in _overlays.Values)
            {
                if (ov.IsVisible) ov.HideImmediate();
            }
            OnAllHidden?.Invoke();
        }
        else
        {
            foreach (var ov in _overlays.Values)
            {
                if (ov.IsVisible) ov.FinishOpenAnimation();
            }
        }
    }

    private void StopSyncAnimation(bool invokeBeforeHide)
    {
        _scheduler.Cancel(TimerAnimFailsafe);
        _clock.Unsubscribe(OpenCloseClockKey);
        var cb = _pendingBeforeHide;
        _pendingBeforeHide = null;
        _animActive = false;
        _animClosing = false;
        if (invokeBeforeHide) cb?.Invoke();
    }

    // --- ウィンドウ D&D（クロスモニター対応）---

    private PixelRect ComputeVisibleVirtualBounds()
    {
        var list = _overlays.Values.Where(o => o.IsVisible && o.State is not null).Select(o => o.State!.Monitor.WorkArea).ToList();
        if (list.Count == 0) return new PixelRect(0, 0, 1920, 1080);
        return new PixelRect(
            list.Min(r => r.Left),
            list.Min(r => r.Top),
            list.Max(r => r.Right),
            list.Max(r => r.Bottom));
    }

    internal void BeginWindowDrag(
        string srcMonitorId, long hwnd, string title, int cardW, int cardH,
        int grabOffsetX, int grabOffsetY, int cursorX, int cursorY, double dpiScale)
    {
        FinishAppearAnimations();
        _windowDragging = true;
        _windowDragSourceMonitorId = srcMonitorId;
        _ghost.BeginWindow(hwnd, title, cardW, cardH, grabOffsetX, grabOffsetY, cursorX, cursorY, dpiScale, ComputeVisibleVirtualBounds());
    }

    internal void MoveWindowDrag(int screenX, int screenY)
    {
        (_dragX, _dragY) = (screenX, screenY);
        MoveWindowGhost();
        double? dwellScale = null;
        foreach (var ov in _overlays.Values)
        {
            var hit = HitTestWindowDrag(ov);
            if (ov.IncomingSpaceSlot >= 0) ov.SetIncomingSpaceSlot(hit.InsertSlot);
            else if (hit.InsertSlot >= 0) dwellScale = ov.Layout!.DpiScale;
            ov.SetExternalWindowDrop(hit.Drop);
        }
        UpdateDwell(dwellScale);
    }

    private void MoveWindowGhost()
    {
        var overBar = _overlays.Values.Any(ov =>
            ov.IsScreenPointOverSpacesBar(_dragX, _dragY) ||
            (ov.IncomingSpaceSlot >= 0 && ov.Layout is { } layout && ov.TryGetScreenPoint(_dragX, _dragY, out _, out var ly) &&
             OverviewLayoutCalculator.IsInSpaceDragBar(layout, ly)));
        _ghost.MoveWindow(_dragX, _dragY, overBar);
    }

    private WindowDragHit HitTestWindowDrag(Win32MonitorOverviewOverlay ov)
    {
        if (!ov.IsVisible || ov.Layout is null || ov.State is null || !ov.TryGetScreenPoint(_dragX, _dragY, out var lx, out var ly))
        {
            return new WindowDragHit(new WindowDropTarget("none"), -1);
        }
        var centerX = _ghost.WindowCenterX is { } cx ? cx - ov.State.Monitor.WorkArea.Left : lx;
        var isSameMon = string.Equals(ov.MonitorId, _windowDragSourceMonitorId, StringComparison.Ordinal);
        return OverviewWindowDrop.HitTest(ov.Layout, lx, ly, centerX, isSameMon, ov.IncomingSpaceSlot);
    }

    /// <summary>候補地になる場所で止まっている時間を計る。動いている間は計り直し、通り過ぎただけでは開かない。</summary>
    private void UpdateDwell(double? dpiScale)
    {
        if (dpiScale is not { } scale)
        {
            StopDwell();
            return;
        }
        var slop = WindowDwellSlopDip * scale;
        if (_dwelling && Math.Abs(_dragX - _dwellX) <= slop && Math.Abs(_dragY - _dwellY) <= slop) return;
        _dwelling = true;
        (_dwellX, _dwellY) = (_dragX, _dragY);
        _scheduler.SetOnce(TimerWindowDwell, WindowDwellMs, OpenNewSpaceSlot);
    }

    private void StopDwell()
    {
        if (!_dwelling) return;
        _dwelling = false;
        _scheduler.Cancel(TimerWindowDwell);
    }

    private void OpenNewSpaceSlot()
    {
        _dwelling = false;
        if (!_windowDragging) return;
        foreach (var ov in _overlays.Values)
        {
            var hit = HitTestWindowDrag(ov);
            if (hit.InsertSlot < 0) continue;
            ov.SetIncomingSpaceSlot(hit.InsertSlot);
            ov.SetExternalWindowDrop(HitTestWindowDrag(ov).Drop);
        }
    }

    internal bool EndWindowDrag(int screenX, int screenY, long dragHwnd)
    {
        (_dragX, _dragY) = (screenX, screenY);
        MoveWindowGhost();
        var dropOn = _overlays.Values.FirstOrDefault(ov => ov.IsVisible && ov.TryGetScreenPoint(screenX, screenY, out _, out _));
        var target = dropOn is null ? new WindowDropTarget("none") : HitTestWindowDrag(dropOn).Drop;
        _windowDragging = false;
        ClearAllExternalHighlights();

        if (dropOn?.State is { } state && target.Kind != "none")
        {
            var monitorId = dropOn.MonitorId;
            if (target.Kind is "add_space" or "insert_space")
            {
                var existing = state.Spaces.Select(sp => sp.SpaceId).ToHashSet();
                int? at = target.Kind == "insert_space" ? target.SpaceIndex : null;
                var moved = Callbacks.OnMoveWindowToNewSpace?.Invoke(dragHwnd, monitorId, at) ?? false;
                FlyGhostIntoSpace(moved, monitorId, spaceId => !existing.Contains(spaceId));
                return moved;
            }
            if (target.SpaceId > 0)
            {
                var moved = Callbacks.OnMoveWindowToSpace?.Invoke(dragHwnd, monitorId, target.SpaceId) ?? false;
                FlyGhostIntoSpace(moved, monitorId, spaceId => spaceId == target.SpaceId);
                return moved;
            }
        }
        _ghost.End();
        return false;
    }

    /// <summary>移動を終えた後のレイアウトから移動先カードのプレビューを探し、ゴーストをそこへ吸い込ませる。</summary>
    private void FlyGhostIntoSpace(bool moved, string monitorId, Func<int, bool> isTarget)
    {
        if (!moved || !_overlays.TryGetValue(monitorId, out var ov) || !ov.IsVisible || ov.Layout is null || ov.State is null ||
            ov.State.Spaces.FirstOrDefault(sp => isTarget(sp.SpaceId)) is not { } space)
        {
            _ghost.End();
            return;
        }
        // 隠れたページへ入ったときは、そのページへ送るボタンに吸い込ませる
        var place = ov.Layout.SpaceCards.FirstOrDefault(c => c.SpaceId == space.SpaceId)?.PreviewRect
                    ?? (space.Index < ov.Layout.FirstVisibleSpaceIndex ? ov.Layout.PrevPageRect : ov.Layout.NextPageRect);
        if (place is not { } p)
        {
            _ghost.End();
            return;
        }
        var wa = ov.State.Monitor.WorkArea;
        _ghost.FlyTo(new PixelRect(wa.Left + p.X, wa.Top + p.Y, wa.Left + p.Right, wa.Top + p.Bottom));
    }

    private void FinishAppearAnimations()
    {
        foreach (var ov in _overlays.Values) ov.FinishAppearAnimation();
    }

    // --- スペースカード D&D（同モニター並べ替え & 別モニター移動）---

    internal void BeginSpaceDrag(
        string srcMonitorId, SpaceCardLayout sp,
        int grabOffsetX, int grabOffsetY, int cursorX, int cursorY, double dpiScale)
    {
        FinishAppearAnimations();
        _ghost.BeginSpace(
            srcMonitorId,
            sp.SpaceId,
            sp.Index + 1,
            sp.WindowCount,
            sp.FrontWindowHwnd,
            sp.Rect,
            sp.PreviewRect,
            grabOffsetX,
            grabOffsetY,
            cursorX,
            cursorY,
            dpiScale,
            ComputeVisibleVirtualBounds());
    }

    internal (bool ToOtherMonitor, int TargetMonitorNumber, bool IsCancel) MoveSpaceDrag(string srcMonitorId, int screenX, int screenY)
    {
        var toOther = false;
        var targetMonNum = 0;
        var overAnyBar = false;

        foreach (var ov in _overlays.Values)
        {
            if (!ov.IsVisible || ov.Layout is null || ov.State is null) continue;
            var isSame = string.Equals(ov.MonitorId, srcMonitorId, StringComparison.Ordinal);
            if (!ov.TryGetScreenPoint(screenX, screenY, out var lx, out var ly))
            {
                if (!isSame) ov.SetIncomingSpaceSlot(-1);
                continue;
            }

            if (isSame)
            {
                if (OverviewLayoutCalculator.IsInSpaceDragBar(ov.Layout, ly))
                {
                    overAnyBar = true;
                }
            }
            else
            {
                var slot = OverviewLayoutCalculator.HitTestSpaceInsertSlot(ov.Layout, lx, ly);
                ov.SetIncomingSpaceSlot(slot);
                if (slot >= 0)
                {
                    toOther = true;
                    targetMonNum = ov.State.MonitorNumber;
                    overAnyBar = true;
                }
            }
        }

        var isCancel = !overAnyBar;
        _ghost.MoveSpace(screenX, screenY, toOther ? targetMonNum : 0, isCancel);
        return (toOther, targetMonNum, isCancel);
    }

    /// <returns>スペースを置いたか。false ならキャンセル扱いで、周囲のカードを元へ戻す。</returns>
    internal bool EndSpaceDrag(string srcMonitorId, int spaceId, int fromIndex, int screenX, int screenY)
    {
        foreach (var ov in _overlays.Values)
        {
            if (!ov.TryGetScreenPoint(screenX, screenY, out _, out _)) ov.SetIncomingSpaceSlot(-1);
        }

        foreach (var ov in _overlays.Values)
        {
            if (!ov.IsVisible || ov.Layout is null || ov.State is null) continue;
            if (!ov.TryGetScreenPoint(screenX, screenY, out var lx, out var ly)) continue;

            var isSame = string.Equals(ov.MonitorId, srcMonitorId, StringComparison.Ordinal);
            var target = isSame
                ? OverviewLayoutCalculator.HitTestSpaceReorderTarget(ov.Layout, lx, ly)
                : OverviewLayoutCalculator.HitTestSpaceInsertSlot(ov.Layout, lx, ly);
            if (target < 0) break;

            _ghost.PrepareLanding(target + 1);
            if (isSame && target == fromIndex)
            {
                ov.LandInPlace(spaceId);
            }
            else
            {
                foreach (var any in _overlays.Values) any.ExpectLanding(spaceId);
                try
                {
                    if (isSame) Callbacks.OnReorderSpace?.Invoke(srcMonitorId, spaceId, target);
                    else Callbacks.OnMoveSpaceToMonitor?.Invoke(srcMonitorId, fromIndex, ov.MonitorId, target);
                }
                catch
                {
                    CancelAllDrags();
                    throw;
                }
                finally
                {
                    foreach (var any in _overlays.Values) any.ExpectLanding(0);
                }
            }

            if (ov.State is null || ov.Layout is null || !ov.State.Spaces.Any(s => s.SpaceId == spaceId && s.Index == target)) break;
            // 隠れたページへ入ったときは、そのページへ送るボタンに着地させる
            var place = ov.Layout.SpaceCards.FirstOrDefault(c => c.SpaceId == spaceId)?.Rect
                        ?? (target < ov.Layout.FirstVisibleSpaceIndex ? ov.Layout.PrevPageRect : ov.Layout.NextPageRect);
            var wa = ov.State.Monitor.WorkArea;
            if (place is { } p) _ghost.LandOn(new PixelRect(wa.Left + p.X, wa.Top + p.Y, wa.Left + p.Right, wa.Top + p.Bottom));
            else _ghost.End();
            return true;
        }
        CancelAllDrags();
        return false;
    }

    internal void CancelAllDrags()
    {
        _ghost.End();
        _windowDragging = false;
        ClearAllExternalHighlights();
    }

    private void ClearAllExternalHighlights()
    {
        StopDwell();
        foreach (var ov in _overlays.Values)
        {
            ov.SetExternalWindowDrop(new WindowDropTarget("none"));
            ov.SetIncomingSpaceSlot(-1);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSyncAnimation(invokeBeforeHide: false);
        _ghost.Dispose();
        foreach (var ov in _overlays.Values) ov.Dispose();
        _overlays.Clear();
        _wallpapers.Dispose();
        Icons.Dispose();
        _clock.Dispose();
        OnAllHidden?.Invoke();
    }
}
