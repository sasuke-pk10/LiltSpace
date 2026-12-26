using System.Runtime.InteropServices;
using LiltSpace.Core.Settings;

namespace LiltSpace.Win32;

public sealed class SettingsWindowCallbacks
{
    public Action<string>? OnSelectTheme { get; set; }
    public Action<bool>? OnSetStartup { get; set; }
    public Action<bool>? OnSetRestoreLayout { get; set; }
    public Action<string>? OnSetTargetMonitorMode { get; set; }
    public Action<string>? OnSetHideMode { get; set; }
    public Action<int>? OnSetTouchpadSwipeFingers { get; set; }
    public Action<string>? OnSetTouchpadSwipeTravel { get; set; }
    public Action? OnOpenTouchpadSettings { get; set; }
    public Func<HotkeyAction, Hotkey, (bool Ok, string? Error)>? OnChangeHotkey { get; set; }
    public Action? OnResetHotkeys { get; set; }
    public Action? OnOpenSettingsFolder { get; set; }
    public Action? OnRestartApp { get; set; }
    public Action? OnCheckUpdates { get; set; }
    public Action? OnApplyUpdate { get; set; }
    public Action<bool>? OnSetAutoUpdate { get; set; }
    public Action<int>? OnSetAutoUpdateInterval { get; set; }
}

public sealed record SettingsThemeCard(string ThemeId, string DisplayName, LayoutRect Rect);
public sealed record SettingsHotkeyRow(HotkeyAction Action, string Label, LayoutRect RowRect, LayoutRect PillRect);
public sealed record SettingsIntervalPill(int Hours, string Label, LayoutRect Rect);
public sealed record SettingsSwipeFingersPill(int Fingers, string Label, LayoutRect Rect);
public sealed record SettingsSwipeTravelPill(string Travel, string Label, LayoutRect Rect);

public sealed record SettingsWindowLayout(
    int Width,
    int Height,
    double DpiScale,
    LayoutRect HeaderRect,
    LayoutRect UpdateBtnRect,
    LayoutRect ThemeTitleRect,
    IReadOnlyList<SettingsThemeCard> ThemeCards,
    LayoutRect GeneralTitleRect,
    IReadOnlyList<LayoutRect> GeneralCards,
    LayoutRect StartupToggleRect,
    LayoutRect RestoreToggleRect,
    LayoutRect AutoUpdateToggleRect,
    IReadOnlyList<SettingsIntervalPill> AutoUpdateIntervalPills,
    LayoutRect MonitorCursorPillRect,
    LayoutRect MonitorActivePillRect,
    LayoutRect HideModeMinimizePillRect,
    LayoutRect HideModeHidePillRect,
    IReadOnlyList<SettingsSwipeFingersPill> SwipeFingersPills,
    LayoutRect SwipeTravelLabelRect,
    IReadOnlyList<SettingsSwipeTravelPill> SwipeTravelPills,
    LayoutRect TouchpadSettingsBtnRect,
    LayoutRect HotkeyTitleRect,
    IReadOnlyList<SettingsHotkeyRow> HotkeyRows,
    LayoutRect StatusRect,
    LayoutRect ResetHotkeysBtnRect,
    LayoutRect OpenFolderBtnRect,
    LayoutRect RestartBtnRect,
    LayoutRect CloseBtnRect);

public readonly record struct SettingsHit(string Kind, string Value = "", HotkeyAction Action = HotkeyAction.SwitchLeft);

/// <summary>
/// Windows 11 ダーク Fluent 調ネイティブ設定ウィンドウの純粋レイアウト計算・ヒットテスト（Python v1.4.1 完全準拠）。
/// </summary>
public static class SettingsWindowCalculator
{
    public const int BaseWidth = 620;
    public const int ThemeCols = 3;
    public const int GeneralCardCount = 6;
    private const int TouchpadCardIndex = 4;
    public const double MinLayoutScale = 0.6;

    public static readonly IReadOnlyList<(int Hours, string Label, int WidthPx)> AutoUpdateIntervalOptions =
    [
        (1, "1時間", 48),
        (6, "6時間", 48),
        (24, "24時間", 56),
    ];

    public static readonly IReadOnlyList<(int Fingers, string Label)> SwipeFingersOptions = [(0, "オフ"), (3, "3本指"), (4, "4本指")];

    public static readonly IReadOnlyList<(string Travel, string Label)> SwipeTravelOptions =
    [
        (AppSettings.SwipeTravelShort, "少なめ"),
        (AppSettings.SwipeTravelStandard, "標準"),
        (AppSettings.SwipeTravelLong, "大きめ"),
    ];

    /// <summary>Windows 標準のスワイプは止められず同時に動くので、オンの間はその切り方を案内する。</summary>
    public static string BuildTouchpadDescription(int fingers) => fingers == 0
        ? "指の動きに合わせて隣のスペースへ動きます"
        : $"Windows の{fingers}本指の左右スワイプは「何もしない」にしてください";

    /// <summary>開いた Windows の設定で、どこを変えればよいか。左右だけの項目は、最初の画面にはない。</summary>
    public static string BuildTouchpadGuide(int fingers) =>
        $"「高度なジェスチャ」で、{(fingers == 0 ? "使う本数" : $"{fingers}本指")}の左方向・右方向のスワイプを「何もしない」にしてください";

    public static string BuildAutoUpdateDescription(AutoUpdateSettings au, DateTimeOffset? lastCheckedAt, string? unavailable)
    {
        if (unavailable is not null) return "この版では自動で更新を確認しません";
        if (!au.Enabled) return "自動で更新を確認しません（手動で確認できます）";
        var hours = Math.Clamp(au.IntervalHours, 1, AutoUpdateSettings.MaxIntervalHours);
        if (lastCheckedAt is { } ts)
        {
            return $"{hours}時間ごとに確認 · 最終確認 {ts.ToLocalTime():HH:mm}";
        }
        return $"{hours}時間ごとに確認して準備します";
    }

    public static readonly IReadOnlyList<(HotkeyAction Action, string Label)> HotkeyDefinitions =
    [
        (HotkeyAction.SwitchLeft, "左のスペースへ切替"),
        (HotkeyAction.SwitchRight, "右のスペースへ切替"),
        (HotkeyAction.MoveWindowLeft, "ウィンドウを左のスペースへ移動"),
        (HotkeyAction.MoveWindowRight, "ウィンドウを右のスペースへ移動"),
        (HotkeyAction.ToggleMissionControl, "スペース一覧を開く / 閉じる"),
        (HotkeyAction.AddSpace, "スペースを追加"),
        (HotkeyAction.RemoveSpace, "現在のスペースを削除"),
    ];

    private static int Px(double v, double s) => Math.Max(1, (int)Math.Round(v * s));

