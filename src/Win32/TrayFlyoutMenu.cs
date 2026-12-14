using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

public sealed record TrayMenuItem(
    string Kind, // "action" | "separator"
    int CommandId = 0,
    string Label = "",
    string Shortcut = "",
    bool Danger = false);

public sealed record MenuRowLayout(TrayMenuItem Item, LayoutRect Rect);

public sealed record TrayFlyoutLayout(
    int SurfaceWidth,
    int SurfaceHeight,
    int Pad,
    double DpiScale,
    LayoutRect CardRect,
    IReadOnlyList<MenuRowLayout> Rows,
    IReadOnlyList<int> DividersY);

public readonly record struct TrayHit(string Kind, int CommandId = 0);

/// <summary>
/// Windows 11 純正コンテキストメニュー準拠トレイフライアウトの純粋レイアウト計算・ヒットテスト・画面内クランプ（Python v1.4.1 完全準拠）。
/// 幅 236px・行高 28px・角丸 8px・影余白 8px。
/// </summary>
public static class TrayFlyoutCalculator
{
    public const int MenuWidth = 236;
    public const int MenuRowHeight = 28;
    public const int MenuCornerRadius = 8;
    public const int MenuShadowPad = 8;

    private static int Px(double v, double s) => Math.Max(1, (int)Math.Round(v * s));

    public static TrayFlyoutLayout Compute(IReadOnlyList<TrayMenuItem> items, double dpiScale)
    {
        var s = Math.Clamp(dpiScale <= 0 ? 1.0 : dpiScale, 0.75, 3.0);
        var shadowPad = Px(MenuShadowPad, s);
        var cardW = Px(MenuWidth, s);
        var padX = Px(4, s);
        var padY = Px(4, s);
        var innerW = cardW - padX * 2;
        var rowH = Px(MenuRowHeight, s);
        var divGap = Px(4, s);

        var cx = shadowPad;
        var cy = shadowPad;
        var y = cy + padY;
        var rows = new List<MenuRowLayout>();
        var dividers = new List<int>();

        // 連続・先頭・末尾のセパレータを自動スキップして空でないグループ間にのみ 1px 区切り線を配置
        var hasRowBefore = false;
        var pendingSep = false;
        foreach (var item in items)
        {
            if (item.Kind == "separator")
            {
                if (hasRowBefore) pendingSep = true;
                continue;
            }
            if (item.Kind != "action") continue;

            if (pendingSep)
            {
                y += divGap;
                dividers.Add(y);
                y += 1 + divGap;
                pendingSep = false;
            }
            rows.Add(new MenuRowLayout(item, new LayoutRect(cx + padX, y, innerW, rowH)));
            y += rowH;
            hasRowBefore = true;
        }

        y += padY;
        var cardRect = new LayoutRect(cx, cy, cardW, y - cy);
        return new TrayFlyoutLayout(
            cardW + shadowPad * 2,
            cardRect.Height + shadowPad * 2,
            shadowPad,
            s,
            cardRect,
            rows,
            dividers);
    }

    public static (int X, int Y) ClampPopupPosition(int cursorX, int cursorY, TrayFlyoutLayout layout, PixelRect workArea)
    {
        var margin = Math.Max(6, (int)Math.Round(8 * layout.DpiScale));
        var cr = layout.CardRect;
        var preferX = cursorX - cr.X - cr.Width + (int)Math.Round(24 * layout.DpiScale);
        var preferY = cursorY - cr.Y - cr.Height - (int)Math.Round(8 * layout.DpiScale);

        var minX = workArea.Left - cr.X + margin;
        var maxX = workArea.Right - (cr.X + cr.Width) - margin;
        var minY = workArea.Top - cr.Y + margin;
        var maxY = workArea.Bottom - (cr.Y + cr.Height) - margin;

        int x;
        if (minX <= maxX)
        {
            x = Math.Clamp(preferX, minX, maxX);
        }
        else
        {
            x = workArea.Left;
        }

        int y;
        if (minY <= maxY)
        {
            if (preferY < minY)
            {
                preferY = cursorY - cr.Y + (int)Math.Round(8 * layout.DpiScale);
            }
            y = Math.Clamp(preferY, minY, maxY);
        }
        else
        {
            y = workArea.Top;
        }
        return (x, y);
    }

