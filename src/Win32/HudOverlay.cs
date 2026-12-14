using System.Runtime.InteropServices;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Win32;

/// <summary>
/// Windows 11 調和型コンパクト HUD インジケータ（Python v1.4.1 完全準拠）。
/// 高さ 54px・可変幅 168–480px・角丸 8px・2 層影・#2A2A2A(96%) + #484848 枠・y=80% 配置・
/// 上段セグメントバー（最大 16 個: 34×5 / 18×5 / gap 4）＋下段 12px 単一ラベル・Hold 820ms・Fade alpha-=24/18ms。
/// </summary>
public sealed class GdiplusHudOverlay : IDisposable
{
    public const int HudHeight = 54;
    public const int HudCornerRadius = 8;
    public const int MaxVisibleDots = 16;
    private const int HoldMs = 820;
    private const int FadeStepMs = 18;
    private const int FadeAlphaStep = 24;
    private const string TimerHold = "hud_hold";
    private const string TimerFade = "hud_fade";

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
    private int _fadeAlpha;

    public GdiplusHudOverlay(ITimerScheduler scheduler, string themeId = ThemeCatalog.DefaultThemeId)
    {
        _scheduler = scheduler;
        _themeId = ThemeCatalog.Normalize(themeId);
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.Hud.{GetHashCode():x}";

        var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
        _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        if (_gdipStarted) CreateWindow();
    }

    public void SetTheme(string themeId) => _themeId = ThemeCatalog.Normalize(themeId);

    public static (int StartIndex, int Count, int ActiveOffset) VisibleDotWindow(int current, int total)
    {
        var t = Math.Max(1, total);
        var activeIdx = Math.Clamp(current - 1, 0, t - 1);
        if (t <= MaxVisibleDots)
        {
            return (0, t, activeIdx);
        }
        var start = Math.Clamp(activeIdx - MaxVisibleDots / 2, 0, t - MaxVisibleDots);
        return (start, MaxVisibleDots, activeIdx - start);
    }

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
        _scheduler.Cancel(TimerFade);

        var s = (float)Math.Clamp(monitor.DpiScale, 0.75, 4.0);
        var label = !string.IsNullOrWhiteSpace(message) ? message!.Trim() : $"スペース {status.Current} / {status.Total}";
        var (_, shownDots, _) = VisibleDotWindow(status.Current, status.Total);

        var pad = (int)Math.Round(8 * s);
        var dotsW = ((shownDots - 1) * 18.0 + 34.0 + Math.Max(0, shownDots - 1) * 4.0) * s;
        var textW = Math.Max(110.0, label.Length * 12.5) * s;
        var wa = monitor.WorkArea;
        var maxCardW = Math.Max((int)Math.Round(168 * s), Math.Min((int)Math.Round(480 * s), wa.Width - pad * 2 - 24));
        var cardW = Math.Clamp((int)Math.Round(Math.Max(dotsW, textW) + 40 * s), (int)Math.Round(168 * s), maxCardW);
        var cardH = (int)Math.Round(HudHeight * s);
        var w = cardW + pad * 2;
        var h = cardH + pad * 2;

        if (!Render(w, h, pad, cardW, cardH, s, status, label)) return;

        _posX = wa.Left + (wa.Width - w) / 2;
        _posY = wa.Top + (int)Math.Round((wa.Height - h) * 0.80);
        PresentAlpha(255, show: true);

        _scheduler.SetOnce(TimerHold, HoldMs, () =>
        {
            _fadeAlpha = 255;
            _scheduler.SetInterval(TimerFade, FadeStepMs, FadeTick);
        });
    }

    private void FadeTick()
    {
        _fadeAlpha -= FadeAlphaStep;
        if (_fadeAlpha <= 0)
        {
            Hide();
            return;
        }
        PresentAlpha((byte)_fadeAlpha, show: false);
    }

    private void PresentAlpha(byte alpha, bool show)
    {
        if (_hwnd == 0 || _memDc == 0) return;
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            var dst = new NativeMethods.POINT(_posX, _posY);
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

    private bool Render(int w, int h, int pad, int cw, int ch, float s, SpaceStatus status, string label)
    {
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
                    DrawHud(gfx, pad, cw, ch, s, status, label);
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

    private void DrawHud(nint gfx, int pad, int cw, int ch, float s, SpaceStatus status, string label)
    {
        var theme = ThemeCatalog.Get(_themeId);
        NativeMethods.GdipSetSmoothingMode(gfx, 4);
        NativeMethods.GdipSetTextRenderingHint(gfx, 4);
        NativeMethods.GdipGraphicsClear(gfx, 0x00000000);

        var rad = HudCornerRadius * s;
        // 2 層影 + Win11 ニュートラル暗色本体（#2A2A2A / 96%）+ #484848 1px 枠
        GdiPlusHelper.DrawRoundedBox(gfx, pad - 2f * s, pad + 2f * s, cw + 4f * s, ch + 4f * s, rad + 2f * s, 0x22000000);
        GdiPlusHelper.DrawRoundedBox(gfx, pad, pad + 1f * s, cw, ch, rad, 0x34000000);
        GdiPlusHelper.DrawRoundedBox(gfx, pad, pad, cw, ch, rad, theme.HudBgArgb, theme.HudBorderArgb, 1.0f);

        // 上段: セグメントバー（最大 16 個、Active 34×5 / Inactive 18×5 / gap 4）
        var (_, shown, activeOffset) = VisibleDotWindow(status.Current, status.Total);
        var segH = 5f * s;
        var activeW = 34f * s;
        var inactiveW = 18f * s;
        var gap = 4f * s;
        var totalSegW = (shown - 1) * inactiveW + activeW + Math.Max(0, shown - 1) * gap;
        // 幅を超える場合は全体比率で収める
        var maxSegW = Math.Max(40f * s, cw - 24f * s);
        if (totalSegW > maxSegW)
        {
            var k = maxSegW / totalSegW;
            activeW *= k;
            inactiveW *= k;
            gap *= k;
            totalSegW = maxSegW;
        }
        var dx = pad + (cw - totalSegW) * 0.5f;
        var dy = pad + 13f * s;
        for (var i = 0; i < shown; i++)
        {
            var isAct = i == activeOffset;
            var sw = isAct ? activeW : inactiveW;
            GdiPlusHelper.DrawRoundedBox(gfx, dx, dy, sw, segH, segH * 0.5f,
                isAct ? theme.AccentArgb : theme.HudInactiveDotArgb);
            dx += sw + gap;
        }

        // 下段: 単一ラベル（12px Bold, #F3F3F3）
        var family = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            GdiPlusHelper.DrawText(
                gfx,
                family,
                label,
                new LayoutRect(
                    pad + (int)Math.Round(12 * s),
                    pad + (int)Math.Round(24 * s),
                    cw - (int)Math.Round(24 * s),
                    ch - (int)Math.Round(28 * s)),
                12.0f * s,
                theme.TextPrimaryArgb,
                bold: true,
                align: 1);
        }
        finally
        {
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
        }
    }

    public void Hide()
    {
        _scheduler.Cancel(TimerHold);
        _scheduler.Cancel(TimerFade);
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
        ReleaseSurface();
        if (_hwnd != 0) { NativeMethods.DestroyWindow(_hwnd); _hwnd = 0; }
        if (_classRegistered) { _classRegistered = false; NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); }
        if (_gdipStarted) { _gdipStarted = false; NativeMethods.GdiplusShutdown(_gdipToken); }
    }
}