    public static SettingsWindowLayout Compute(double dpiScale)
    {
        var s = Math.Clamp(dpiScale <= 0 ? 1.0 : dpiScale, MinLayoutScale, 3.0);
        var w = Px(BaseWidth, s);
        var padX = Px(24, s);
        var contentW = w - padX * 2;
        var titleH = Px(20, s);
        var titleGap = Px(8, s);

        var headerRect = new LayoutRect(padX, Px(12, s), contentW, Px(42, s));
        var updateBtnW = Px(132, s);
        var updateBtnH = Px(30, s);
        var updateBtn = new LayoutRect(headerRect.Right - updateBtnW, headerRect.Y + (headerRect.Height - updateBtnH) / 2, updateBtnW, updateBtnH);

        // セクション 1: カラーテーマ（3 列 × 2 行）
        var themeTitleRect = new LayoutRect(padX, headerRect.Bottom + Px(12, s), contentW, titleH);
        var themeTop = themeTitleRect.Bottom + titleGap;
        var themeGap = Px(8, s);
        var themeCardW = (contentW - themeGap * (ThemeCols - 1)) / ThemeCols;
        var themeCardH = Px(42, s);
        var themes = ThemeCatalog.All();
        var themeCards = new List<SettingsThemeCard>(themes.Count);
        for (var i = 0; i < themes.Count; i++)
        {
            var r = i / ThemeCols;
            var c = i % ThemeCols;
            var x = padX + c * (themeCardW + themeGap);
            var y = themeTop + r * (themeCardH + themeGap);
            themeCards.Add(new SettingsThemeCard(themes[i].Id, themes[i].DisplayName, new LayoutRect(x, y, themeCardW, themeCardH)));
        }
        var themeBottom = themeCards.Count > 0 ? themeCards.Max(tc => tc.Rect.Bottom) : themeTop;

        // セクション 2: 一般（Windows 11 設定アプリ風のスタックカード。タッチパッドだけ 2 段）
        var generalTitleRect = new LayoutRect(padX, themeBottom + Px(12, s), contentW, titleH);
        var cardH = Px(48, s);
        var cardGap = Px(2, s);
        var innerPad = Px(16, s);
        var cards = new List<LayoutRect>(GeneralCardCount);
        var cy = generalTitleRect.Bottom + titleGap;
        for (var i = 0; i < GeneralCardCount; i++)
        {
            var h0 = i == TouchpadCardIndex ? cardH + Px(32, s) : cardH;
            cards.Add(new LayoutRect(padX, cy, contentW, h0));
            cy += h0 + cardGap;
        }
        var startupCard = cards[0];
        var restoreCard = cards[1];
        var monitorCard = cards[2];
        var hideCard = cards[3];
        var touchpadCard = cards[TouchpadCardIndex];
        var autoUpdateCard = cards[5];

        var toggleW = Px(40, s);
        var toggleH = Px(20, s);
        var toggleX = padX + contentW - innerPad - toggleW;
        var startupToggle = new LayoutRect(toggleX, startupCard.Y + (cardH - toggleH) / 2, toggleW, toggleH);
        var restoreToggle = new LayoutRect(toggleX, restoreCard.Y + (cardH - toggleH) / 2, toggleW, toggleH);
        var autoUpdateToggle = new LayoutRect(toggleX, autoUpdateCard.Y + (cardH - toggleH) / 2, toggleW, toggleH);

        var intervalPillH = Px(26, s);
        var intervalPillGap = Px(4, s);
        var intervalPillY = autoUpdateCard.Y + (cardH - intervalPillH) / 2;
        var intervalPills = new SettingsIntervalPill[AutoUpdateIntervalOptions.Count];
        var rightEdge = autoUpdateToggle.X - Px(12, s);
        for (var i = AutoUpdateIntervalOptions.Count - 1; i >= 0; i--)
        {
            var (hours, label, widthPx) = AutoUpdateIntervalOptions[i];
            var pw = Px(widthPx, s);
            var px = rightEdge - pw;
            intervalPills[i] = new SettingsIntervalPill(hours, label, new LayoutRect(px, intervalPillY, pw, intervalPillH));
            rightEdge = px - intervalPillGap;
        }

        var pillH = Px(30, s);
        var pillGap = Px(6, s);
        var activePillW = Px(150, s);
        var cursorPillW = Px(112, s);
        var pillY = monitorCard.Y + (cardH - pillH) / 2;
        var activePill = new LayoutRect(padX + contentW - innerPad - activePillW, pillY, activePillW, pillH);
        var cursorPill = new LayoutRect(activePill.X - pillGap - cursorPillW, pillY, cursorPillW, pillH);

        var hidePillW = Px(150, s);
        var minimizePillW = Px(130, s);
        var hidePillY = hideCard.Y + (cardH - pillH) / 2;
        var hidePill = new LayoutRect(padX + contentW - innerPad - hidePillW, hidePillY, hidePillW, pillH);
        var minimizePill = new LayoutRect(hidePill.X - pillGap - minimizePillW, hidePillY, minimizePillW, pillH);

        // タッチパッド: 上の段で本数、下の段で指を動かす量と Windows の設定への入口
        var swipePillW = Px(58, s);
        var swipeRight = padX + contentW - innerPad;
        LayoutRect SwipePill(int right, int fromRight, int y, int height) =>
            new(right - swipePillW - fromRight * (swipePillW + pillGap), y, swipePillW, height);
        var fingersPills = SwipeFingersOptions
            .Select((o, i) => new SettingsSwipeFingersPill(o.Fingers, o.Label, SwipePill(swipeRight, SwipeFingersOptions.Count - 1 - i, touchpadCard.Y + (cardH - pillH) / 2, pillH)))
            .ToArray();
        var travelY = touchpadCard.Y + cardH - Px(2, s);
        var touchpadBtn = new LayoutRect(swipeRight - Px(150, s), travelY, Px(150, s), intervalPillH);
        var travelLabel = new LayoutRect(padX + innerPad, travelY, Px(92, s), intervalPillH);
        var travelRight = travelLabel.Right + SwipeTravelOptions.Count * swipePillW + (SwipeTravelOptions.Count - 1) * pillGap;
        var travelPills = SwipeTravelOptions
            .Select((o, i) => new SettingsSwipeTravelPill(o.Travel, o.Label, SwipePill(travelRight, SwipeTravelOptions.Count - 1 - i, travelY, intervalPillH)))
            .ToArray();

        // セクション 3: ショートカットキー（1 枚のカードに区切り線で並べる）
        var hotkeyTitleRect = new LayoutRect(padX, cards[^1].Bottom + Px(12, s), contentW, titleH);
        var hkTop = hotkeyTitleRect.Bottom + titleGap;
        var hkRowH = Px(30, s);
        var hkPillW = Px(188, s);
        var hkPillH = Px(24, s);
        var hkRows = new List<SettingsHotkeyRow>(HotkeyDefinitions.Count);
        for (var i = 0; i < HotkeyDefinitions.Count; i++)
        {
            var ry = hkTop + i * hkRowH;
            var rowRect = new LayoutRect(padX, ry, contentW, hkRowH);
            var pillRect = new LayoutRect(padX + contentW - innerPad + Px(6, s) - hkPillW, ry + (hkRowH - hkPillH) / 2, hkPillW, hkPillH);
            hkRows.Add(new SettingsHotkeyRow(HotkeyDefinitions[i].Action, HotkeyDefinitions[i].Label, rowRect, pillRect));
        }
        var hkBottom = hkTop + hkRowH * HotkeyDefinitions.Count;

        // ステータス行 + フッターボタン
        var statusRect = new LayoutRect(padX, hkBottom + Px(6, s), contentW, Px(22, s));
        var btnY = hkBottom + Px(30, s);
        var btnH = Px(32, s);
        var btnGap = Px(8, s);
        var resetBtn = new LayoutRect(padX, btnY, Px(150, s), btnH);
        var folderBtn = new LayoutRect(resetBtn.Right + btnGap, btnY, Px(112, s), btnH);
        var restartBtn = new LayoutRect(folderBtn.Right + btnGap, btnY, Px(112, s), btnH);
        var closeBtn = new LayoutRect(padX + contentW - Px(96, s), btnY, Px(96, s), btnH);
        var h = btnY + btnH + Px(14, s);

        return new SettingsWindowLayout(
            w, h, s, headerRect, updateBtn, themeTitleRect, themeCards,
            generalTitleRect, cards,
            startupToggle, restoreToggle, autoUpdateToggle, intervalPills, cursorPill, activePill,
            minimizePill, hidePill,
            fingersPills, travelLabel, travelPills, touchpadBtn,
            hotkeyTitleRect, hkRows, statusRect,
            resetBtn, folderBtn, restartBtn, closeBtn);
    }

