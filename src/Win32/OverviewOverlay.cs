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
        var pad = Math.Max(10, (int)Math.Round(14 * _dpiScale));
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
            NativeMethods.GdipSetTextRenderingHint(g, 4);
            NativeMethods.GdipGraphicsClear(g, 0x00000000);

            if (_isSpaceMode)
            {
                windowAlpha = _badgeCancel ? SpaceAlphaCancel : SpaceAlphaNormal;
                DrawSpaceGhost(g, pad, w, h, s, theme);
            }
            else
            {
                var shrinkT = Math.Clamp((1.0 - _curScale) / (1.0 - WindowShrinkScale), 0.0, 1.0);
                windowAlpha = (byte)Math.Round(WindowAlphaFull + (WindowAlphaMini - WindowAlphaFull) * shrinkT);
                DrawWindowGhost(g, pad, w, h, s, theme, shrinkT);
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

    private void DrawWindowGhost(nint g, int pad, int w, int h, float s, ThemeSpec theme, double shrinkT)
    {
        var rad = Math.Max(6f, 10f * s * (float)_curScale);
        // 2 層拡散シャドウ
        GdiPlusHelper.DrawRoundedBox(g, pad - 4f * s, pad + 6f * s, w + 8f * s, h + 6f * s, rad + 3f * s, 0x26000000);
        GdiPlusHelper.DrawRoundedBox(g, pad - 1f * s, pad + 2f * s, w + 2f * s, h + 2f * s, rad + 1f * s, 0x42000000);
        GdiPlusHelper.DrawRoundedBox(g, pad, pad, w, h, rad, 0xEE222222);

        var headerH = shrinkT < 0.7 ? Math.Max(18, (int)Math.Round(24 * s * _curScale)) : 0;
        if (headerH > 0 && !string.IsNullOrEmpty(_title))
        {
            var fam = GdiPlusHelper.CreateUiFontFamily();
            try
            {
                GdiPlusHelper.DrawText(g, fam, _title,
                    new LayoutRect(pad + (int)Math.Round(8 * s), pad, Math.Max(16, w - (int)Math.Round(16 * s)), headerH),
                    Math.Max(9f, 11f * s * (float)_curScale), theme.TextPrimaryArgb, bold: false, align: 0);
            }
            finally
            {
                if (fam != 0) NativeMethods.GdipDeleteFontFamily(fam);
            }
        }

        var thumbBox = new LayoutRect(pad + 4, pad + headerH + 2, Math.Max(8, w - 8), Math.Max(8, h - headerH - 6));
        var thumb = _dragHwnd != 0 ? _cache.GetWindowThumbnail(_dragHwnd) : null;
        if (thumb is { } tb)
        {
            GdiPlusHelper.DrawRoundedDibThumbnail(g, thumbBox, tb.Bits, tb.Width, tb.Height, Math.Max(4f, rad - 2f));
        }

        var borderArgb = shrinkT > 0.35 ? theme.AccentArgb : 0x80FFFFFFu;
        var borderW = (float)(1.2 + 0.6 * shrinkT) * s;
        GdiPlusHelper.DrawRoundedBox(g, pad, pad, w, h, rad, 0, borderArgb, Math.Max(1.2f, borderW));
    }

    private void DrawSpaceGhost(nint g, int pad, int w, int h, float s, ThemeSpec theme)
    {
        var rad = Math.Max(7f, 9f * s);
        // 2 層影
        GdiPlusHelper.DrawRoundedBox(g, pad - 5f * s, pad + 8f * s, w + 10f * s, h + 6f * s, rad + 3f * s, 0x30000000);
        GdiPlusHelper.DrawRoundedBox(g, pad - 2f * s, pad + 3f * s, w + 4f * s, h + 3f * s, rad + 1f * s, 0x48000000);
        GdiPlusHelper.DrawRoundedBox(g, pad, pad, w, h, rad, 0xF2282828);

        var labelH = Math.Max(20, (int)Math.Round(24 * s));
        var prevBox = new LayoutRect(pad + 5, pad + 5, Math.Max(10, w - 10), Math.Max(10, h - labelH - 8));

        // 実小窓サムネイル描画（デスクトップキャッシュ → 前面窓サムネ → 空デスクトップ面）
        var drawn = false;
        if (_dragSpaceWindowCount > 0)
        {
            var desk = _dragSpaceId > 0 ? _cache.GetThumbnail(_dragSpaceId) : null;
            if (desk is { } d)
            {
                drawn = GdiPlusHelper.DrawRoundedDibThumbnail(g, prevBox, d.Bits, d.Width, d.Height, Math.Max(4f, rad - 3f));
            }
            if (!drawn && _dragSpaceFrontHwnd > 0)
            {
                var wt = _cache.GetWindowThumbnail(_dragSpaceFrontHwnd);
                if (wt is { } wtb)
                {
                    drawn = GdiPlusHelper.DrawRoundedDibThumbnail(g, prevBox, wtb.Bits, wtb.Width, wtb.Height, Math.Max(4f, rad - 3f));
                }
            }
        }
        if (!drawn)
        {
            var wp = !string.IsNullOrEmpty(_dragSpaceMonitorId) ? _wallpapers.GetMiniPreview(_dragSpaceMonitorId) : null;
            if (wp is not { } wpDib || !GdiPlusHelper.DrawRoundedDibCover(g, prevBox, wpDib.Bits, wpDib.Width, wpDib.Height, Math.Max(4f, rad - 3f), 0x26FFFFFF, 1f))
            {
                GdiPlusHelper.DrawRoundedBox(g, prevBox, Math.Max(4f, rad - 3f), 0xFF1D2129, 0x26FFFFFF, 1f);
            }
            // 空デスクトップ面の下部タスクバー帯
            var tbH = Math.Max(3, prevBox.Height / 10);
            GdiPlusHelper.DrawRoundedBox(g, prevBox.X + 2, prevBox.Bottom - tbH - 1, prevBox.Width - 4, tbH, 2f, 0x552E3440);
        }

        var fam = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            var badge = OverviewLayoutCalculator.FitSpaceGhostBadge(w, _badgeMonitorNumber, _badgeCancel, _dpiScale);
            var bottomY = pad + h - labelH;
            if (!string.IsNullOrEmpty(badge))
            {
                var badgeW = Math.Min(w - 16, Math.Max((int)Math.Round(52 * s), badge.Length * (int)Math.Round(10 * s) + (int)Math.Round(16 * s)));
                var badgeH = Math.Max(16, labelH - 4);
                var badgeRect = new LayoutRect(pad + (w - badgeW) / 2, bottomY + (labelH - badgeH) / 2, badgeW, badgeH);
                var pillFill = _badgeCancel ? 0xCC3C3C3Cu : theme.AccentArgb;
                var pillFg = _badgeCancel ? theme.TextPrimaryArgb : theme.AccentFgArgb;
                GdiPlusHelper.DrawRoundedBox(g, badgeRect, badgeH * 0.5f, pillFill);
                GdiPlusHelper.DrawText(g, fam, badge, badgeRect, Math.Max(9.5f, 10.5f * s), pillFg, bold: true, align: 1);
            }
            else
            {
                GdiPlusHelper.DrawText(g, fam, _title,
                    new LayoutRect(pad + 6, bottomY, Math.Max(12, w - 12), labelH),
                    Math.Max(10f, 11.2f * s), theme.TextPrimaryArgb, bold: true, align: 1);
            }
        }
        finally
        {
            if (fam != 0) NativeMethods.GdipDeleteFontFamily(fam);
        }

        var borderArgb = _badgeCancel ? 0x70FFFFFFu : theme.AccentArgb;
        GdiPlusHelper.DrawRoundedBox(g, pad, pad, w, h, rad, 0, borderArgb, Math.Max(1.6f, 2.0f * s));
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
    private nint _bufDc, _bufBmp, _bufOldBmp;
    private int _bufW, _bufH;
    private nint _blendDc, _blendBmp, _blendOldBmp;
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
        var inset = _layout is not null ? Math.Max(2, (int)Math.Round(4 * _layout.DpiScale)) : 2;
        var inner = new LayoutRect(dest.X + inset, dest.Y + inset, Math.Max(4, dest.Width - inset * 2), Math.Max(4, dest.Height - inset * 2));
        if (_thumbSourceSizes.TryGetValue(hwnd, out var src) && src.W > 0 && src.H > 0)
        {
            return OverviewLayoutCalculator.FitThumbnailRect(inner, src.W, src.H);
        }
        return inner;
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
            if (!AllocDibSurface(sdc, wa.Width, wa.Height, out _bgDc, out _bgBmp, out _bgOldBmp)) { FreeBackdrop(); return; }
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

            // 2. スペース一覧の背景 (_bgDc) はモニターのデスクトップ壁紙（高精細キャッシュ）を使用
            var wp = _owner.Wallpapers.GetOrUpdate(state.Monitor, allMonitors);
            if (wp is { } backdrop && backdrop.BlurredDc != 0 && backdrop.Width == wa.Width && backdrop.Height == wa.Height)
            {
                NativeMethods.BitBlt(_bgDc, 0, 0, wa.Width, wa.Height, backdrop.BlurredDc, 0, 0, NativeMethods.SRCCOPY);
                return;
            }

            // フォールバック: 壁紙取得が完全に失敗した環境のみ実画面を滑らかにぼかす
            DesktopWallpaperCache.ApplySmoothBlur(sdc, _sharpBgDc, _bgDc, wa.Width, wa.Height);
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
            if (AllocDibSurface(sdc, w, h, out _bufDc, out _bufBmp, out _bufOldBmp))
            {
                _bufW = w;
                _bufH = h;
            }
            if (AllocDibSurface(sdc, w, h, out _blendDc, out _blendBmp, out _blendOldBmp))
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
        _bufDc = _bufBmp = _bufOldBmp = 0;
        _bufW = _bufH = 0;

        if (_blendDc != 0 && _blendOldBmp != 0) NativeMethods.SelectObject(_blendDc, _blendOldBmp);
        if (_blendBmp != 0) NativeMethods.DeleteObject(_blendBmp);
        if (_blendDc != 0) NativeMethods.DeleteDC(_blendDc);
        _blendDc = _blendBmp = _blendOldBmp = 0;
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

    private void DrawSpaceCard(
        nint g, nint family, SpaceCardLayout sp, LayoutRect r, LayoutRect spPrevR, LayoutRect? closeR,
        ThemeSpec theme, float s, bool winDragActive, bool isSameMonWinDrag)
    {
        var isDropTarget = _externalDrop.Kind == "space" && _externalDrop.SpaceId == sp.SpaceId;
        var canAcceptWinDrop = winDragActive && (!isSameMonWinDrag || !sp.IsActive);
        var isCardHover = !_draggingWindow && !_draggingSpace &&
                          ((_hover.Kind == "space" && _hover.Value == sp.SpaceId) ||
                           (_hover.Kind == "close_space" && _hover.Value == sp.SpaceId));

        // 2 層拡散ドロップシャドウ
        var rad = 8f * s;
        GdiPlusHelper.DrawRoundedBox(g, r.X - 2f * s, r.Y + 3f * s, r.Width + 4f * s, r.Height + 3f * s, rad + 2f * s, 0x20000000);
        GdiPlusHelper.DrawRoundedBox(g, r.X, r.Y + 1f * s, r.Width, r.Height, rad, 0x36000000);

        uint fill = isDropTarget ? theme.AccentFillArgb
                  : isCardHover ? 0xFF333333u
                  : sp.IsActive ? 0xFF2D2D2Du : 0xFF262626u;
        uint border = isDropTarget ? theme.AccentArgb
                    : sp.IsActive ? theme.AccentSoftArgb
                    : canAcceptWinDrop ? theme.AccentSoftArgb
                    : isCardHover ? 0x55FFFFFFu : ThemeCatalog.HairlineArgb;
        var bw = isDropTarget ? 2.2f * s : sp.IsActive ? 1.4f * s : canAcceptWinDrop ? 1.2f * s : 1.0f;

        GdiPlusHelper.DrawRoundedBox(g, r, rad, fill, border, bw);

        // 小窓プレビュー
        if (isDropTarget)
        {
            GdiPlusHelper.DrawRoundedBox(g, spPrevR, 5f * s, 0x28000000u);
            GdiPlusHelper.DrawText(g, family, "ここへ移動", spPrevR, 11.5f * s, theme.AccentBrightArgb, bold: true, align: 1);
        }
        else
        {
            DrawSpaceCardPreview(g, sp, spPrevR, s, theme);
        }

        // 下部ラベル
        var lblY = spPrevR.Bottom + 2;
        var lblH = Math.Max(14, r.Bottom - lblY - (sp.IsActive ? (int)Math.Round(5 * s) : 2));
        var labelText = sp.WindowCount > 0 ? $"スペース {sp.Index + 1}  ({sp.WindowCount})" : $"スペース {sp.Index + 1}";
        GdiPlusHelper.DrawText(g, family, labelText,
            new LayoutRect(r.X + 6, lblY, Math.Max(10, r.Width - 12), lblH),
            10.8f * s, sp.IsActive ? theme.TextPrimaryArgb : theme.TextSecondaryArgb, bold: sp.IsActive, align: 1);

        // アクティブカード下部中央のアクセント色インジケータピル (幅36% × 高3s)
        if (sp.IsActive)
        {
            var pillW = Math.Max(18f, r.Width * 0.36f);
            var pillH = Math.Max(2.5f, 3f * s);
            GdiPlusHelper.DrawRoundedBox(g, r.CenterX - pillW * 0.5f, r.Bottom - pillH - 2f * s, pillW, pillH, pillH * 0.5f, theme.AccentArgb);
        }

        // 削除 × ボタン（ホバー中カードのみ表示）
        if (closeR is { } crShifted && _visibleCloseSpaceId == sp.SpaceId && !winDragActive && !_draggingSpace)
        {
            var closeHov = _hover.Kind == "close_space" && _hover.Value == sp.SpaceId;
            GdiPlusHelper.DrawRoundedBox(g, crShifted, crShifted.Width * 0.5f, closeHov ? theme.DangerFillArgb : 0xCC1E1E1Eu, 0x48FFFFFFu, 1f);
            GdiPlusHelper.DrawText(g, family, "×", crShifted, 11.5f * s, theme.TextPrimaryArgb, bold: true, align: 1);
        }
    }

    /// <summary>新しいカードは別バッファに等倍で描き、縮小・半透明のまま GdiAlphaBlend で重ねる。</summary>
    private void DrawAppearingSpaceCard(
        nint g, nint family, SpaceCardLayout sp, double t, ThemeSpec theme, float s, bool winDragActive, bool isSameMonWinDrag)
    {
        var alpha = _appear!.NewCardAlpha(t);
        if (alpha == 0 || sp.Rect.Width <= 0 || sp.Rect.Height <= 0) return;
        var dest = _appear.NewCardRect(t);
        var pad = Math.Max(4, (int)Math.Ceiling(6 * s));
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
                NativeMethods.GdipSetTextRenderingHint(cg, 4);
                NativeMethods.GdipGraphicsClear(cg, 0x00000000);
                var dx = pad - sp.Rect.X;
                var dy = pad - sp.Rect.Y;
                var r = new LayoutRect(pad, pad, sp.Rect.Width, sp.Rect.Height);
                var prev = new LayoutRect(sp.PreviewRect.X + dx, sp.PreviewRect.Y + dy, sp.PreviewRect.Width, sp.PreviewRect.Height);
                DrawSpaceCard(cg, family, sp, r, prev, null, theme, s, winDragActive, isSameMonWinDrag);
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

    private void RenderUiBuffer(bool drawHint = true)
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
            NativeMethods.GdipSetTextRenderingHint(g, 4); // AntiAliasGridFit (Python 一致)

            var theme = ThemeCatalog.Get(_themeId);
            var s = (float)_layout.DpiScale;
            family = GdiPlusHelper.CreateUiFontFamily();

            // 1. ニュートラル暗幕ヴェール (#121212 α=128 / 50% ディミング)
            GdiPlusHelper.DrawRoundedBox(g, 0, 0, w, h, 0, theme.OverviewVeilArgb);

            // 2. 上部スペースバー (#242424 α=236 + 下端 #383838)
            var bar = _layout.TopBarRect;
            GdiPlusHelper.DrawRoundedBox(g, bar.X, bar.Y, bar.Width, bar.Height, 0, theme.OverviewBarBgArgb);
            GdiPlusHelper.DrawLine(g, 0, bar.Bottom - 1, w, bar.Bottom - 1, theme.OverviewBarBorderArgb, 1f);

            // 狭小画面でステージ見出し省略時は上部バー左端にモニター識別ラベル
            if (_layout.StageHeaderRect is null && _state.TotalMonitors > 1)
            {
                GdiPlusHelper.DrawText(g, family, $"モニター {_state.MonitorNumber}",
                    new LayoutRect(Math.Max(10, (int)Math.Round(14 * s)), bar.Y, (int)Math.Round(96 * s), bar.Height),
                    11.5f * s, theme.TextSecondaryArgb, bold: true, align: 0);
            }

            // 右上 × 閉じるボタン
            var closeHovered = _hover.Kind == "close_overlay" && !IsInteracting;
            GdiPlusHelper.DrawRoundedBox(g, _layout.CloseOverlayRect, 6f * s,
                closeHovered ? 0x38FFFFFFu : 0x1AFFFFFFu,
                closeHovered ? 0x58FFFFFFu : 0x26FFFFFFu, 1f);
            GdiPlusHelper.DrawText(g, family, "×", _layout.CloseOverlayRect, 17f * s, theme.TextPrimaryArgb, bold: false, align: 1);

            // ページ送りボタン (◀N / N▶)
            if (_layout.PrevPageRect is { } prevR)
            {
                var pHov = _hover.Kind == "prev_page" && !IsInteracting;
                GdiPlusHelper.DrawRoundedBox(g, prevR, 7f * s, pHov ? 0x34FFFFFFu : 0x1CFFFFFFu, 0x32FFFFFFu, 1f);
                GdiPlusHelper.DrawText(g, family, $"◀{_layout.HiddenLeftCount}", prevR, 11.5f * s, theme.TextPrimaryArgb, bold: true, align: 1);
            }
            if (_layout.NextPageRect is { } nextR)
            {
                var nHov = _hover.Kind == "next_page" && !IsInteracting;
                GdiPlusHelper.DrawRoundedBox(g, nextR, 7f * s, nHov ? 0x34FFFFFFu : 0x1CFFFFFFu, 0x32FFFFFFu, 1f);
                GdiPlusHelper.DrawText(g, family, $"{_layout.HiddenRightCount}▶", nextR, 11.5f * s, theme.TextPrimaryArgb, bold: true, align: 1);
            }

            var winDragActive = _owner.IsAnyWindowDragging;

            // 破線ポケット（スペースドラッグ中 / 受け入れ中）。ウィンドウの行き先が既存スペースや「+」の間は、隙間だけ残して隠す
            var pocketRect = winDragActive && _externalDrop.Kind != "insert_space" ? null : _spacePocketRect;
            var pocketIsNarrow = pocketRect is { } pr && _layout.SpaceCards.Count > 0 && pr.Width < _layout.SpaceCards[0].Rect.Width / 2;
            if (pocketRect is { } pocket && !pocketIsNarrow)
            {
                GdiPlusHelper.DrawRoundedBoxDashed(g, pocket.X, pocket.Y, pocket.Width, pocket.Height, 9f * s,
                    0x14FFFFFFu, theme.AccentArgb, Math.Max(1.4f, 1.8f * s));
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
                DrawSpaceCard(g, family, sp, r, spPrevR, closeR, theme, s, winDragActive, isSameMonWinDrag);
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
                    theme.AccentArgb, theme.AccentBrightArgb, 1f);
            }

            // 「+」追加ボタン（カードと同高・ドラッグ中は「新規」ラベル表示）
            if ((_appear is not null ? _appear.AddSpaceRect(appearT) : _layout.AddSpaceRect) is { } addBase)
            {
                var addDx = (int)Math.Round(_addSlideCurrent);
                var addR = new LayoutRect(addBase.X + addDx, addBase.Y, addBase.Width, addBase.Height);
                var addDrop = _externalDrop.Kind == "add_space";
                var addHover = !IsInteracting && _hover.Kind == "add_space";
                var fill = addDrop ? theme.AccentFillArgb : addHover ? 0xFF343434u : 0xFF282828u;
                var border = addDrop ? theme.AccentArgb : winDragActive ? theme.AccentSoftArgb : ThemeCatalog.HairlineArgb;
                GdiPlusHelper.DrawRoundedBox(g, addR, 8f * s, fill, border, addDrop ? 2.0f * s : 1.0f);
                if (winDragActive)
                {
                    GdiPlusHelper.DrawText(g, family, "+", new LayoutRect(addR.X, addR.Y + (int)Math.Round(8 * s), addR.Width, addR.Height / 2), 20f * s, addDrop ? theme.AccentBrightArgb : theme.TextPrimaryArgb, bold: false, align: 1);
                    GdiPlusHelper.DrawText(g, family, "新規", new LayoutRect(addR.X, addR.CenterY + 2, addR.Width, addR.Height / 2 - 6), 10.5f * s, addDrop ? theme.AccentBrightArgb : theme.TextSecondaryArgb, bold: true, align: 1);
                }
                else
                {
                    GdiPlusHelper.DrawText(g, family, "+", addR, 24f * s, theme.TextPrimaryArgb, bold: false, align: 1);
                }
            }

            // 4. 警告バナー
            if (_layout.WarningRect is { } warnR && !string.IsNullOrWhiteSpace(_state.WarningMessage))
            {
                GdiPlusHelper.DrawRoundedBox(g, warnR, 6f * s, 0xEA3B2A14u, 0xFFF59E0Bu, 1.2f);
                GdiPlusHelper.DrawText(g, family, _state.WarningMessage!, warnR, 12f * s, 0xFFFDE68Au, bold: true, align: 1);
            }

            // 5. ステージ受け入れ枠強調（別モニターへのステージドロップ中）
            if (_externalDrop.IsStageDrop)
            {
                var st = _layout.StageRect;
                var veil = (theme.AccentArgb & 0x00FFFFFFu) | 0x16000000u;
                GdiPlusHelper.DrawRoundedBox(g, st, 12f * s, veil, theme.AccentSoftArgb, Math.Max(1.8f, 2.0f * s));
            }

            // 6. ステージ見出し（白系壁紙上でも高コントラストを保つ半透明ダークピル付き）
            const uint floatingPillBg = 0xB8161616u;
            const uint floatingPillBorder = 0x2AFFFFFFu;
            const uint floatingSecondaryText = 0xFFDCDCE0u;
            var activeSpInfo = _state.Spaces.FirstOrDefault(sp => sp.IsActive);
            var activeNum = (activeSpInfo?.Index ?? 0) + 1;
            var monPrefix = _state.TotalMonitors > 1 ? $"モニター {_state.MonitorNumber} · " : "";
            if (_layout.StageHeaderRect is { } shR && _layout.WindowCards.Count > 0)
            {
                var heading = $"{monPrefix}スペース {activeNum} · {_state.Windows.Count} ウィンドウ";
                var padX = (int)Math.Round(14 * s);
                var pillW = Math.Min(shR.Width, EstimatePillWidth(heading, 13f * s, padX));
                var pillR = new LayoutRect(shR.X, shR.Y + 1, Math.Max(48, pillW), Math.Max(20, shR.Height - 2));
                GdiPlusHelper.DrawRoundedBox(g, pillR, pillR.Height * 0.5f, floatingPillBg, floatingPillBorder, 1f);
                GdiPlusHelper.DrawText(g, family, heading, new LayoutRect(pillR.X + padX, pillR.Y, Math.Max(10, pillR.Width - padX * 2), pillR.Height),
                    13f * s, theme.TextPrimaryArgb, bold: true, align: 0);
            }

            // 7. 中央ステージ（ウィンドウカード群 or 空スペース 2 行ガイド）
            if (_layout.WindowCards.Count == 0)
            {
                var st = _layout.StageRect;
                var cardW = Math.Min(st.Width - (int)Math.Round(32 * s), (int)Math.Round(520 * s));
                var cardH = (int)Math.Round(86 * s);
                var cardR = new LayoutRect(st.CenterX - cardW / 2, st.CenterY - cardH / 2, Math.Max(120, cardW), cardH);
                GdiPlusHelper.DrawRoundedBox(g, cardR, 12f * s, floatingPillBg, floatingPillBorder, 1f);
                var titleY = cardR.Y + (int)Math.Round(14 * s);
                GdiPlusHelper.DrawText(g, family, $"{monPrefix}スペース {activeNum} にウィンドウはありません",
                    new LayoutRect(cardR.X + (int)Math.Round(12 * s), titleY, Math.Max(40, cardR.Width - (int)Math.Round(24 * s)), (int)Math.Round(28 * s)),
                    16.5f * s, theme.TextPrimaryArgb, bold: true, align: 1);
                GdiPlusHelper.DrawText(g, family, "上のスペースをクリックして切り替えるか、アプリを開いてください",
                    new LayoutRect(cardR.X + (int)Math.Round(12 * s), titleY + (int)Math.Round(30 * s), Math.Max(40, cardR.Width - (int)Math.Round(24 * s)), (int)Math.Round(24 * s)),
                    12.5f * s, floatingSecondaryText, bold: false, align: 1);
            }
            else
            {
                foreach (var card in _layout.WindowCards)
                {
                    DrawWindowCard(g, family, card, s, theme);
                }
            }

            // オーバーフローバナー
            if (_layout.OverflowBannerRect is { } ovR && _layout.OverflowCount > 0)
            {
                var ovText = $"ほか {_layout.OverflowCount} 件のウィンドウ";
                var padX = (int)Math.Round(14 * s);
                var ovW = Math.Min(ovR.Width, EstimatePillWidth(ovText, 12f * s, padX));
                var ovPill = new LayoutRect(ovR.CenterX - ovW / 2, ovR.Y, Math.Max(60, ovW), ovR.Height);
                GdiPlusHelper.DrawRoundedBox(g, ovPill, ovPill.Height * 0.5f, floatingPillBg, floatingPillBorder, 1f);
                GdiPlusHelper.DrawText(g, family, ovText, new LayoutRect(ovPill.X + padX, ovPill.Y, Math.Max(10, ovPill.Width - padX * 2), ovPill.Height),
                    12f * s, floatingSecondaryText, bold: false, align: 1);
            }

            // 8. 下部動的コンテキストヒント帯
            if (drawHint)
            {
                var hintText = BuildContextualHint(activeNum);
                var hr = _layout.HintRect;
                var padX = (int)Math.Round(16 * s);
                var pillH = Math.Clamp((int)Math.Round(26 * s), 20, Math.Max(20, hr.Height - 2));
                var hintW = Math.Min(hr.Width - (int)Math.Round(24 * s), EstimatePillWidth(hintText, 11.5f * s, padX));
                var hintPill = new LayoutRect(hr.CenterX - hintW / 2, hr.CenterY - pillH / 2, Math.Max(120, hintW), pillH);
                GdiPlusHelper.DrawRoundedBox(g, hintPill, hintPill.Height * 0.5f, floatingPillBg, floatingPillBorder, 1f);
                GdiPlusHelper.DrawText(g, family, hintText, new LayoutRect(hintPill.X + padX, hintPill.Y, Math.Max(20, hintPill.Width - padX * 2), hintPill.Height),
                    11.5f * s, floatingSecondaryText, bold: false, align: 1);
            }
        }
        finally
        {
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
            NativeMethods.GdipDeleteGraphics(g);
        }
    }

    private static int EstimatePillWidth(string text, float fontSizePx, int padX)
    {
        double width = 0;
        foreach (var ch in text)
        {
            width += ch <= 0x7F ? fontSizePx * 0.62 : fontSizePx * 1.06;
        }
        return (int)Math.Ceiling(width) + padX * 2 + 12;
    }

    private void DrawSpaceCardWallpaperBase(nint g, LayoutRect prevR, float rad)
    {
        var wp = _state is not null ? _owner.Wallpapers.GetMiniPreview(_state.Monitor.Id) : null;
        if (wp is { } dib && GdiPlusHelper.DrawRoundedDibCover(g, prevR, dib.Bits, dib.Width, dib.Height, rad, 0x20FFFFFFu, 1f))
        {
            return;
        }
        GdiPlusHelper.DrawRoundedBox(g, prevR, rad, 0xFF1A1E24u, 0x20FFFFFFu, 1f);
    }

    private void DrawSpaceCardPreview(nint g, SpaceCardLayout sp, LayoutRect prevR, float s, ThemeSpec theme)
    {
        var rad = 4.5f * s;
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
                        ((_hover.Kind == "window" && _hover.Value == card.Hwnd) ||
                         (_hover.Kind == "move_left" && _hover.Value == card.Hwnd) ||
                         (_hover.Kind == "move_right" && _hover.Value == card.Hwnd));
        var rad = 9f * s;

        // 2 層拡散シャドウ
        if (!isDraggedSelf)
        {
            GdiPlusHelper.DrawRoundedBox(g, card.CardRect.X - 3f * s, card.CardRect.Y + 5f * s, card.CardRect.Width + 6f * s, card.CardRect.Height + 5f * s, rad + 3f * s, 0x20000000);
            GdiPlusHelper.DrawRoundedBox(g, card.CardRect.X, card.CardRect.Y + 2f * s, card.CardRect.Width, card.CardRect.Height, rad, 0x36000000);
        }

        uint cardFill = isDraggedSelf ? 0x44222222u : (isHovered ? 0xD82E2E2Eu : 0xCC242424u);
        uint cardBorder = isDraggedSelf ? 0x33FFFFFFu : (isHovered ? theme.AccentArgb : (card.IsFocused ? theme.AccentSoftArgb : 0x30FFFFFFu));
        GdiPlusHelper.DrawRoundedBox(g, card.CardRect, rad, cardFill, cardBorder, isHovered ? 1.8f * s : 1.0f);

        // 上部ヘッダー帯: フォーカス時 6.5s アクセントドット + タイトル/アプリ名
        var titleX = card.TitleRect.X;
        if (card.IsFocused && !isDraggedSelf && card.TitleRect.Width >= (int)Math.Round(18 * s))
        {
            var dotSz = Math.Min(6.5f * s, Math.Max(4f, card.TitleRect.Height * 0.28f));
            GdiPlusHelper.DrawRoundedBox(g, titleX, card.TitleRect.CenterY - dotSz * 0.5f, dotSz, dotSz, dotSz * 0.5f, theme.AccentArgb);
            titleX += (int)Math.Round(dotSz + 6 * s);
        }
        var displayTitle = !string.IsNullOrWhiteSpace(card.Title)
            ? card.Title
            : (!string.IsNullOrWhiteSpace(card.ProcessName) ? card.ProcessName : "(無題)");
        var titleAvailW = card.TitleRect.Right - titleX;
        if (titleAvailW >= 8)
        {
            var titleFontPx = Math.Min(11.5f * s, Math.Max(8f, card.TitleRect.Height * 0.46f));
            GdiPlusHelper.DrawText(g, family, displayTitle,
                new LayoutRect(titleX, card.TitleRect.Y, titleAvailW, card.TitleRect.Height),
                titleFontPx, isDraggedSelf ? 0x77A6A6AAu : theme.TextPrimaryArgb, bold: card.IsFocused, align: 0);
        }

        // ホバー時のみ表示する隣スペースクイック移動ピル (← N / M →)
        if (isHovered)
        {
            if (card.MoveLeftRect is { } ml)
            {
                var hov = _hover.Kind == "move_left" && _hover.Value == card.Hwnd;
                GdiPlusHelper.DrawRoundedBox(g, ml, ml.Height * 0.5f, hov ? theme.AccentArgb : 0xCC363636u, hov ? theme.AccentBrightArgb : 0x48FFFFFFu, 1f);
                var txt = ml.Width >= (int)Math.Round(36 * s) ? $"← {card.MoveLeftSpaceNumber}" : "←";
                var pillFontPx = Math.Min(10.5f * s, Math.Max(7.5f, ml.Height * 0.52f));
                GdiPlusHelper.DrawText(g, family, txt, ml, pillFontPx, hov ? theme.AccentFgArgb : theme.TextPrimaryArgb, bold: true, align: 1);
            }
            if (card.MoveRightRect is { } mr)
            {
                var hov = _hover.Kind == "move_right" && _hover.Value == card.Hwnd;
                GdiPlusHelper.DrawRoundedBox(g, mr, mr.Height * 0.5f, hov ? theme.AccentArgb : 0xCC363636u, hov ? theme.AccentBrightArgb : 0x48FFFFFFu, 1f);
                var txt = mr.Width >= (int)Math.Round(36 * s) ? $"{card.MoveRightSpaceNumber} →" : "→";
                var pillFontPx = Math.Min(10.5f * s, Math.Max(7.5f, mr.Height * 0.52f));
                GdiPlusHelper.DrawText(g, family, txt, mr, pillFontPx, hov ? theme.AccentFgArgb : theme.TextPrimaryArgb, bold: true, align: 1);
            }
        }

        // 下部サムネイル枠
        var tr = card.ThumbRect;
        if (card.IsMinimized || !_thumbs.ContainsKey(card.Hwnd))
        {
            // 最小化中 / 非 DWM: すりガラスカード + 「最小化中」ピルバッジ + 収まる場合のみ 1〜2 行タイトル
            GdiPlusHelper.DrawRoundedBox(g, tr, 6f * s, 0xCC1E222Au, 0x2CFFFFFFu, 1f);
            if (!card.IsMinimized)
            {
                var cached = _cache.GetWindowThumbnail(card.Hwnd);
                if (cached is { } cb)
                {
                    GdiPlusHelper.DrawRoundedDibThumbnail(g, tr, cb.Bits, cb.Width, cb.Height, 6f * s);
                    return;
                }
            }
            var badgeText = card.IsMinimized ? "最小化中" : "プレビューなし";
            var badgeH = Math.Min(Math.Max(14, (int)Math.Round(22 * s)), Math.Max(0, tr.Height - 4));
            var badgeFontPx = Math.Min(10.2f * s, Math.Max(7.5f, badgeH * 0.50f));
            var badgePadX = Math.Max(6, (int)Math.Round(badgeH * 0.5f));
            var badgeW = Math.Clamp(EstimatePillWidth(badgeText, badgeFontPx, badgePadX), 0, Math.Max(0, tr.Width - 8));
            if (badgeW >= 24 && badgeH >= 14)
            {
                var badgeTextPad = Math.Min(badgePadX, Math.Max(2, badgeW / 6));
                var subGap = Math.Max(2, (int)Math.Round(6 * s));
                var minSubH = Math.Max(12, (int)Math.Round(16 * s));
                if (tr.Width >= 32 && tr.Height >= badgeH + subGap + minSubH + 6)
                {
                    var subH = Math.Min((int)Math.Round(34 * s), tr.Height - badgeH - subGap - 6);
                    var totalH = badgeH + subGap + subH;
                    var topY = tr.Y + (tr.Height - totalH) / 2;
                    var badgeR = new LayoutRect(tr.CenterX - badgeW / 2, topY, badgeW, badgeH);
                    var badgeTextR = new LayoutRect(badgeR.X + badgeTextPad, badgeR.Y, Math.Max(8, badgeR.Width - badgeTextPad * 2), badgeR.Height);
                    GdiPlusHelper.DrawRoundedBox(g, badgeR, badgeH * 0.5f, 0x38FFFFFFu, 0x44FFFFFFu, 1f);
                    GdiPlusHelper.DrawText(g, family, badgeText, badgeTextR, badgeFontPx, theme.TextPrimaryArgb, bold: true, align: 1);
                    GdiPlusHelper.DrawText(g, family, displayTitle,
                        new LayoutRect(tr.X + 8, badgeR.Bottom + subGap, Math.Max(12, tr.Width - 16), subH),
                        Math.Min(11.2f * s, Math.Max(8f, subH * 0.48f)), theme.TextSecondaryArgb, bold: false, align: 1, lineAlign: 0, singleLine: subH < (int)Math.Round(26 * s));
                }
                else
                {
                    var badgeR = new LayoutRect(tr.CenterX - badgeW / 2, tr.Y + (tr.Height - badgeH) / 2, badgeW, badgeH);
                    var badgeTextR = new LayoutRect(badgeR.X + badgeTextPad, badgeR.Y, Math.Max(8, badgeR.Width - badgeTextPad * 2), badgeR.Height);
                    GdiPlusHelper.DrawRoundedBox(g, badgeR, badgeH * 0.5f, 0x38FFFFFFu, 0x44FFFFFFu, 1f);
                    GdiPlusHelper.DrawText(g, family, badgeText, badgeTextR, badgeFontPx, theme.TextPrimaryArgb, bold: true, align: 1);
                }
            }
        }
        else
        {
            // DWM ライブサムネイルの 1px 光沢リム
            var fitted = FitForThumbnail(card.Hwnd, tr);
            GdiPlusHelper.DrawRoundedBox(g, fitted.X - 1, fitted.Y - 1, fitted.Width + 2, fitted.Height + 2, 4f * s, 0,
                isHovered ? theme.AccentSoftArgb : 0x26FFFFFFu, Math.Max(1f, 1.5f * s));
        }
    }

    private string BuildContextualHint(int activeSpaceNum)
    {
        if (_externalDrop.IsStageDrop)
        {
            return $"ここで離すと、このモニターのスペース {activeSpaceNum} へ移動";
        }
        if (_externalDrop.Kind == "insert_space")
        {
            return $"ここで離すと、新しいスペース {_externalDrop.SpaceIndex + 1} を作って移動";
        }
        if (_externalDrop.Kind == "space")
        {
            return $"ここで離すと、スペース {_externalDrop.SpaceIndex + 1} へ移動";
        }
        if (_draggingWindow)
        {
            return "上のスペースや別モニターへドラッグして移動 · カードの間で少し止めると新しいスペース · ここで離すとキャンセル";
        }
        if (_draggingSpace)
        {
            return "左右へドラッグして並び替え · 別モニターの上部バーへ移動 · バーの外でキャンセル";
        }
        return _hover.Kind switch
        {
            "space" => "クリックでスペースを開いて閉じる · ドラッグで並び替え・別モニターへ移動",
            "close_space" => "クリックでこのスペースを削除（ウィンドウは隣のスペースへ合流）",
            "add_space" => "クリックで新しいスペースを追加",
            "prev_page" or "next_page" => "クリックで隠れているスペースへ移動",
            "move_left" or "move_right" => "クリックで隣のスペースへウィンドウを移動",
            "window" => "クリックでウィンドウを前面表示 · ドラッグで別スペース・別モニターへ移動",
            _ => $"← → スペース切替 · ドラッグで移動 · Esc / Enter / {_state?.OverviewShortcut ?? "Ctrl+Alt+↑"} で閉じる",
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
                        _owner.BeginWindowDrag(
                            _state.Monitor.Id,
                            card.Hwnd,
                            card.Title,
                            card.CardRect.Width,
                            card.CardRect.Height,
                            _downX - card.CardRect.X,
                            _downY - card.CardRect.Y,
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
            sp.Rect.Width,
            sp.Rect.Height,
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
        _clock.Dispose();
        OnAllHidden?.Invoke();
    }
}