    public static TrayHit HitTest(TrayFlyoutLayout layout, int x, int y)
    {
        foreach (var row in layout.Rows)
        {
            if (row.Item.Kind == "action" && row.Rect.Contains(x, y))
            {
                return new TrayHit("action", row.Item.CommandId);
            }
        }
        return new TrayHit("none");
    }
}

/// <summary>
/// Windows 11 純正コンテキストメニュー準拠のトレイフライアウト（Python v1.4.1 完全準拠）。
/// 幅 236px・行高 28px・#2C2C2C 面・#444444 1px 枠・ホバー時は白 8% 面＋左端 3px テーマ色ピル。
/// </summary>
public sealed class Win32TrayFlyoutMenu : IDisposable
{
    private const string TimerFgWatch = "tray_flyout_fg_watch";
    private const string TimerCmdDispatch = "tray_cmd_dispatch";

    private readonly ITimerScheduler _scheduler;
    private readonly Action<int> _onCommand;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly NativeMethods.HookProc _mouseHookDelegate;
    private readonly NativeMethods.HookProc _keyHookDelegate;
    private readonly string _className;
    private nuint _gdipToken;
    private bool _gdipStarted;
    private bool _classRegistered;
    private nint _hwnd;
    private nint _mouseHook;
    private nint _keyHook;
    private nint _initialForeground;

    private nint _memDc, _bitmap, _oldBitmap, _bits;
    private int _surfW, _surfH;

    private bool _visible;
    private bool _trackingMouse;
    private bool _suppressDeactivate;
    private string _themeId;
    private double _dpiScale = 1.0;
    private int _posX, _posY;
    private TrayFlyoutLayout? _layout;
    private TrayHit _hover = new("none");
    private TrayHit _pressed = new("none");
    private int _kbdIndex = -1;
    private Action? _onClosed;

    public bool IsVisible => _visible;

    public Win32TrayFlyoutMenu(
        ITimerScheduler scheduler,
        Action<int> onCommand,
        Action<string>? _unusedOnThemeSelected = null,
        string themeId = ThemeCatalog.DefaultThemeId)
    {
        _scheduler = scheduler;
        _onCommand = onCommand;
        _themeId = ThemeCatalog.Normalize(themeId);
        _wndProcDelegate = WndProc;
        _mouseHookDelegate = MouseHookProc;
        _keyHookDelegate = KeyHookProc;
        _className = $"LiltSpace.TrayFlyout.{GetHashCode():x}";

        var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
        _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        if (_gdipStarted) CreateWindow();
    }

    public void SetTheme(string themeId)
    {
        var norm = ThemeCatalog.Normalize(themeId);
        if (string.Equals(norm, _themeId, StringComparison.OrdinalIgnoreCase)) return;
        _themeId = norm;
        if (_visible) RenderAndPresent(show: false);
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

        var ex = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace Menu", NativeMethods.WS_POPUP, -10000, -10000, 260, 280, 0, 0, hinst, 0);
        if (_hwnd != 0)
        {
            try { NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
    }

    public bool Show(
        int anchorX,
        int anchorY,
        PixelRect workArea,
        double dpiScale,
        IReadOnlyList<TrayMenuItem> items,
        string themeId,
        Action? onClosed = null)
    {
        if (!_gdipStarted || _hwnd == 0) return false;
        UnhookDismissHooks();

        _themeId = ThemeCatalog.Normalize(themeId);
        _dpiScale = Math.Clamp(dpiScale <= 0 ? 1.0 : dpiScale, 0.75, 3.0);
        _layout = TrayFlyoutCalculator.Compute(items, _dpiScale);
        _hover = new TrayHit("none");
        _pressed = new TrayHit("none");
        _kbdIndex = -1;
        _trackingMouse = false;
        _suppressDeactivate = false;
        _onClosed = onClosed;
        _initialForeground = NativeMethods.GetForegroundWindow();

        (_posX, _posY) = TrayFlyoutCalculator.ClampPopupPosition(anchorX, anchorY, _layout, workArea);
        if (!RenderAndPresent(show: true))
        {
            _layout = null;
            _onClosed = null;
            return false;
        }

        _visible = true;
        var hMod = NativeMethods.GetModuleHandleW(null);
        _mouseHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseHookDelegate, hMod, 0);
        _keyHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _keyHookDelegate, hMod, 0);
        if (_mouseHook == 0)
        {
            Hide(notifyClosed: false);
            return false;
        }

        _scheduler.SetInterval(TimerFgWatch, 120, CheckForegroundChanged);
        return true;
    }