    /// <summary>作業領域に収まらない場合（例: 1080p@150%）に外枠サイズを維持したままレイアウト倍率を自動縮小する。</summary>
    public static SettingsWindowLayout ComputeFitted(double dpiScale, int availWidth, int availHeight, int frameW, int frameH)
    {
        var layout = Compute(dpiScale);
        if (layout.Width + frameW <= availWidth && layout.Height + frameH <= availHeight)
        {
            return layout;
        }
        var fitH = Math.Max(0.1, (availHeight - frameH) / (double)layout.Height);
        var fitW = Math.Max(0.1, (availWidth - frameW) / (double)layout.Width);
        var fitted = Math.Max(MinLayoutScale, layout.DpiScale * Math.Min(fitH, fitW));
        layout = Compute(fitted);
        while (fitted > MinLayoutScale && (layout.Height + frameH > availHeight || layout.Width + frameW > availWidth))
        {
            fitted = Math.Max(MinLayoutScale, fitted - 0.01);
            layout = Compute(fitted);
        }
        return layout;
    }

    public static SettingsHit HitTest(SettingsWindowLayout layout, int x, int y)
    {
        if (layout.UpdateBtnRect.Contains(x, y)) return new SettingsHit("update");
        foreach (var tc in layout.ThemeCards)
        {
            if (tc.Rect.Contains(x, y)) return new SettingsHit("theme", tc.ThemeId);
        }
        if (layout.StartupToggleRect.Contains(x, y)) return new SettingsHit("startup");
        if (layout.RestoreToggleRect.Contains(x, y)) return new SettingsHit("restore");
        if (layout.AutoUpdateToggleRect.Contains(x, y)) return new SettingsHit("auto_update");
        foreach (var ip in layout.AutoUpdateIntervalPills)
        {
            if (ip.Rect.Contains(x, y)) return new SettingsHit("auto_update_interval", ip.Hours.ToString());
        }
        if (layout.MonitorCursorPillRect.Contains(x, y)) return new SettingsHit("monitor_mode", AppSettings.MonitorModeCursor);
        if (layout.MonitorActivePillRect.Contains(x, y)) return new SettingsHit("monitor_mode", AppSettings.MonitorModeActiveWindow);
        if (layout.HideModeMinimizePillRect.Contains(x, y)) return new SettingsHit("hide_mode", AppSettings.HideModeMinimize);
        if (layout.HideModeHidePillRect.Contains(x, y)) return new SettingsHit("hide_mode", AppSettings.HideModeHide);
        foreach (var fp in layout.SwipeFingersPills)
        {
            if (fp.Rect.Contains(x, y)) return new SettingsHit("swipe_fingers", fp.Fingers.ToString());
        }
        foreach (var tp in layout.SwipeTravelPills)
        {
            if (tp.Rect.Contains(x, y)) return new SettingsHit("swipe_travel", tp.Travel);
        }
        if (layout.TouchpadSettingsBtnRect.Contains(x, y)) return new SettingsHit("touchpad_settings");
        foreach (var hr in layout.HotkeyRows)
        {
            if (hr.PillRect.Contains(x, y)) return new SettingsHit("hotkey", "", hr.Action);
        }
        if (layout.ResetHotkeysBtnRect.Contains(x, y)) return new SettingsHit("reset_hotkeys");
        if (layout.OpenFolderBtnRect.Contains(x, y)) return new SettingsHit("open_folder");
        if (layout.RestartBtnRect.Contains(x, y)) return new SettingsHit("restart_app");
        if (layout.CloseBtnRect.Contains(x, y)) return new SettingsHit("close");
        return new SettingsHit("none");
    }
}

/// <summary>
/// Windows 11 ダーク Fluent 調ネイティブ Win32 + GDI+ 設定ウィンドウ（Python v1.4.1 完全準拠）。
/// DWM ダークタイトルバー（#202020）・AUMID/Relaunch* ピン留め対応・3×2 テーマカード・
/// スタックカード・ヘッダーの更新ボタン・ショートカット変更・自動作業領域縮小を備える。
/// </summary>
public sealed class Win32SettingsWindow : IDisposable
{
    private const uint HeadingArgb = 0xFFECECEC;
    private const uint DisabledTextArgb = 0xFF6E6E72;

    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;
    private nuint _gdipToken;
    private bool _gdipStarted;
    private bool _classRegistered;
    private nint _hwnd;
    private nint _windowIconSmall;
    private nint _windowIconBig;

    private (string Aumid, string RelaunchCommand, string DisplayName, string? IconResource)? _appIdentity;
    private bool _identityApplied;
    private Func<string, string?>? _iconResourceResolver;

    private nint _bufDc, _bufBmp, _bufOldBmp;
    private int _bufW, _bufH;

    private bool _visible;
    private bool _trackingMouse;
    private AppSettings _settings = AppSettings.Defaults();
    private bool _startupEnabled;
    private double _dpiScale = 1.0;
    private SettingsWindowLayout _layout = SettingsWindowCalculator.Compute(1.0);
    private SettingsHit _hover = new("none");
    private SettingsHit _pressed = new("none");
    private HotkeyAction? _capturingAction;
    private string _statusMessage = "";
    private bool _statusIsError;
    private UpdateUiState _updateState = UpdateUiState.Idle;
    private DateTimeOffset? _lastUpdateCheckAt;
    private string? _autoUpdateUnavailable;

    public SettingsWindowCallbacks Callbacks { get; } = new();
    public bool IsVisible => _visible;

    /// <summary>自動更新を行わない版（ポータブル版）では、トグルを切り替えずにこの案内を出す。</summary>
    public void SetAutoUpdateUnavailable(string? message)
    {
        _autoUpdateUnavailable = message;
        if (_visible) Redraw();
    }

    public void SetUpdateState(UpdateUiState state)
    {
        if (_updateState == state) return;
        _updateState = state;
        if (_visible) Redraw();
    }

    public void SetLastUpdateCheckTime(DateTimeOffset? checkedAt)
    {
        if (_lastUpdateCheckAt == checkedAt) return;
        _lastUpdateCheckAt = checkedAt;
        if (_visible) Redraw();
    }

    public Action? OnActivated { get; set; }

    public Win32SettingsWindow()
    {
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.Settings.{GetHashCode():x}";
        var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
        _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        if (_gdipStarted) RegisterClass();
    }

