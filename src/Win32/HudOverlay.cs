using System.Diagnostics;
using System.Runtime.InteropServices;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Win32;

/// <summary>
/// スペースを切り替えたときに出る小さな表示。ロゴと同じ縦の棒をスペースの数だけ並べ、今いるスペースだけを高く、色つきにする。
/// </summary>
public sealed class GdiplusHudOverlay : IDisposable
{
    private const int EnterMs = 167;
    private const int HoldMs = 900;
    private const int ExitMs = 200;
    private const double RiseDip = 8;
    private const string TimerHold = "hud_hold";
    private const string ClockKey = "hud_fade";

    private enum Phase { Hidden, Entering, Shown, Leaving }

    private readonly ITimerScheduler _scheduler;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;
    private nuint _gdipToken;
    private bool _gdipStarted;
    private bool _classRegistered;
    private nint _hwnd;
    private string _themeId = ThemeCatalog.DefaultThemeId;

    private nint _memDc, _bitmap, _oldBitmap;
    private int _surfW, _surfH;
    private int _posX, _posY;
    private readonly VsyncFrameClock _clock;
    private Phase _phase;
    private string _monitorId = "";
    private long _phaseStartTicks;
    private double _opacity, _enterFrom;
    private int _rise;

    public GdiplusHudOverlay(ITimerScheduler scheduler, string themeId = ThemeCatalog.DefaultThemeId)
    {
        _scheduler = scheduler;
        _themeId = ThemeCatalog.Normalize(themeId);
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.Hud.{GetHashCode():x}";
        _clock = new VsyncFrameClock(scheduler);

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

        var ex = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace HUD", NativeMethods.WS_POPUP, -10000, -10000, 260, 72, 0, 0, hinst, 0);
        if (_hwnd != 0)
        {
            try { NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
    }

    public void Show(MonitorInfo monitor, SpaceStatus status, string? message = null)
    {
        if (!_gdipStarted || _hwnd == 0) return;
        _scheduler.Cancel(TimerHold);

        var s = Math.Clamp(monitor.DpiScale, 0.75, 4.0);
        var wa = monitor.WorkArea;
        var text = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        var maxWidth = Math.Max((int)Math.Round(168 * s), Math.Min((int)Math.Round(480 * s), wa.Width - (int)Math.Round(40 * s)));
        var layout = HudLayout.Compute(status.Current, status.Total, s, text is null ? 0 : MeasureMessage(text, s), maxWidth);
        var pad = SoftShadow.Extent(SoftShadow.Panel, s);
        if (!Render(layout, pad, s, text)) return;

        _posX = wa.Left + (wa.Width - layout.Width) / 2 - pad;
        _posY = wa.Top + (int)Math.Round((wa.Height - layout.Height) * 0.80) - pad;
        _rise = (int)Math.Round(RiseDip * s);

        // 切り替えの途中と完了の 2 回呼ばれる。出ている間は、動きを最初からやり直さず中身だけを差し替える
        var stillUp = _phase is Phase.Entering or Phase.Shown && _monitorId == monitor.Id;
        _monitorId = monitor.Id;
        if (stillUp)
        {
            Present(show: true);
            if (_phase == Phase.Shown) StartHold();
            return;
        }
        if (!AnimationsEnabled())
        {
            _clock.Unsubscribe(ClockKey);
            _phase = Phase.Shown;
            _opacity = 1;
            Present(show: true);
            StartHold();
            return;
        }
        _enterFrom = _phase == Phase.Leaving ? _opacity : 0;
        _opacity = _enterFrom;
        StartPhase(Phase.Entering);
        Present(show: true);
    }

    private static unsafe bool AnimationsEnabled()
    {
        var on = 1;
        return !NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETCLIENTAREAANIMATION, 0, (char*)&on, 0) || on != 0;
    }

    private void StartHold() => _scheduler.SetOnce(TimerHold, HoldMs, () =>
    {
        if (AnimationsEnabled()) StartPhase(Phase.Leaving);
        else Hide();
    });

    private void StartPhase(Phase phase)
    {
        _phase = phase;
        _phaseStartTicks = 0;
        _clock.Subscribe(ClockKey, OnFrame, defersWork: false);
        // 画面の更新が届かなくても、出ないまま・消えないままにしない
        _scheduler.SetOnce(TimerHold, EnterMs + 400, () =>
        {
            _clock.Unsubscribe(ClockKey);
            if (phase == Phase.Leaving)
            {
                Hide();
                return;
            }
            _phase = Phase.Shown;
            _opacity = 1;
            Present(show: true);
            StartHold();
        });
    }

    private bool OnFrame(long nowTicks)
    {
        if (_phase is not (Phase.Entering or Phase.Leaving)) return false;
        if (_phaseStartTicks == 0) _phaseStartTicks = nowTicks;
        var elapsed = (nowTicks - _phaseStartTicks) * 1000.0 / Stopwatch.Frequency;
        if (_phase == Phase.Entering)
        {
            _opacity = _enterFrom + (1 - _enterFrom) * Motion.Enter(elapsed / EnterMs);
            Present(show: false);
            if (elapsed < EnterMs) return true;
            _phase = Phase.Shown;
            StartHold();
            return false;
        }
        if (elapsed >= ExitMs)
        {
            Hide();
            return false;
        }
        _opacity = 1 - elapsed / ExitMs;
        Present(show: false);
        return true;
    }

    private void Present(bool show)
    {
        var alpha = (byte)Math.Round(255 * Math.Clamp(_opacity, 0, 1));
        var y = _posY + (_phase == Phase.Entering ? (int)Math.Round(_rise * (1 - _opacity)) : 0);
        if (_hwnd == 0 || _memDc == 0) return;
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            var dst = new NativeMethods.POINT(_posX, y);
            var sz = new NativeMethods.SIZE(_surfW, _surfH);
            var src = new NativeMethods.POINT(0, 0);
            var blend = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, alpha, NativeMethods.AC_SRC_ALPHA);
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

    private bool Render(HudLayout layout, int pad, double s, string? message)
    {
        var w = layout.Width + pad * 2;
        var h = layout.Height + pad * 2;
        ReleaseSurface();
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return false;
        try
        {
            var dc = NativeMethods.CreateCompatibleDC(sdc);
            if (dc == 0) return false;
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
            var bmp = NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, 0, 0);
            if (bmp == 0 || bits == 0)
            {
                if (bmp != 0) NativeMethods.DeleteObject(bmp);
                NativeMethods.DeleteDC(dc);
                return false;
            }
            var old = NativeMethods.SelectObject(dc, bmp);
            if (old == 0)
            {
                NativeMethods.DeleteObject(bmp);
                NativeMethods.DeleteDC(dc);
                return false;
            }
            _memDc = dc;
            _bitmap = bmp;
            _oldBitmap = old;
            _surfW = w;
            _surfH = h;

            if (NativeMethods.GdipCreateBitmapFromScan0(w, h, w * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, bits, out var gBmp) != 0 || gBmp == 0)
            {
                ReleaseSurface();
                return false;
            }
            try
            {
                if (NativeMethods.GdipGetImageGraphicsContext(gBmp, out var gfx) != 0 || gfx == 0)
                {
                    ReleaseSurface();
                    return false;
                }
                try
                {
                    DrawHud(gfx, bits, layout, pad, s, message);
                }
                finally
                {
                    NativeMethods.GdipDeleteGraphics(gfx);
                }
            }
            finally
            {
                NativeMethods.GdipDisposeImage(gBmp);
            }
            return true;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private void DrawHud(nint gfx, nint bits, HudLayout layout, int pad, double scale, string? message)
    {
        var theme = ThemeCatalog.Get(_themeId);
        NativeMethods.GdipSetSmoothingMode(gfx, 4);
        NativeMethods.GdipSetPixelOffsetMode(gfx, 4);
        NativeMethods.GdipSetTextRenderingHint(gfx, GdiPlusHelper.TextOnTransparent);
        NativeMethods.GdipGraphicsClear(gfx, 0x00000000);
        NativeMethods.GdipFlush(gfx, NativeMethods.FlushIntentionSync);

        var panel = new LayoutRect(pad, pad, layout.Width, layout.Height);
        SoftShadow.Paint(bits, _surfW, _surfH, panel, layout.CornerRadius, SoftShadow.Panel, scale);
        var radius = (float)layout.CornerRadius;
        GdiPlusHelper.DrawRoundedBox(gfx, panel, radius, theme.HudBgArgb);
        GdiPlusHelper.DrawRoundedBox(gfx, panel.X + 0.5f, panel.Y + 0.5f, panel.Width - 1f, panel.Height - 1f, radius - 0.5f, 0, theme.HudBorderArgb, 1f);

        foreach (var bar in layout.Bars)
        {
            var r = bar.Rect;
            GdiPlusHelper.DrawRoundedBox(gfx, pad + r.X, pad + r.Y, r.Width, r.Height, r.Width / 2f,
                bar.IsActive ? ThemeCatalog.LogoBarArgb(theme, bar.SpaceIndex) : theme.HudInactiveBarArgb);
        }

        if (message is null || layout.MessageRect is not { } m) return;
        var family = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            GdiPlusHelper.DrawText(gfx, family, message, new LayoutRect(pad + m.X, pad + m.Y, m.Width, m.Height),
                (float)(HudLayout.MessageFontSize * scale), theme.TextPrimaryArgb, align: 1);
        }
        finally
        {
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
        }
    }

    private static int MeasureMessage(string text, double scale)
    {
        var dc = NativeMethods.GetDC(0);
        if (dc == 0) return 1;
        nint g = 0;
        var family = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            if (NativeMethods.GdipCreateFromHDC(dc, out g) != 0 || g == 0) return 1;
            NativeMethods.GdipSetTextRenderingHint(g, GdiPlusHelper.TextOnTransparent);
            return Math.Max(1, GdiPlusHelper.MeasureText(g, family, text, (float)(HudLayout.MessageFontSize * scale)));
        }
        finally
        {
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
            NativeMethods.ReleaseDC(0, dc);
        }
    }

    public void Hide()
    {
        _scheduler.Cancel(TimerHold);
        _clock.Unsubscribe(ClockKey);
        _phase = Phase.Hidden;
        _opacity = 0;
        if (_hwnd != 0) NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
    }

    private void ReleaseSurface()
    {
        if (_memDc != 0 && _oldBitmap != 0) { NativeMethods.SelectObject(_memDc, _oldBitmap); _oldBitmap = 0; }
        if (_bitmap != 0) { NativeMethods.DeleteObject(_bitmap); _bitmap = 0; }
        if (_memDc != 0) { NativeMethods.DeleteDC(_memDc); _memDc = 0; }
        _surfW = _surfH = 0;
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (msg == NativeMethods.WM_DESTROY) { _hwnd = 0; return 0; }
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        Hide();
        _clock.Dispose();
        ReleaseSurface();
        if (_hwnd != 0) { NativeMethods.DestroyWindow(_hwnd); _hwnd = 0; }
        if (_classRegistered) { _classRegistered = false; NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); }
        if (_gdipStarted) { _gdipStarted = false; NativeMethods.GdiplusShutdown(_gdipToken); }
    }
}
