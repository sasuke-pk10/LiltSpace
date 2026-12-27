using System.Diagnostics;
using System.Runtime.InteropServices;
using LiltSpace.Core.Tutorial;

namespace LiltSpace.Win32;

/// <summary>案内のカードを、スペースの切り替えや一覧など画面を覆う表示より手前に保つ。</summary>
internal static class FrontCard
{
    private static nint _hwnd;

    /// <param name="hwnd">出ているカード。出ていなければ 0。</param>
    public static void Set(nint hwnd) => Volatile.Write(ref _hwnd, hwnd);

    /// <summary>画面を覆うウィンドウのメッセージ処理から呼ぶ。クリックや前面化で重なり順が変わるときも、カードのすぐ下に収める。</summary>
    public static unsafe void StayBehind(uint msg, nint lParam)
    {
        if (msg != NativeMethods.WM_WINDOWPOSCHANGING || lParam == 0) return;
        var card = Volatile.Read(ref _hwnd);
        var pos = (NativeMethods.WINDOWPOS*)lParam;
        if (card != 0 && (pos->flags & NativeMethods.SWP_NOZORDER) == 0) pos->hwndInsertAfter = card;
    }
}

/// <summary>はじめての案内のカード。ボタンを押しても、前面のウィンドウは変わらない。</summary>
public sealed class TutorialCard : IDisposable
{
    private const int FadeMs = 200;
    private const double RiseDip = 8;
    private const int MinFrameMs = 12;

    /// <summary>放置されたら、しばらくして絵を止める。</summary>
    private const int RestAfterMs = 60_000;
    private const string ClockKey = "tutorial_card";
    private const uint BodyArgb = 0xFFC9CACD, KeyEdgeArgb = 0xFF505050, ButtonEdgeArgb = 0xFF4A4A4A;
    private const uint DoneArgb = 0xFF4AC482, DoneMarkArgb = 0xFF0B1828, ProgressPastArgb = 0x99FFFFFF, ProgressAheadArgb = 0x42FFFFFF;

    private readonly Action<TutorialCommand> _onCommand;
    private readonly Func<bool> _isBusy;
    private readonly Func<int, bool> _isKeyDown;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;
    private readonly VsyncFrameClock _clock;
    private readonly nuint _gdipToken;
    private readonly bool _gdipStarted;
    private bool _classRegistered;
    private nint _hwnd;
    private string _themeId;

    private nint _memDc, _dib, _oldDib, _bits, _image, _graphics;
    private int _surfW, _surfH;

    private bool _visible, _leaving;
    private string _monitorId = "";
    private TutorialCardContent? _content;
    private TutorialCardLayout? _layout;
    private int _pad, _posX, _posY;
    private double _opacity;
    private bool _animate;
    private long _shownAt, _fadeStartedAt, _lastFrameAt;
    private bool[] _held = [];
    private bool _trackingMouse;
    private int _mouseX, _mouseY;
    private TutorialCommand? _hover, _pressed;