    public void Hide(bool notifyClosed = true)
    {
        UnhookDismissHooks();
        var wasVisible = _visible;
        _visible = false;
        _hover = new TrayHit("none");
        _pressed = new TrayHit("none");
        _kbdIndex = -1;
        _trackingMouse = false;
        if (_hwnd != 0 && wasVisible)
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        }
        _layout = null;
        var closedCb = _onClosed;
        _onClosed = null;
        if (wasVisible && notifyClosed)
        {
            closedCb?.Invoke();
        }
    }

    private void DispatchActionAfterHide(int cmdId)
    {
        // コマンド選択時は onClosed（一覧フォーカス復元等）を呼ばず、キャンセル終了時のみ onClosed を通知する
        Hide(notifyClosed: false);
        _scheduler.SetOnce(TimerCmdDispatch, 15, () => _onCommand(cmdId));
    }

    private void UnhookDismissHooks()
    {
        _scheduler.Cancel(TimerFgWatch);
        if (_mouseHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
        if (_keyHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_keyHook);
            _keyHook = 0;
        }
    }

    private void CheckForegroundChanged()
    {
        if (!_visible)
        {
            _scheduler.Cancel(TimerFgWatch);
            return;
        }
        var fg = NativeMethods.GetForegroundWindow();
        if (fg != _hwnd && fg != _initialForeground)
        {
            Hide();
        }
    }

    private unsafe nint MouseHookProc(int nCode, nuint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && _visible && _layout is not null && lParam != 0)
            {
                var msg = (uint)wParam;
                if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN)
                {
                    var info = *(NativeMethods.MSLLHOOKSTRUCT*)lParam;
                    var card = _layout.CardRect;
                    var lx = info.pt.X - _posX;
                    var ly = info.pt.Y - _posY;
                    if (!card.Contains(lx, ly) && _hwnd != 0)
                    {
                        // 低レベルフック内での重い処理を避け WM_CLOSE 経由で即座に閉じる
                        NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_CLOSE, 0, 0);
                    }
                }
            }
        }
        catch { }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private unsafe nint KeyHookProc(int nCode, nuint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && _visible && lParam != 0 && ((uint)wParam == NativeMethods.WM_KEYDOWN || (uint)wParam == NativeMethods.WM_SYSKEYDOWN))
            {
                var info = *(NativeMethods.KBDLLHOOKSTRUCT*)lParam;
                var vk = (int)info.vkCode;
                if (vk is NativeMethods.VK_ESCAPE or NativeMethods.VK_UP or NativeMethods.VK_DOWN or NativeMethods.VK_RETURN)
                {
                    // WH_KEYBOARD_LL 内での同期 GDI+ 描画を避け、PostMessageW で WndProc へ委譲する
                    if (_hwnd != 0)
                    {
                        NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_KEYDOWN, (nuint)vk, 0);
                    }
                    return 1;
                }
            }
        }
        catch { }
        return NativeMethods.CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    private bool RenderAndPresent(bool show)
    {
        if (_hwnd == 0 || _layout is null) return false;
        EnsureSurface(_layout.SurfaceWidth, _layout.SurfaceHeight);
        if (_memDc == 0 || _bits == 0) return false;

        var theme = ThemeCatalog.Get(_themeId);
        var s = (float)_layout.DpiScale;
        var cr = _layout.CardRect;
        var rad = TrayFlyoutCalculator.MenuCornerRadius * s;

        if (NativeMethods.GdipCreateBitmapFromScan0(_surfW, _surfH, _surfW * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, _bits, out var gBmp) != 0 || gBmp == 0)
        {
            return false;
        }
        nint g = 0;
        var fam = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            if (NativeMethods.GdipGetImageGraphicsContext(gBmp, out g) != 0 || g == 0) return false;
            NativeMethods.GdipSetSmoothingMode(g, 4);
            NativeMethods.GdipSetTextRenderingHint(g, 4); // AntiAlias（ULW_ALPHA 向け alpha=0 破損防止）
            NativeMethods.GdipGraphicsClear(g, 0x00000000);

            // 柔らかいドロップシャドウ + ニュートラル本体（角丸 8px・1px 枠）
            GdiPlusHelper.DrawRoundedBox(g, cr.X - 2f * s, cr.Y + 2f * s, cr.Width + 4f * s, cr.Height + 4f * s, rad + 2f * s, 0x26000000);
            GdiPlusHelper.DrawRoundedBox(g, cr.X, cr.Y + 1f * s, cr.Width, cr.Height, rad, 0x30000000);
            GdiPlusHelper.DrawRoundedBox(g, cr, rad, ThemeCatalog.SurfaceMenuArgb, ThemeCatalog.MenuBorderArgb, 1f);

            // 区切り線（1px ヘアライン）
            foreach (var dy in _layout.DividersY)
            {
                GdiPlusHelper.DrawRoundedBox(g, cr.X + 1f, dy, cr.Width - 2f, 1f, 0f, ThemeCatalog.HairlineArgb);
            }

            // ホバー行: 白 8% の面＋左端 3px のテーマ色ピル（危険操作は落ち着いた赤）
            for (var i = 0; i < _layout.Rows.Count; i++)
            {
                var row = _layout.Rows[i];
                var isHot = (_hover.Kind == "action" && _hover.CommandId == row.Item.CommandId) || i == _kbdIndex;
                if (!isHot) continue;

                var r = row.Rect;
                GdiPlusHelper.DrawRoundedBox(g, r, 4f * s, row.Item.Danger ? ThemeCatalog.DangerHoverArgb : ThemeCatalog.HoverWashArgb);
                var pillH = r.Height * 0.5f;
                GdiPlusHelper.DrawRoundedBox(g, r.X, r.Y + (r.Height - pillH) * 0.5f, 3f * s, pillH, 1.5f * s,
                    row.Item.Danger ? theme.DangerArgb : theme.AccentArgb);
            }

            // テキスト（アイコン・ヘッダーなしの純正構成）
            var padL = (int)Math.Round(12 * s);
            var padR = (int)Math.Round(10 * s);
            foreach (var row in _layout.Rows)
            {
                var it = row.Item;
                var r = row.Rect;
                var textCol = it.Danger ? theme.DangerArgb : theme.TextPrimaryArgb;
                if (!string.IsNullOrEmpty(it.Shortcut))
                {
                    var scW = (int)Math.Round(64 * s);
                    var lblW = Math.Max(40, r.Width - padL - padR - scW - (int)Math.Round(4 * s));
                    GdiPlusHelper.DrawText(g, fam, it.Label, new LayoutRect(r.X + padL, r.Y, lblW, r.Height), 12.0f * s, textCol);
                    GdiPlusHelper.DrawText(g, fam, it.Shortcut, new LayoutRect(r.Right - padR - scW, r.Y, scW, r.Height),
                        10.5f * s, theme.TextSecondaryArgb, align: 2);
                }
                else
                {
                    GdiPlusHelper.DrawText(g, fam, it.Label, new LayoutRect(r.X + padL, r.Y, Math.Max(40, r.Width - padL - padR), r.Height),
                        12.0f * s, textCol);
                }
            }
        }
        finally
        {
            if (fam != 0) NativeMethods.GdipDeleteFontFamily(fam);
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            NativeMethods.GdipDisposeImage(gBmp);
        }

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return false;
        try
        {
            var dst = new NativeMethods.POINT(_posX, _posY);
            var sz = new NativeMethods.SIZE(_surfW, _surfH);
            var src = new NativeMethods.POINT(0, 0);
            var blend = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, 255, NativeMethods.AC_SRC_ALPHA);
            var updated = NativeMethods.UpdateLayeredWindow(_hwnd, sdc, ref dst, ref sz, _memDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
            if (!updated) return false;
            if (show)
            {
                if (!NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, _posX, _posY, _surfW, _surfH,
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW))
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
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
        if (msg == NativeMethods.WM_DESTROY)
        {
            _visible = false;
            _layout = null;
            _hwnd = 0;
            return 0;
        }

        if (msg == NativeMethods.WM_CLOSE)
        {
            Hide();
            return 0;
        }

        if (msg == NativeMethods.WM_ACTIVATE)
        {
            if (((int)wParam & 0xFFFF) == 0 && _visible && !_suppressDeactivate)
            {
                Hide();
            }
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (msg == NativeMethods.WM_SETCURSOR && (lParam & 0xFFFF) == NativeMethods.HTCLIENT)
        {
            var hand = _hover.Kind != "none";
            NativeMethods.SetCursor(NativeMethods.LoadCursorW(0, new nint(hand ? NativeMethods.IDC_HAND : NativeMethods.IDC_ARROW)));
            return 1;
        }

        if (msg == NativeMethods.WM_MOUSEMOVE && _layout is not null)
        {
            if (!_trackingMouse)
            {
                var tme = new NativeMethods.TRACKMOUSEEVENT
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                    dwFlags = NativeMethods.TME_LEAVE,
                    hwndTrack = _hwnd,
                };
                if (NativeMethods.TrackMouseEvent(ref tme)) _trackingMouse = true;
            }
            var hit = TrayFlyoutCalculator.HitTest(_layout, NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            if (hit != _hover)
            {
                _hover = hit;
                _kbdIndex = -1;
                if (hit.Kind == "action")
                {
                    for (var i = 0; i < _layout.Rows.Count; i++)
                    {
                        if (_layout.Rows[i].Item.CommandId == hit.CommandId)
                        {
                            _kbdIndex = i;
                            break;
                        }
                    }
                }
                RenderAndPresent(show: false);
            }
            return 0;
        }

        if (msg == NativeMethods.WM_MOUSELEAVE)
        {
            _trackingMouse = false;
            _kbdIndex = -1;
            if (_hover.Kind != "none")
            {
                _hover = new TrayHit("none");
                RenderAndPresent(show: false);
            }
            return 0;
        }

        if (msg == NativeMethods.WM_LBUTTONDOWN && _layout is not null)
        {
            _pressed = TrayFlyoutCalculator.HitTest(_layout, NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            return 0;
        }

        if (msg == NativeMethods.WM_LBUTTONUP && _layout is not null)
        {
            var released = TrayFlyoutCalculator.HitTest(_layout, NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            var pressed = _pressed;
            _pressed = new TrayHit("none");

            if (pressed.Kind == "action" && released == pressed)
            {
                DispatchActionAfterHide(released.CommandId);
            }
            return 0;
        }

        if (msg == NativeMethods.WM_KEYDOWN)
        {
            HandleKeyDown((int)wParam);
            return 0;
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleKeyDown(int vk)
    {
        if (!_visible || _layout is null) return;
        if (vk == NativeMethods.VK_ESCAPE)
        {
            Hide();
            return;
        }
        var rows = _layout.Rows;
        if (rows.Count == 0) return;

        if (vk == NativeMethods.VK_DOWN)
        {
            _kbdIndex = (_kbdIndex + 1) % rows.Count;
            _hover = new TrayHit("action", rows[_kbdIndex].Item.CommandId);
            RenderAndPresent(show: false);
        }
        else if (vk == NativeMethods.VK_UP)
        {
            _kbdIndex = _kbdIndex <= 0 ? rows.Count - 1 : _kbdIndex - 1;
            _hover = new TrayHit("action", rows[_kbdIndex].Item.CommandId);
            RenderAndPresent(show: false);
        }
        else if (vk == NativeMethods.VK_RETURN && _kbdIndex >= 0 && _kbdIndex < rows.Count)
        {
            DispatchActionAfterHide(rows[_kbdIndex].Item.CommandId);
        }
    }

    public void Dispose()
    {
        Hide(notifyClosed: false);
        FreeSurface();
        if (_hwnd != 0) { NativeMethods.DestroyWindow(_hwnd); _hwnd = 0; }
        if (_classRegistered) { NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); _classRegistered = false; }
        if (_gdipStarted) { NativeMethods.GdiplusShutdown(_gdipToken); _gdipStarted = false; }
    }
}