    private void RegisterClass()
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
        if (NativeMethods.RegisterClassExW(ref wc) != 0)
        {
            _classRegistered = true;
        }
    }

    public void SetAppIdentity(string aumid, string relaunchCommand, string displayName, string? iconResource)
    {
        _appIdentity = (aumid, relaunchCommand, displayName, iconResource);
        if (_hwnd != 0)
        {
            ApplyAppIdentity();
        }
    }

    public void SetIconResourceResolver(Func<string, string?>? resolver)
    {
        _iconResourceResolver = resolver;
    }

    public void Open(AppSettings settings, bool startupEnabled, MonitorInfo? monitor)
    {
        if (!_gdipStarted || !_classRegistered) return;
        _settings = settings;
        _startupEnabled = startupEnabled;
        _capturingAction = null;
        _statusMessage = "";
        _statusIsError = false;

        var wa = monitor?.WorkArea ?? new PixelRect(0, 0, 1920, 1040);
        _dpiScale = Math.Clamp(monitor?.DpiScale ?? 1.0, 0.75, 3.0);
        _layout = SettingsWindowCalculator.Compute(_dpiScale);

        const uint style = NativeMethods.WS_OVERLAPPED | NativeMethods.WS_CAPTION | NativeMethods.WS_SYSMENU | NativeMethods.WS_MINIMIZEBOX;
        var (winW, winH) = OuterSizeForClient(style, NativeMethods.WS_EX_APPWINDOW);
        var availW = wa.Width - 16;
        var availH = wa.Height - 16;
        if (winH > availH || winW > availW)
        {
            var frameW = winW - _layout.Width;
            var frameH = winH - _layout.Height;
            _layout = SettingsWindowCalculator.ComputeFitted(_dpiScale, availW, availH, frameW, frameH);
            (winW, winH) = OuterSizeForClient(style, NativeMethods.WS_EX_APPWINDOW);
        }

        var posX = wa.Left + Math.Max(0, (wa.Width - winW) / 2);
        var posY = wa.Top + Math.Max(0, (wa.Height - winH) / 2);

        if (_hwnd == 0)
        {
            var hinst = NativeMethods.GetModuleHandleW(null);
            _hwnd = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_APPWINDOW, _className, "LiltSpace 設定", style,
                posX, posY, winW, winH, 0, 0, hinst, 0);
            if (_hwnd == 0) return;
            ApplyDwmFrame();
            UpdateWindowIcon(_settings.Theme);
            RefreshIdentityIcon(_settings.Theme, apply: false);
            ApplyAppIdentity();
        }
        else
        {
            NativeMethods.SetWindowPos(_hwnd, 0, posX, posY, winW, winH, NativeMethods.SWP_NOZORDER);
        }

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNORMAL);
        NativeMethods.SetForegroundWindow(_hwnd);
        _visible = true;
        Redraw();
    }

    public void Update(AppSettings settings, bool startupEnabled, string? statusMessage = null, bool statusIsError = false)
    {
        var themeChanged = !string.Equals(_settings.Theme, settings.Theme, StringComparison.OrdinalIgnoreCase);
        _settings = settings;
        _startupEnabled = startupEnabled;
        if (statusMessage is not null)
        {
            _statusMessage = statusMessage;
            _statusIsError = statusIsError;
        }
        if (themeChanged)
        {
            OnThemeChanged(_settings.Theme);
        }
        if (_visible) Redraw();
    }

    public void SetTheme(string themeId)
    {
        var norm = ThemeCatalog.Normalize(themeId);
        _settings = _settings with { Theme = norm };
        OnThemeChanged(norm);
        if (_visible) Redraw();
    }

    private void OnThemeChanged(string themeId)
    {
        if (_hwnd != 0) UpdateWindowIcon(themeId);
        RefreshIdentityIcon(themeId, apply: true);
    }

    private void RefreshIdentityIcon(string themeId, bool apply)
    {
        if (_appIdentity is null || _iconResourceResolver is null) return;
        string? icon;
        try { icon = _iconResourceResolver(themeId); }
        catch { return; }
        if (string.IsNullOrWhiteSpace(icon) || string.Equals(icon, _appIdentity.Value.IconResource, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var cur = _appIdentity.Value;
        _appIdentity = (cur.Aumid, cur.RelaunchCommand, cur.DisplayName, icon);
        if (apply && _hwnd != 0)
        {
            // AUMID まで書き直してすぐボタンを作り直すと、タスクバーが古いアイコンのまま残る（実機で確認）。
            if (!_identityApplied || !ShellLinkHelper.UpdateWindowRelaunchIcon(_hwnd, icon)) ApplyAppIdentity();
            ShellLinkHelper.RecreateTaskbarButton(_hwnd);
        }
    }

    private void ApplyAppIdentity()
    {
        if (_hwnd == 0 || _appIdentity is null) return;
        var id = _appIdentity.Value;
        ShellLinkHelper.SetWindowAppIdentity(_hwnd, id.Aumid, id.RelaunchCommand, id.DisplayName, id.IconResource);
        _identityApplied = true;
    }

    private void ClearAppIdentity()
    {
        if (_hwnd == 0 || !_identityApplied) return;
        _identityApplied = false;
        ShellLinkHelper.ClearWindowAppIdentity(_hwnd);
    }

    private void ApplyDwmFrame()
    {
        if (_hwnd == 0) return;
        TrySetDwmUInt(NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, 1);
        TrySetDwmUInt(NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, NativeMethods.DWMWCP_ROUND);
        TrySetDwmUInt(NativeMethods.DWMWA_BORDER_COLOR, ThemeCatalog.BorderColorRef);
        TrySetDwmUInt(NativeMethods.DWMWA_CAPTION_COLOR, ThemeCatalog.CaptionColorRef);
    }

    private void TrySetDwmUInt(uint attr, uint value)
    {
        try
        {
            NativeMethods.DwmSetWindowAttribute(_hwnd, attr, ref value, sizeof(uint));
        }
        catch { }
    }

    private (int Width, int Height) OuterSizeForClient(uint style, uint exStyle)
    {
        var w = _layout.Width;
        var h = _layout.Height;
        var rc = new NativeMethods.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
        var ok = false;
        try
        {
            ok = NativeMethods.AdjustWindowRectExForDpi(ref rc, style, false, exStyle, (uint)Math.Max(72, Math.Round(96 * _dpiScale)));
        }
        catch { }
        if (!ok)
        {
            rc = new NativeMethods.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            try
            {
                ok = NativeMethods.AdjustWindowRectEx(ref rc, style, false, exStyle);
            }
            catch { }
        }
        if (ok && rc.Right > rc.Left && rc.Bottom > rc.Top)
        {
            return (rc.Right - rc.Left, rc.Bottom - rc.Top);
        }
        return (w + (int)Math.Round(16 * _dpiScale), h + (int)Math.Round(39 * _dpiScale));
    }

    public void Hide()
    {
        _visible = false;
        _capturingAction = null;
        _hover = new SettingsHit("none");
        _pressed = new SettingsHit("none");
        if (_hwnd != 0)
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        }
    }

    private void UpdateWindowIcon(string themeId)
    {
        if (_hwnd == 0) return;
        var dpi = NativeMethods.GetDpiForWindow(_hwnd);
        if (dpi == 0) dpi = 96;
        var smallSize = Math.Clamp(NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXSMICON, dpi), 16, 64);
        var bigSize = Math.Clamp(NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXICON, dpi), 32, 128);
        var nextSmall = AppIconRenderer.CreateWin32HIcon(smallSize, themeId);
        var nextBig = AppIconRenderer.CreateWin32HIcon(bigSize, themeId);
        if (nextSmall == 0 || nextBig == 0)
        {
            if (nextSmall != 0) NativeMethods.DestroyIcon(nextSmall);
            if (nextBig != 0) NativeMethods.DestroyIcon(nextBig);
            return;
        }
        NativeMethods.SendMessageW(_hwnd, NativeMethods.WM_SETICON, NativeMethods.ICON_SMALL, nextSmall);
        NativeMethods.SendMessageW(_hwnd, NativeMethods.WM_SETICON, NativeMethods.ICON_BIG, nextBig);
        NativeMethods.SetClassLongPtrW(_hwnd, NativeMethods.GCLP_HICONSM, nextSmall);
        NativeMethods.SetClassLongPtrW(_hwnd, NativeMethods.GCLP_HICON, nextBig);
        DestroyWindowIcons();
        _windowIconSmall = nextSmall;
        _windowIconBig = nextBig;
    }

    private void DestroyWindowIcons()
    {
        if (_windowIconSmall != 0) { NativeMethods.DestroyIcon(_windowIconSmall); _windowIconSmall = 0; }
        if (_windowIconBig != 0) { NativeMethods.DestroyIcon(_windowIconBig); _windowIconBig = 0; }
    }

    private void Redraw()
    {
        if (_hwnd == 0 || !_visible) return;
        NativeMethods.InvalidateRect(_hwnd, 0, false);
        NativeMethods.UpdateWindow(_hwnd);
    }

    private void OnPaint()
    {
        var hdc = NativeMethods.BeginPaint(_hwnd, out var ps);
        try
        {
            var w = _layout.Width;
            var h = _layout.Height;
            EnsureBackBuffer(hdc, w, h);
            if (_bufDc == 0) return;

            RenderUi(_bufDc);
            NativeMethods.BitBlt(hdc, 0, 0, w, h, _bufDc, 0, 0, NativeMethods.SRCCOPY);
        }
        finally
        {
            NativeMethods.EndPaint(_hwnd, ref ps);
        }
    }

    private void RenderUi(nint dc)
    {
        var l = _layout;
        var theme = ThemeCatalog.Get(_settings.Theme);
        var s = (float)l.DpiScale;
        var primary = theme.TextPrimaryArgb;
        var secondary = theme.TextSecondaryArgb;
        var inner = (int)Math.Round(16 * s);

        NativeMethods.GdipCreateFromHDC(dc, out var g);
        if (g == 0) return;
        var fam = GdiPlusHelper.CreateUiFontFamily();
        try
        {
            NativeMethods.GdipSetSmoothingMode(g, 4);
            NativeMethods.GdipSetTextRenderingHint(g, 5);
            NativeMethods.GdipGraphicsClear(g, ThemeCatalog.SurfaceCanvasArgb);

            void Heading(string text, LayoutRect rect) =>
                GdiPlusHelper.DrawText(g, fam, text, rect, 13f * s, HeadingArgb, bold: true);

            void CardText(LayoutRect card, string title, string desc, int rightLimit)
            {
                var tw = Math.Max(40, rightLimit - card.X - inner - (int)Math.Round(12 * s));
                var mid = card.Y + card.Height / 2;
                GdiPlusHelper.DrawText(g, fam, title,
                    new LayoutRect(card.X + inner, mid - (int)Math.Round(20 * s), tw, (int)Math.Round(20 * s)),
                    12f * s, primary);
                GdiPlusHelper.DrawText(g, fam, desc,
                    new LayoutRect(card.X + inner, mid + (int)Math.Round(1 * s), tw, (int)Math.Round(18 * s)),
                    10.2f * s, secondary);
            }

            // ヘッダー（3 本ウェーブのミニアイコン + タイトル + バージョン）
            var hdr = l.HeaderRect;
            var iconSz = 26f * s;
            GdiPlusHelper.DrawMiniWaveIcon(g, hdr.X, hdr.Y + (hdr.Height - iconSz) * 0.5f, iconSz, theme);
            var tx = hdr.X + (int)Math.Round(40 * s);
            var ver = typeof(Win32SettingsWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
            var headerTextW = Math.Max(40, l.UpdateBtnRect.X - tx - (int)Math.Round(12 * s));
            GdiPlusHelper.DrawText(g, fam, "LiltSpace 設定",
                new LayoutRect(tx, hdr.Y, headerTextW, (int)Math.Round(24 * s)),
                16f * s, primary, bold: true);
            GdiPlusHelper.DrawText(g, fam, $"バージョン {ver} · 変更はすぐに保存されます",
                new LayoutRect(tx, hdr.Y + (int)Math.Round(24 * s), headerTextW, (int)Math.Round(18 * s)),
                10.2f * s, secondary);

            // ヘッダー右端の更新ボタン（確認中・適用中は押せない見た目にする）
            var updateBusy = _updateState.Phase is UpdatePhase.Checking or UpdatePhase.Applying;
            if (updateBusy)
            {
                GdiPlusHelper.DrawRoundedBox(g, l.UpdateBtnRect, 4f * s, ThemeCatalog.SurfaceCardArgb, ThemeCatalog.HairlineArgb, 1f);
                GdiPlusHelper.DrawText(g, fam, UpdateUiText.SettingsButton(_updateState.Phase), l.UpdateBtnRect, 11.4f * s, secondary, align: 1, lineAlign: 1);
            }
            else
            {
                DrawButton(g, fam, l.UpdateBtnRect, UpdateUiText.SettingsButton(_updateState.Phase),
                    primary: _updateState.Phase == UpdatePhase.Ready, _hover.Kind == "update", theme, s);
            }

            // セクション 1: カラーテーマ（3×2 グリッド・選択中のみアクセント 2px 枠）
            Heading("カラーテーマ", l.ThemeTitleRect);
            foreach (var tc in l.ThemeCards)
            {
                var th = ThemeCatalog.Get(tc.ThemeId);
                var selected = string.Equals(_settings.Theme, tc.ThemeId, StringComparison.OrdinalIgnoreCase);
                var hovered = _hover.Kind == "theme" && _hover.Value == tc.ThemeId;
                var fill = (hovered && !selected) ? ThemeCatalog.SurfaceCardHoverArgb : ThemeCatalog.SurfaceCardArgb;
                var border = selected ? theme.AccentArgb : ThemeCatalog.HairlineArgb;
                GdiPlusHelper.DrawRoundedBox(g, tc.Rect, 6f * s, fill, border, selected ? 2f * s : 1f);

                var cardIcon = 24f * s;
                GdiPlusHelper.DrawMiniWaveIcon(g, tc.Rect.X + 14f * s, tc.Rect.Y + (tc.Rect.Height - cardIcon) * 0.5f, cardIcon, th);
                var textRect = new LayoutRect(tc.Rect.X + (int)Math.Round(48 * s), tc.Rect.Y + 2, tc.Rect.Width - (int)Math.Round(54 * s), tc.Rect.Height - 4);
                GdiPlusHelper.DrawText(g, fam, tc.DisplayName, textRect, 11.2f * s, selected ? primary : secondary, bold: selected);
            }

            // セクション 2: 一般
            Heading("一般", l.GeneralTitleRect);
            foreach (var card in l.GeneralCards)
            {
                GdiPlusHelper.DrawRoundedBox(g, card, 6f * s, ThemeCatalog.SurfaceCardArgb, ThemeCatalog.HairlineArgb, 1f);
            }
            var startupCard = l.GeneralCards[0];
            var restoreCard = l.GeneralCards[1];
            var monitorCard = l.GeneralCards[2];
            var hideCard = l.GeneralCards[3];
            var touchpadCard = l.GeneralCards[4];
            var autoUpdateCard = l.GeneralCards[5];

            CardText(startupCard, "Windows 起動時に自動で開始", "サインインすると LiltSpace を常駐させます", l.StartupToggleRect.X);
            DrawToggleSwitch(g, l.StartupToggleRect, _startupEnabled, _hover.Kind == "startup", theme);

            CardText(restoreCard, "終了後もスペース構成を記憶", "同じサインイン中にアプリを開き直すと戻します", l.RestoreToggleRect.X);
            DrawToggleSwitch(g, l.RestoreToggleRect, _settings.RestoreLayoutOnRestart, _hover.Kind == "restore", theme);

            CardText(monitorCard, "切り替えの対象モニター", "キーやスワイプで操作するモニターの決め方", l.MonitorCursorPillRect.X);
            var isCursorMode = !string.Equals(_settings.TargetMonitorMode, AppSettings.MonitorModeActiveWindow, StringComparison.OrdinalIgnoreCase);
            DrawSegmentPill(g, fam, l.MonitorCursorPillRect, "カーソル位置", isCursorMode,
                _hover.Kind == "monitor_mode" && _hover.Value == AppSettings.MonitorModeCursor, theme, s);
            DrawSegmentPill(g, fam, l.MonitorActivePillRect, "アクティブウィンドウ", !isCursorMode,
                _hover.Kind == "monitor_mode" && _hover.Value == AppSettings.MonitorModeActiveWindow, theme, s);

            CardText(hideCard, "他スペースのウィンドウの隠し方", "残すとタスクバーのクリックで切り替わります", l.HideModeMinimizePillRect.X);
            var isMinimizeMode = !string.Equals(_settings.HideMode, AppSettings.HideModeHide, StringComparison.OrdinalIgnoreCase);
            DrawSegmentPill(g, fam, l.HideModeMinimizePillRect, "タスクバーに残す", isMinimizeMode,
                _hover.Kind == "hide_mode" && _hover.Value == AppSettings.HideModeMinimize, theme, s);
            DrawSegmentPill(g, fam, l.HideModeHidePillRect, "タスクバーからも隠す", !isMinimizeMode,
                _hover.Kind == "hide_mode" && _hover.Value == AppSettings.HideModeHide, theme, s);

            CardText(touchpadCard with { Height = hideCard.Height }, "タッチパッドの横スワイプ（試験的）",
                SettingsWindowCalculator.BuildTouchpadDescription(_settings.TouchpadSwipeFingers), l.SwipeFingersPills[0].Rect.X);
            foreach (var fp in l.SwipeFingersPills)
            {
                DrawSegmentPill(g, fam, fp.Rect, fp.Label, _settings.TouchpadSwipeFingers == fp.Fingers,
                    _hover.Kind == "swipe_fingers" && _hover.Value == fp.Fingers.ToString(), theme, s);
            }
            var swipeOn = _settings.TouchpadSwipeFingers != 0;
            GdiPlusHelper.DrawText(g, fam, "指を動かす量", l.SwipeTravelLabelRect, 11f * s, swipeOn ? primary : DisabledTextArgb);
            foreach (var tp in l.SwipeTravelPills)
            {
                if (swipeOn)
                {
                    DrawSegmentPill(g, fam, tp.Rect, tp.Label, _settings.TouchpadSwipeTravel == tp.Travel,
                        _hover.Kind == "swipe_travel" && _hover.Value == tp.Travel, theme, s);
                }
                else
                {
                    DrawDisabledPill(g, fam, tp.Rect, tp.Label, s);
                }
            }
            DrawButton(g, fam, l.TouchpadSettingsBtnRect, "Windows の設定を開く", primary: false, _hover.Kind == "touchpad_settings", theme, s);

            var au = _settings.EffectiveAutoUpdate;
            var autoDesc = SettingsWindowCalculator.BuildAutoUpdateDescription(au, _lastUpdateCheckAt, _autoUpdateUnavailable);
            var autoRightLimit = l.AutoUpdateIntervalPills.Count > 0 ? l.AutoUpdateIntervalPills[0].Rect.X : l.AutoUpdateToggleRect.X;
            CardText(autoUpdateCard, "自動で更新を確認", autoDesc, autoRightLimit);

            var intervalInteractive = _autoUpdateUnavailable is null && au.Enabled;
            foreach (var ip in l.AutoUpdateIntervalPills)
            {
                if (intervalInteractive)
                {
                    var active = au.IntervalHours == ip.Hours;
                    var hov = _hover.Kind == "auto_update_interval" && _hover.Value == ip.Hours.ToString();
                    DrawSegmentPill(g, fam, ip.Rect, ip.Label, active, hov, theme, s);
                }
                else
                {
                    DrawDisabledPill(g, fam, ip.Rect, ip.Label, s);
                }
            }

            if (_autoUpdateUnavailable is null)
            {
                DrawToggleSwitch(g, l.AutoUpdateToggleRect, au.Enabled, _hover.Kind == "auto_update", theme);
            }
            else
            {
                DrawToggleSwitch(g, l.AutoUpdateToggleRect, on: false, hover: false, theme);
            }

            // セクション 3: ショートカットキー
            Heading("ショートカットキー", l.HotkeyTitleRect);
            var rows = l.HotkeyRows;
            if (rows.Count > 0)
            {
                var hkBox = new LayoutRect(rows[0].RowRect.X, rows[0].RowRect.Y, rows[0].RowRect.Width, rows[^1].RowRect.Bottom - rows[0].RowRect.Y);
                GdiPlusHelper.DrawRoundedBox(g, hkBox, 6f * s, ThemeCatalog.SurfaceCardArgb, ThemeCatalog.HairlineArgb, 1f);
                for (var i = 0; i < rows.Count; i++)
                {
                    var hr = rows[i];
                    if (i > 0)
                    {
                        GdiPlusHelper.DrawLine(g, hr.RowRect.X + 1, hr.RowRect.Y, hr.RowRect.Right - 1, hr.RowRect.Y, ThemeCatalog.HairlineArgb, 1f);
                    }
                    GdiPlusHelper.DrawText(g, fam, hr.Label,
                        new LayoutRect(hr.RowRect.X + inner, hr.RowRect.Y, hr.PillRect.X - hr.RowRect.X - inner - 8, hr.RowRect.Height),
                        11.6f * s, primary);

                    var capturing = _capturingAction == hr.Action;
                    var hot = _hover.Kind == "hotkey" && _hover.Action == hr.Action;
                    var pillText = capturing
                        ? "キーを押してください..."
                        : (_settings.Hotkeys.TryGetValue(hr.Action, out var hk) ? hk.DisplayText : "未設定");
                    var pFill = capturing ? theme.AccentFillArgb : (hot ? ThemeCatalog.SurfaceButtonHoverArgb : ThemeCatalog.SurfaceButtonArgb);
                    var pBorder = capturing ? theme.AccentArgb : ThemeCatalog.HairlineArgb;
                    GdiPlusHelper.DrawRoundedBox(g, hr.PillRect, 4f * s, pFill, pBorder, capturing ? 1.6f : 1f);
                    GdiPlusHelper.DrawText(g, fam, pillText, hr.PillRect, 11f * s, primary, bold: capturing, align: 1, lineAlign: 1);
                }
            }
            GdiPlusHelper.DrawText(g, fam, "クリックしてから新しいキーの組み合わせを押します（Esc で取り消し）",
                new LayoutRect(l.HotkeyTitleRect.X + (int)Math.Round(150 * s), l.HotkeyTitleRect.Y, l.HotkeyTitleRect.Width - (int)Math.Round(150 * s), l.HotkeyTitleRect.Height),
                10f * s, secondary, align: 2);

            // ステータス
            if (!string.IsNullOrEmpty(_statusMessage))
            {
                GdiPlusHelper.DrawText(g, fam, _statusMessage, l.StatusRect, 11f * s,
                    _statusIsError ? theme.DangerArgb : theme.AccentBrightArgb);
            }

            // フッターボタン
            DrawButton(g, fam, l.ResetHotkeysBtnRect, "キーを初期化", primary: false, _hover.Kind == "reset_hotkeys", theme, s);
            DrawButton(g, fam, l.OpenFolderBtnRect, "設定フォルダ", primary: false, _hover.Kind == "open_folder", theme, s);
            DrawButton(g, fam, l.RestartBtnRect, "再起動", primary: false, _hover.Kind == "restart_app", theme, s);
            DrawButton(g, fam, l.CloseBtnRect, "閉じる", primary: true, _hover.Kind == "close", theme, s);
        }
        finally
        {
            if (fam != 0) NativeMethods.GdipDeleteFontFamily(fam);
            NativeMethods.GdipDeleteGraphics(g);
        }
    }

    private static void DrawToggleSwitch(nint g, LayoutRect r, bool on, bool hover, ThemeSpec theme)
    {
        var rad = r.Height * 0.5f;
        uint knobCol;
        if (on)
        {
            var fill = hover ? theme.AccentBrightArgb : theme.AccentArgb;
            GdiPlusHelper.DrawRoundedBox(g, r, rad, fill);
            knobCol = theme.AccentFgArgb;
        }
        else
        {
            uint fill = hover ? 0x14FFFFFFu : 0u;
            GdiPlusHelper.DrawRoundedBox(g, r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f, rad, fill, 0xFFA0A0A0u, 1f);
            knobCol = 0xFFD0D0D0u;
        }
        var knob = r.Height * (on ? 0.6f : 0.5f);
        var pad = (r.Height - knob) * 0.5f;
        var kx = on ? r.Right - pad - knob : r.X + pad;
        GdiPlusHelper.DrawRoundedBox(g, kx, r.Y + pad, knob, knob, knob * 0.5f, knobCol);
    }

    private static void DrawSegmentPill(nint g, nint fam, LayoutRect r, string text, bool active, bool hover, ThemeSpec theme, float s)
    {
        uint fill, border;
        float bw;
        if (active)
        {
            fill = theme.AccentFillArgb;
            border = theme.AccentArgb;
            bw = 1.6f;
        }
        else
        {
            fill = hover ? ThemeCatalog.SurfaceButtonHoverArgb : ThemeCatalog.SurfaceButtonArgb;
            border = ThemeCatalog.HairlineArgb;
            bw = 1f;
        }
        GdiPlusHelper.DrawRoundedBox(g, r, 4f * s, fill, border, bw);
        GdiPlusHelper.DrawText(g, fam, text, r, 11f * s, active ? theme.TextPrimaryArgb : theme.TextSecondaryArgb, bold: active, align: 1, lineAlign: 1);
    }

    private static void DrawDisabledPill(nint g, nint fam, LayoutRect r, string text, float s)
    {
        GdiPlusHelper.DrawRoundedBox(g, r, 4f * s, ThemeCatalog.SurfaceCardArgb, ThemeCatalog.HairlineArgb, 1f);
        GdiPlusHelper.DrawText(g, fam, text, r, 10.5f * s, DisabledTextArgb, align: 1, lineAlign: 1);
    }

    private static void DrawButton(nint g, nint fam, LayoutRect r, string text, bool primary, bool hover, ThemeSpec theme, float s)
    {
        uint fill, border, fg;
        if (primary)
        {
            fill = hover ? theme.AccentBrightArgb : theme.AccentArgb;
            border = 0;
            fg = theme.AccentFgArgb;
        }
        else
        {
            fill = hover ? ThemeCatalog.SurfaceButtonHoverArgb : ThemeCatalog.SurfaceButtonArgb;
            border = ThemeCatalog.HairlineArgb;
            fg = theme.TextPrimaryArgb;
        }
        GdiPlusHelper.DrawRoundedBox(g, r, 4f * s, fill, border, 1f);
        GdiPlusHelper.DrawText(g, fam, text, r, 11.4f * s, fg, bold: primary, align: 1, lineAlign: 1);
    }

    private void EnsureBackBuffer(nint refDc, int w, int h)
    {
        if (_bufDc != 0 && _bufW == w && _bufH == h) return;
        FreeBackBuffer();
        _bufDc = NativeMethods.CreateCompatibleDC(refDc);
        if (_bufDc == 0) return;
        _bufBmp = NativeMethods.CreateCompatibleBitmap(refDc, w, h);
        if (_bufBmp == 0) { FreeBackBuffer(); return; }
        _bufOldBmp = NativeMethods.SelectObject(_bufDc, _bufBmp);
        _bufW = w;
        _bufH = h;
    }

    private void FreeBackBuffer()
    {
        if (_bufDc != 0 && _bufOldBmp != 0) NativeMethods.SelectObject(_bufDc, _bufOldBmp);
        if (_bufBmp != 0) NativeMethods.DeleteObject(_bufBmp);
        if (_bufDc != 0) NativeMethods.DeleteDC(_bufDc);
        _bufDc = _bufBmp = _bufOldBmp = 0;
        _bufW = _bufH = 0;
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
        if (msg == NativeMethods.WM_PAINT) { OnPaint(); return 0; }

        if (msg == NativeMethods.WM_ACTIVATE)
        {
            if ((wParam & 0xFFFF) != 0 && ((wParam >> 16) & 0xFFFF) == 0)
            {
                OnActivated?.Invoke();
            }
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (msg == NativeMethods.WM_CLOSE)
        {
            Hide();
            return 0;
        }

        if (msg == NativeMethods.WM_DESTROY)
        {
            ClearAppIdentity();
            _hwnd = 0;
            _visible = false;
            return 0;
        }

        if (msg == NativeMethods.WM_SETCURSOR && (lParam & 0xFFFF) == NativeMethods.HTCLIENT)
        {
            var hand = _hover.Kind != "none";
            NativeMethods.SetCursor(NativeMethods.LoadCursorW(0, new nint(hand ? NativeMethods.IDC_HAND : NativeMethods.IDC_ARROW)));
            return 1;
        }

        if (msg == NativeMethods.WM_MOUSEMOVE)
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
            var hit = SettingsWindowCalculator.HitTest(_layout, NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            if (hit != _hover)
            {
                _hover = hit;
                Redraw();
            }
            return 0;
        }

        if (msg == NativeMethods.WM_MOUSELEAVE)
        {
            _trackingMouse = false;
            if (_hover.Kind != "none")
            {
                _hover = new SettingsHit("none");
                Redraw();
            }
            return 0;
        }

        if (msg == NativeMethods.WM_LBUTTONDOWN)
        {
            _pressed = SettingsWindowCalculator.HitTest(_layout, NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            return 0;
        }

        if (msg == NativeMethods.WM_LBUTTONUP)
        {
            var released = SettingsWindowCalculator.HitTest(_layout, NativeMethods.SignedLoWord(lParam), NativeMethods.SignedHiWord(lParam));
            var pressed = _pressed;
            _pressed = new SettingsHit("none");
            if (released == pressed)
            {
                HandleClick(released);
            }
            return 0;
        }

        if (msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)
        {
            if (HandleKeyInput((uint)wParam)) return 0;
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleClick(SettingsHit hit)
    {
        if (hit.Kind != "hotkey" && _capturingAction is not null)
        {
            _capturingAction = null;
            _statusMessage = "";
            Redraw();
        }

        switch (hit.Kind)
        {
            case "theme":
                if (Callbacks.OnSelectTheme is not null)
                {
                    Callbacks.OnSelectTheme(hit.Value);
                    return;
                }
                _statusMessage = $"テーマを「{ThemeCatalog.Get(hit.Value).DisplayName}」へ変更しました";
                _statusIsError = false;
                Redraw();
                break;
            case "startup":
            {
                var nextVal = !_startupEnabled;
                if (Callbacks.OnSetStartup is not null)
                {
                    Callbacks.OnSetStartup(nextVal);
                    return;
                }
                _statusMessage = nextVal ? "自動起動を ON にしました" : "自動起動を OFF にしました";
                _statusIsError = false;
                Redraw();
                break;
            }
            case "restore":
            {
                var nextRestore = !_settings.RestoreLayoutOnRestart;
                if (Callbacks.OnSetRestoreLayout is not null)
                {
                    Callbacks.OnSetRestoreLayout(nextRestore);
                    return;
                }
                _statusMessage = nextRestore ? "再起動時のスペース構成自動復元を ON にしました" : "再起動時の自動復元を OFF にしました";
                _statusIsError = false;
                Redraw();
                break;
            }
            case "auto_update":
            {
                if (_autoUpdateUnavailable is not null)
                {
                    _statusMessage = _autoUpdateUnavailable;
                    _statusIsError = false;
                    Redraw();
                    break;
                }
                var nextAuto = !_settings.EffectiveAutoUpdate.Enabled;
                if (Callbacks.OnSetAutoUpdate is not null)
                {
                    Callbacks.OnSetAutoUpdate(nextAuto);
                    return;
                }
                _statusMessage = nextAuto ? "新しいバージョンを自動で確認するようにしました" : "新しいバージョンの自動確認をオフにしました";
                _statusIsError = false;
                Redraw();
                break;
            }
            case "auto_update_interval":
            {
                if (_autoUpdateUnavailable is not null)
                {
                    _statusMessage = _autoUpdateUnavailable;
                    _statusIsError = false;
                    Redraw();
                    break;
                }
                if (!_settings.EffectiveAutoUpdate.Enabled) break;
                if (!int.TryParse(hit.Value, out var hours)) break;
                if (Callbacks.OnSetAutoUpdateInterval is not null)
                {
                    Callbacks.OnSetAutoUpdateInterval(hours);
                    return;
                }
                _statusMessage = $"自動更新の確認間隔を {hours} 時間ごとに変更しました";
                _statusIsError = false;
                Redraw();
                break;
            }
            case "update":
                if (_updateState.Phase == UpdatePhase.Ready) Callbacks.OnApplyUpdate?.Invoke();
                else if (_updateState.Phase == UpdatePhase.Idle) Callbacks.OnCheckUpdates?.Invoke();
                break;
            case "monitor_mode":
                if (Callbacks.OnSetTargetMonitorMode is not null)
                {
                    Callbacks.OnSetTargetMonitorMode(hit.Value);
                    return;
                }
                _statusMessage = hit.Value == AppSettings.MonitorModeCursor
                    ? "操作対象モニターを「カーソル位置」に変更しました"
                    : "操作対象モニターを「アクティブウィンドウ」に変更しました";
                _statusIsError = false;
                Redraw();
                break;
            case "hide_mode":
                if (Callbacks.OnSetHideMode is not null)
                {
                    // 成否メッセージはコントローラが UpdateSettingsWindow 経由で反映する（エラー上書き防止）
                    Callbacks.OnSetHideMode(hit.Value);
                    return;
                }
                _statusMessage = hit.Value == AppSettings.HideModeMinimize
                    ? "他スペースのウィンドウをタスクバーに残すようにしました（クリックでそのスペースへ切替）"
                    : "他スペースのウィンドウをタスクバーからも隠すようにしました";
                _statusIsError = false;
                Redraw();
                break;
            case "swipe_fingers":
                Callbacks.OnSetTouchpadSwipeFingers?.Invoke(int.Parse(hit.Value));
                break;
            case "swipe_travel":
                if (_settings.TouchpadSwipeFingers != 0) Callbacks.OnSetTouchpadSwipeTravel?.Invoke(hit.Value);
                break;
            case "touchpad_settings":
                _statusMessage = SettingsWindowCalculator.BuildTouchpadGuide(_settings.TouchpadSwipeFingers);
                _statusIsError = false;
                Redraw();
                Callbacks.OnOpenTouchpadSettings?.Invoke();
                break;
            case "hotkey":
                _capturingAction = _capturingAction == hit.Action ? null : hit.Action;
                _statusMessage = _capturingAction is not null ? "割り当てたいショートカットキーを押してください（Esc でキャンセル）" : "";
                _statusIsError = false;
                Redraw();
                break;
            case "reset_hotkeys":
                if (Callbacks.OnResetHotkeys is not null)
                {
                    Callbacks.OnResetHotkeys();
                    return;
                }
                _statusMessage = "すべてのショートカットキーを既定値に戻しました";
                _statusIsError = false;
                Redraw();
                break;
            case "open_folder":
                Callbacks.OnOpenSettingsFolder?.Invoke();
                break;
            case "restart_app":
                Hide();
                Callbacks.OnRestartApp?.Invoke();
                break;
            case "close":
                Hide();
                break;
        }
    }

    private bool HandleKeyInput(uint vk)
    {
        if (_capturingAction is null)
        {
            if (vk == NativeMethods.VK_ESCAPE)
            {
                Hide();
                return true;
            }
            return false;
        }

        if (vk == NativeMethods.VK_ESCAPE)
        {
            _capturingAction = null;
            _statusMessage = "ショートカット変更をキャンセルしました";
            _statusIsError = false;
            Redraw();
            return true;
        }

        if (vk is NativeMethods.VK_CONTROL or NativeMethods.VK_MENU or NativeMethods.VK_SHIFT or NativeMethods.VK_LWIN or NativeMethods.VK_RWIN or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
        {
            return true;
        }

        var mods = HotkeyModifiers.None;
        if ((NativeMethods.GetKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0) mods |= HotkeyModifiers.Control;
        if ((NativeMethods.GetKeyState(NativeMethods.VK_MENU) & 0x8000) != 0) mods |= HotkeyModifiers.Alt;
        if ((NativeMethods.GetKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0) mods |= HotkeyModifiers.Shift;
        if (((NativeMethods.GetKeyState(NativeMethods.VK_LWIN) | NativeMethods.GetKeyState(NativeMethods.VK_RWIN)) & 0x8000) != 0) mods |= HotkeyModifiers.Win;

        if (!Hotkey.TryFromModifiersAndVk(mods, vk, out var newHotkey, out var err) || newHotkey is null)
        {
            _statusMessage = err ?? "無効なショートカットです";
            _statusIsError = true;
            Redraw();
            return true;
        }

        var action = _capturingAction.Value;
        _capturingAction = null;
        if (Callbacks.OnChangeHotkey is not null)
        {
            var (ok, saveErr) = Callbacks.OnChangeHotkey(action, newHotkey);
            // 成功時はコントローラ側 UpdateSettingsWindow が詳細メッセージ（保存失敗エラー含む）を更新済みのため上書きしない
            if (!ok)
            {
                _statusMessage = saveErr ?? "ショートカット変更に失敗しました";
                _statusIsError = true;
            }
        }
        Redraw();
        return true;
    }

    public void Dispose()
    {
        Hide();
        FreeBackBuffer();
        if (_hwnd != 0)
        {
            ClearAppIdentity();
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        DestroyWindowIcons();
        if (_classRegistered) { NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); _classRegistered = false; }
        if (_gdipStarted) { NativeMethods.GdiplusShutdown(_gdipToken); _gdipStarted = false; }
    }
}