    /// <param name="onCommand">ボタンが押されたときに呼ぶ。</param>
    /// <param name="isBusy">スペースの切り替えなど、なめらかさを優先したい表示が動いている間は true。</param>
    /// <param name="isKeyDown">仮想キーが、いま押されているか。</param>
    public TutorialCard(ITimerScheduler scheduler, Action<TutorialCommand> onCommand, Func<bool> isBusy, Func<int, bool> isKeyDown, string themeId)
    {
        _onCommand = onCommand;
        _isBusy = isBusy;
        _isKeyDown = isKeyDown;
        _themeId = ThemeCatalog.Normalize(themeId);
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.Tutorial.{GetHashCode():x}";
        _clock = new VsyncFrameClock(scheduler);
        var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
        _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        if (_gdipStarted) CreateWindow();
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
        const uint ex = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace Guide", NativeMethods.WS_POPUP, -10000, -10000, 364, 340, 0, 0, hinst, 0);
        if (_hwnd != 0)
        {
            // 切り替えのアニメーション用に撮る画面へ写り込ませない
            try { NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
    }

    public bool Show(TutorialView view, MonitorInfo monitor)
    {
        if (!_gdipStarted || _hwnd == 0) return false;
        var content = TutorialCardContent.From(view);
        if (ComputeLayout(content, monitor) is not { } layout) return false;

        var newScene = _content?.Step != content.Step;
        var stays = _visible && !_leaving && _monitorId == monitor.Id && _layout?.Centered == layout.Centered;
        (_content, _layout, _monitorId) = (content, layout, monitor.Id);
        _pad = SoftShadow.Extent(SoftShadow.Card, layout.Scale);
        var (x, y) = layout.Place(monitor.WorkArea);
        (_posX, _posY) = (x - _pad, y - _pad);
        _pressed = null;
        _hover = _trackingMouse && stays ? layout.HitTest(content, _mouseX, _mouseY) : null;
        _held = ReadHeldKeys(content);
        _animate = Motion.IsEnabled();
        var now = Stopwatch.GetTimestamp();
        if (newScene || !stays) _shownAt = now;
        if (!Render(now))
        {
            Hide(immediately: true);
            return false;
        }

        if (!stays)
        {
            _opacity = _animate ? 0 : 1;
            _fadeStartedAt = now;
        }
        _leaving = false;
        _visible = true;
        FrontCard.Set(_hwnd);
        Present(raise: true);
        _clock.Subscribe(ClockKey, OnFrame, defersWork: false);
        return true;
    }

    public void SetTheme(string themeId)
    {
        _themeId = ThemeCatalog.Normalize(themeId);
        if (_visible && Render(Stopwatch.GetTimestamp())) Present(raise: false);
    }

    public void Hide(bool immediately = false)
    {
        if (!_visible) return;
        _pressed = _hover = null;
        if (!immediately && _animate)
        {
            if (_leaving) return;
            _leaving = true;
            _fadeStartedAt = Stopwatch.GetTimestamp();
            _clock.Subscribe(ClockKey, OnFrame, defersWork: false);
            return;
        }
        _visible = _leaving = _trackingMouse = false;
        _content = null;
        FrontCard.Set(0);
        _clock.Unsubscribe(ClockKey);
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        FreeSurface();
    }

    private static double MsBetween(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    private bool OnFrame(long now)
    {
        if (!_visible || _content is null || _layout is null) return false;
        if (MsBetween(_lastFrameAt, now) < MinFrameMs) return true;
        _lastFrameAt = now;

        var changed = false;
        if (_leaving)
        {
            _opacity = 1 - MsBetween(_fadeStartedAt, now) / FadeMs;
            if (_opacity <= 0)
            {
                Hide(immediately: true);
                return false;
            }
            changed = true;
        }
        else if (_opacity < 1)
        {
            _opacity = Motion.Enter(MsBetween(_fadeStartedAt, now) / FadeMs);
            changed = true;
        }

        var resting = MsBetween(_shownAt, now) > RestAfterMs;
        if (!_isBusy())
        {
            var held = ReadHeldKeys(_content);
            if (!held.AsSpan().SequenceEqual(_held))
            {
                _held = held;
                changed |= Render(now);
            }
            else if (_layout.Scene is not null && _animate)
            {
                DrawScene(now);
                changed = true;
            }
        }
        if (changed) Present(raise: false);
        return !resting || _opacity < 1;
    }

    /// <summary>カードに出しているキーが、いま押されているか。</summary>
    private bool[] ReadHeldKeys(TutorialCardContent content) =>
        content.Keys.Select(k => k.VirtualKeys.Any(_isKeyDown)).ToArray();

    private static TutorialCardLayout? ComputeLayout(TutorialCardContent content, MonitorInfo monitor)
    {
        var dc = NativeMethods.GetDC(0);
        if (dc == 0) return null;
        nint g = 0;
        var family = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            if (NativeMethods.GdipCreateFromHDC(dc, out g) != 0 || g == 0) return null;
            NativeMethods.GdipSetTextRenderingHint(g, GdiPlusHelper.TextOnOpaque);
            return TutorialCardLayout.Fit(content, Math.Clamp(monitor.DpiScale, 0.75, 4.0), monitor.WorkArea,
                (text, size, bold) => GdiPlusHelper.MeasureText(g, family, text, (float)size, bold));
        }
        finally
        {
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
            NativeMethods.ReleaseDC(0, dc);
        }
    }

    private bool Render(long now)
    {
        if (_content is not { } content || _layout is not { } layout || !EnsureSurface(layout.Width + _pad * 2, layout.Height + _pad * 2)) return false;
        var theme = ThemeCatalog.Get(_themeId);
        var s = (float)layout.Scale;
        var radius = (float)(TutorialCardLayout.CornerRadius * layout.Scale);
        var card = new LayoutRect(_pad, _pad, layout.Width, layout.Height);
        var g = _graphics;

        NativeMethods.GdipGraphicsClear(g, 0x00000000);
        NativeMethods.GdipFlush(g, NativeMethods.FlushIntentionSync);
        SoftShadow.Paint(_bits, _surfW, _surfH, card, radius, SoftShadow.Card, layout.Scale);
        GdiPlusHelper.DrawRoundedBox(g, card, radius, ThemeCatalog.SurfaceCardArgb);
        if (layout.Scene is { } scene) GdiPlusHelper.FillTopRounded(g, card.X, card.Y, scene.Width, scene.Height, radius, ThemeCatalog.SurfaceCanvasArgb);
        GdiPlusHelper.DrawRoundedBox(g, card.X + 0.5f, card.Y + 0.5f, card.Width - 1f, card.Height - 1f, radius - 0.5f, 0, ThemeCatalog.MenuBorderArgb, 1f);

        var family = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            var small = (float)(TutorialCardLayout.SmallFontSize * layout.Scale);
            Text(content.Title, layout.Title, (float)layout.TitleFontSize, theme.TextPrimaryArgb, bold: true);
            for (var i = 0; i < layout.Body.Count; i++) Text(content.Body[i], layout.Body[i], (float)layout.BodyFontSize, BodyArgb);
            for (var i = 0; i < layout.Shortcuts.Count; i++)
            {
                var row = At(layout.Shortcuts[i]);
                GdiPlusHelper.DrawRoundedBox(g, row.X, row.Y, row.Width, 1f, 0f, ThemeCatalog.HairlineArgb);
                Text(content.Shortcuts[i].Label, layout.Shortcuts[i], small, BodyArgb);
                Text(content.Shortcuts[i].Keys, layout.Shortcuts[i], small, theme.TextSecondaryArgb, align: 2);
            }
            for (var i = 0; i < layout.Keys.Count; i++) DrawKey(content.Keys[i].Label, At(layout.Keys[i]), content.KeysUnavailable, i < _held.Length && _held[i]);
            if (layout.Done is { } done) DrawDone(content.DoneText!, At(done));
            for (var i = 0; i < layout.Progress.Count; i++)
            {
                var bar = At(layout.Progress[i]);
                GdiPlusHelper.DrawRoundedBox(g, bar, bar.Width / 2f,
                    i == content.StepIndex ? ThemeCatalog.LogoBarArgb(theme, i) : i < content.StepIndex ? ProgressPastArgb : ProgressAheadArgb);
            }
            for (var i = 0; i < layout.Buttons.Count; i++) DrawButton(content.Buttons[i], At(layout.Buttons[i]));

            void Text(string text, LayoutRect rect, float size, uint argb, bool bold = false, int align = 0)
            {
                // GDI+ は文字の左右に余白を取る。キーやボタンの端とそろうよう、その分だけ外へ広げる
                var bleed = (int)Math.Round(size / 6);
                var at = At(rect);
                GdiPlusHelper.DrawText(g, family, text, new LayoutRect(at.X - bleed, at.Y, at.Width + bleed * 2, at.Height), size, argb, bold, align);
            }

            void DrawKey(string label, LayoutRect r, bool unavailable, bool held)
            {
                if (held)
                {
                    GdiPlusHelper.DrawRoundedBox(g, r.X, r.Y + s, r.Width, r.Height - s, 6f * s, theme.AccentArgb);
                    GdiPlusHelper.DrawText(g, family, label, new LayoutRect(r.X, r.Y + (int)Math.Round(s), r.Width, r.Height - (int)Math.Round(s)), small, theme.AccentFgArgb, bold: true, align: 1);
                    return;
                }
                GdiPlusHelper.DrawRoundedBox(g, r, 6f * s, unavailable ? ThemeCatalog.HairlineArgb : KeyEdgeArgb);
                GdiPlusHelper.DrawRoundedBox(g, r.X + s, r.Y + s, r.Width - 2f * s, r.Height - 4f * s, 5f * s, unavailable ? ThemeCatalog.SurfaceCardArgb : ThemeCatalog.SurfaceButtonArgb);
                GdiPlusHelper.DrawText(g, family, label, new LayoutRect(r.X, r.Y, r.Width, r.Height - (int)Math.Round(2 * s)), small,
                    unavailable ? theme.TextSecondaryArgb : theme.TextPrimaryArgb, bold: true, align: 1);
            }

            void DrawDone(string text, LayoutRect r)
            {
                float size = 20f * s, top = r.Y + (r.Height - size) / 2f, pen = 2.1f * s;
                GdiPlusHelper.DrawRoundedBox(g, r.X, top, size, size, size / 2f, DoneArgb);
                float midX = r.X + 8.6f * s, midY = top + 13.3f * s;
                GdiPlusHelper.DrawLine(g, r.X + 5.6f * s, top + 10.3f * s, midX, midY, DoneMarkArgb, pen);
                GdiPlusHelper.DrawLine(g, midX, midY, r.X + 14.4f * s, top + 7.1f * s, DoneMarkArgb, pen);
                GdiPlusHelper.DrawRoundedBox(g, midX - pen / 2f, midY - pen / 2f, pen, pen, pen / 2f, DoneMarkArgb);
                var left = (int)Math.Round(size + 6 * s);
                GdiPlusHelper.DrawText(g, family, text, new LayoutRect(r.X + left, r.Y, r.Width - left, r.Height), 14f * s, theme.TextPrimaryArgb);
            }

            void DrawButton(TutorialButton button, LayoutRect r)
            {
                var hot = _hover == button.Command && (_pressed is null || _pressed == button.Command);
                var (fill, edge, text) = button.Style switch
                {
                    TutorialButtonStyle.Primary => (hot ? theme.AccentBrightArgb : theme.AccentArgb, 0u, theme.AccentFgArgb),
                    TutorialButtonStyle.Normal => (hot ? ThemeCatalog.SurfaceButtonHoverArgb : ThemeCatalog.SurfaceButtonArgb, ButtonEdgeArgb, theme.TextPrimaryArgb),
                    _ => (hot ? ThemeCatalog.HoverWashArgb : 0u, 0u, hot ? theme.TextPrimaryArgb : theme.TextSecondaryArgb),
                };
                GdiPlusHelper.DrawRoundedBox(g, r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f, 6f * s, fill, edge);
                GdiPlusHelper.DrawText(g, family, button.Label, r, small, text, bold: button.Style == TutorialButtonStyle.Primary, align: 1);
            }
        }
        finally
        {
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
        }
        DrawScene(now);
        return true;
    }

    private LayoutRect At(LayoutRect r) => new(r.X + _pad, r.Y + _pad, r.Width, r.Height);

    private void DrawScene(long now)
    {
        if (_layout?.Scene is not { } scene || _content is null) return;
        var elapsed = MsBetween(_shownAt, now);
        // 出した直後にスライドで絵が止まっても空のままにならないよう、見えている時刻から始める
        var time = _animate && elapsed <= RestAfterMs ? (elapsed / TutorialScenes.LoopMs + TutorialScenes.Appeared) % 1 : TutorialScenes.Still;
        TutorialScenes.Draw(_graphics, _content.Step, time, At(scene), _layout.Scale, ThemeCatalog.Get(_themeId));
    }

    private void Present(bool raise)
    {
        if (_hwnd == 0 || _memDc == 0 || _layout is null) return;
        NativeMethods.GdipFlush(_graphics, NativeMethods.FlushIntentionSync);
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            var rise = _leaving ? 0 : (int)Math.Round(RiseDip * _layout.Scale * (1 - _opacity));
            var dst = new NativeMethods.POINT(_posX, _posY + rise);
            var size = new NativeMethods.SIZE(_surfW, _surfH);
            var src = new NativeMethods.POINT(0, 0);
            var blend = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, (byte)Math.Round(255 * Math.Clamp(_opacity, 0, 1)), NativeMethods.AC_SRC_ALPHA);
            NativeMethods.UpdateLayeredWindow(_hwnd, sdc, ref dst, ref size, _memDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
        if (raise)
        {
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }
    }

    private bool EnsureSurface(int w, int h)
    {
        if (_graphics != 0 && _surfW == w && _surfH == h) return true;
        FreeSurface();
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return false;
        try
        {
            _memDc = NativeMethods.CreateCompatibleDC(sdc);
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
            if (_memDc != 0) _dib = NativeMethods.CreateDIBSection(_memDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _bits, 0, 0);
            if (_dib != 0) _oldDib = NativeMethods.SelectObject(_memDc, _dib);
            (_surfW, _surfH) = (w, h);
            if (_oldDib == 0 ||
                NativeMethods.GdipCreateBitmapFromScan0(w, h, w * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, _bits, out _image) != 0 ||
                NativeMethods.GdipGetImageGraphicsContext(_image, out _graphics) != 0)
            {
                FreeSurface();
                return false;
            }
            NativeMethods.GdipSetSmoothingMode(_graphics, 4);
            NativeMethods.GdipSetPixelOffsetMode(_graphics, 4);
            NativeMethods.GdipSetTextRenderingHint(_graphics, GdiPlusHelper.TextOnOpaque);
            return true;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private void FreeSurface()
    {
        if (_graphics != 0) NativeMethods.GdipDeleteGraphics(_graphics);
        if (_image != 0) NativeMethods.GdipDisposeImage(_image);
        if (_memDc != 0 && _oldDib != 0) NativeMethods.SelectObject(_memDc, _oldDib);
        if (_dib != 0) NativeMethods.DeleteObject(_dib);
        if (_memDc != 0) NativeMethods.DeleteDC(_memDc);
        _graphics = _image = _memDc = _dib = _oldDib = _bits = 0;
        _surfW = _surfH = 0;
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
        switch (msg)
        {
            case NativeMethods.WM_DESTROY:
                _hwnd = 0;
                return 0;
            case NativeMethods.WM_MOUSEACTIVATE:
                return NativeMethods.MA_NOACTIVATE;
            case NativeMethods.WM_SETCURSOR when (lParam & 0xFFFF) == NativeMethods.HTCLIENT:
                NativeMethods.SetCursor(NativeMethods.LoadCursorW(0, new nint(_hover is null ? NativeMethods.IDC_ARROW : NativeMethods.IDC_HAND)));
                return 1;
            case NativeMethods.WM_MOUSEMOVE:
                TrackMouse(lParam);
                return 0;
            case NativeMethods.WM_MOUSELEAVE:
                _trackingMouse = false;
                SetHover(null);
                return 0;
            case NativeMethods.WM_LBUTTONDOWN:
                TrackMouse(lParam);
                _pressed = _hover;
                return 0;
            case NativeMethods.WM_LBUTTONUP:
                TrackMouse(lParam);
                var command = _pressed is not null && _pressed == _hover ? _pressed : null;
                _pressed = null;
                if (command is { } c && !_leaving) _onCommand(c);
                return 0;
            default:
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void TrackMouse(nint lParam)
    {
        if (_content is null || _layout is null) return;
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
        (_mouseX, _mouseY) = (NativeMethods.SignedLoWord(lParam) - _pad, NativeMethods.SignedHiWord(lParam) - _pad);
        SetHover(_leaving ? null : _layout.HitTest(_content, _mouseX, _mouseY));
    }

    private void SetHover(TutorialCommand? hover)
    {
        if (_hover == hover) return;
        _hover = hover;
        if (_visible && Render(Stopwatch.GetTimestamp())) Present(raise: false);
    }

    public void Dispose()
    {
        Hide(immediately: true);
        _clock.Dispose();
        FreeSurface();
        if (_hwnd != 0) NativeMethods.DestroyWindow(_hwnd);
        _hwnd = 0;
        if (_classRegistered) NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null));
        _classRegistered = false;
        if (_gdipStarted) NativeMethods.GdiplusShutdown(_gdipToken);
    }
}
