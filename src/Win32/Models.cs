using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Win32;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

/// <param name="Id">実行時のモニター名（\\.\DISPLAYn）。抜き差しで振り直されることがある。</param>
/// <param name="StableId">物理モニターを指す安定 ID（モニターのデバイスパス）。取れないときは null。</param>
public sealed record MonitorInfo(
    string Id,
    PixelRect Bounds,
    PixelRect WorkArea,
    bool IsPrimary = false,
    double DpiScale = 1.0,
    string? StableId = null)
{
    public string StableKey => string.IsNullOrWhiteSpace(StableId) ? Id : StableId;
}

public sealed record PreCaptureTarget(
    MonitorInfo Monitor,
    int SpaceId,
    IReadOnlyList<long> WindowHandles);

/// <summary>切替で表示した窓のうち、撮影前に着地を待つ窓と、最小化からの復帰を含むか。</summary>
public sealed record SlideLanding(
    IReadOnlyList<long> WindowHandles,
    bool RestoresMinimized,
    Action<IReadOnlyList<long>>? OnTimedOut = null);

/// <summary>スワイプ中に見せる、スペース 1 つ分の中身。</summary>
/// <param name="WindowHandles">記録した画面が今も使えるかを確かめるための、スペースの全ウィンドウ。</param>
/// <param name="Windows">画面に出ているはずのウィンドウと位置。先頭は切り替えると前面に出るもので、残りの順に意味はない。</param>
public sealed record SwipeFace(
    int SpaceId,
    IReadOnlyList<long> WindowHandles,
    IReadOnlyList<(long Hwnd, PixelRect Rect)> Windows);

/// <summary>スワイプを始めるモニターと、いまのスペース、その左右のスペース（なければ null）。</summary>
public sealed record SwipeScene(MonitorInfo Monitor, SwipeFace Current, SwipeFace? Left, SwipeFace? Right);

/// <summary>更新の確認から適用までの段階。トレイと設定画面のボタン表示を決める。</summary>
public enum UpdatePhase
{
    Idle,
    Checking,
    Ready,
    Applying,
}

/// <param name="Version">準備できた新しいバージョン（分かるときだけ）。</param>
public readonly record struct UpdateUiState(UpdatePhase Phase, string? Version = null)
{
    public static UpdateUiState Idle => new(UpdatePhase.Idle);
}

/// <summary>トレイメニューと設定画面のボタンに出す、更新の段階ごとの文言。</summary>
public static class UpdateUiText
{
    /// <returns>Apply: 「更新して再起動」項目（準備ができたときだけ）。Check: 確認項目。</returns>
    public static (string? Apply, string Check) TrayItems(UpdateUiState state) => state.Phase switch
    {
        UpdatePhase.Ready => (state.Version is { Length: > 0 } v ? $"更新して再起動（v{v}）" : "更新して再起動", "更新を確認"),
        UpdatePhase.Checking => (null, "更新を確認中…"),
        UpdatePhase.Applying => (null, "更新を適用中…"),
        _ => (null, "更新を確認"),
    };

    public static string SettingsButton(UpdatePhase phase) => phase switch
    {
        UpdatePhase.Ready => "更新して再起動",
        UpdatePhase.Checking => "確認中…",
        UpdatePhase.Applying => "更新中…",
        _ => "更新を確認",
    };
}

public static class TransitionTimings
{
    public const int SlideMinimizeCaptureSettleMs = 220;
    public const int PreCoverTimeoutMs = 180;
    public const double PreCaptureMaxAgeSeconds = 3.0;
    public const int FollowForegroundDelayMs = 60;
}

public interface IWindowHider
{
    bool Hide(WindowRef window);
    bool Show(WindowRef window);

    string HideMode => AppSettings.DefaultHideMode;
    void SetHideMode(string mode) { }
    void SetLog(Action<string>? log) { }
    bool HideWhileMoving(WindowRef window, Func<string, bool> move) => move(HideMode) || Hide(window);
    bool IsKeptMinimized(WindowRef window) => false;
    void ClearUserMinimized(long handle) { }
    bool WasShownInPlace(WindowRef window) => false;
    bool ParksWindows() => false;
    bool HasMinimizedHidden() => false;
    bool IsParked(WindowRef window) => false;
    bool ParkedRestoresMaximized(WindowRef window) => false;
    PixelRect? ParkedHomeRect(long hwnd, PixelRect? rect) => null;
    bool RetargetParked(WindowRef window, PixelRect rect) => false;
    void CheckParked() { }
}

public interface ITimerScheduler
{
    void SetOnce(string name, int delayMs, Action callback);
    void SetInterval(string name, int intervalMs, Action callback);
    void Cancel(string name);
    void CancelAll();
}

public interface IPlatformAdapter
{
    int OwnPid { get; }
    bool IsElevated { get; }

    IReadOnlyList<MonitorInfo> GetAllMonitors();
    MonitorInfo? MonitorFromCursor();
    MonitorInfo? MonitorFromWindow(long hwnd);
    IReadOnlyList<VisibleWindow> GetManageableWindows(int ownPid, List<WindowRef> skipped);
    bool IsSameWindowAlive(WindowRef window);
    string GetWindowTitle(long hwnd);
    string GetProcessDisplayName(int processId);
    PixelRect? GetWindowRect(long hwnd);
    PixelRect? GetWindowNormalRect(long hwnd) => GetWindowRect(hwnd);
    bool IsWindowMinimized(long hwnd) => false;
    bool IsWindowZoomed(long hwnd) => false;
    bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect = null) =>
        MoveWindowToMonitor(window, targetMonitor, savedRect, hideMode: null);
    bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect, string? hideMode) =>
        MoveWindowToMonitor(window, targetMonitor, savedRect, hideMode, maximized: null);
    /// <param name="maximized">記憶した最大化状態。null なら現在の状態を保つ。</param>
    bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect, string? hideMode, bool? maximized);
    long GetForegroundWindow();
    /// <summary>
    /// 持ち主（GW_OWNER）を近い順に最大 8 段たどった列。WS_POPUP を持たない所有窓（WPF・Electron 型のダイアログなど）は
    /// GA_ROOTOWNER では持ち主へ届かないため、こちらで 1 段ずつたどる。
    /// </summary>
    IReadOnlyList<long> GetOwnerChain(long hwnd) => [];
    /// <summary>モーダルなダイアログ待ちなどで入力を受け付けない窓なら false。</summary>
    bool IsWindowEnabled(long hwnd) => true;
    /// <summary>窓を作ったスレッドの ID。取れなければ 0。</summary>
    int GetWindowThreadId(long hwnd) => 0;
    bool TryActivateWindow(long hwnd, bool restoreMinimized = true, bool behindOverlay = false);
    bool LockForeground(bool locked) => false;
    int RegisterHotkey(int hotkeyId, Hotkey hotkey);
    void UnregisterHotkey(int hotkeyId);

    void ShowOverlay(MonitorInfo monitor, SpaceStatus status, string? message = null);
    void BeginSpaceTransition(
        MonitorInfo monitor,
        int direction,
        int sourceSpaceId = 0,
        IEnumerable<long>? sourceWindowHandles = null,
        bool cacheSourceSnapshot = true,
        bool preferCachedSource = false);
    void AnimateSpaceTransition(
        int targetSpaceId = 0,
        IEnumerable<long>? targetWindowHandles = null,
        Action? onPanStarted = null,
        Action? onFinished = null,
        SlideLanding? landing = null);
    void CancelSpaceTransition();
    /// <summary>スペースを切り替える横スワイプを読み取る指の本数。0 なら読み取らない。</summary>
    bool SetTouchpadSwipe(int fingers) => false;
    /// <summary>指に追従する表示が出ている間（離して落ち着くまでを含む）。</summary>
    bool IsSwipeActive => false;
    /// <summary>指に追従する表示を出す。前のスワイプの表示がまだ動いていれば、その位置からつかみ直す。</summary>
    /// <param name="startedMs">指が動き始めた時刻。</param>
    bool BeginSwipe(SwipeScene scene, double startedMs, double travelMm) => false;
    void DragSwipe(double offsetMm, double timeMs) { }
    /// <summary>指を離す。返すのは行き先（左 -1、そのまま 0、右 1）。0 以外なら <see cref="LandSwipe"/> か <see cref="ReturnSwipe"/> を続けて呼ぶ。</summary>
    int ReleaseSwipe(double offsetMm, double velocityMmPerSec) => 0;
    /// <summary>切り替え先のウィンドウを出し終えたので、着地を待って表示を外す。</summary>
    void LandSwipe(int slot, SlideLanding? landing, Action? onFinished) { }
    /// <summary>切り替えずに、いまのスペースへ戻す。</summary>
    void ReturnSwipe() { }
    /// <summary>キーやクリックを伴わない操作のあとでも、次の前面化が Windows に認められるようにする。</summary>
    void ClaimForegroundRight() { }
    string LastTransitionBeginSource => "live_screen";
    bool IsPreCoverActive => false;
    void PreCaptureSpaceTransition(IReadOnlyList<PreCaptureTarget> targets, bool cacheable = true) { }
    void ShowPreCover(int timeoutMs = TransitionTimings.PreCoverTimeoutMs) { }
    void CancelPreCover(bool keepCapture = false) { }
    void SetPreCoverArmed(bool armed) { }
    bool IsTaskbarWindow(long hwnd) => false;
    /// <summary>Windows の Alt+Tab / Win+Tab タスクスイッチャー等のシェル切替 UI ウィンドウなら true。</summary>
    bool IsTaskSwitcherWindow(long hwnd) => false;
    /// <summary>Windows 11 の遷移中ステージング窓 (ForegroundStaging) なら true。</summary>
    bool IsForegroundStagingWindow(long hwnd) => false;
    /// <summary>自プロセス（設定ウィンドウ・トレイメニュー等）が所有するウィンドウなら true。</summary>
    bool IsOwnProcessWindow(long hwnd) => false;
    /// <summary>最後のユーザー入力（キーボード・マウス）のシステムティック（ms）。取得不能時は null。</summary>
    uint? GetLastInputTick() => null;
    /// <summary>現在のシステムティック（ms、GetLastInputTick と同基準）。取得不能時は null。</summary>
    uint? GetCurrentTickCount() => null;
    /// <summary>Alt+Tab / Alt+Esc のウィンドウ切替キーが押下中または直前の隠蔽以降に押されたなら true。</summary>
    bool IsWindowSwitchKeyActiveOrPressed() => false;
    /// <summary>隠蔽操作前の Alt/Tab/Esc 押下ラッチを掃き出す。</summary>
    void ClearWindowSwitchKeyLatch() { }
    /// <summary>GA_ROOT 相当のトップレベル祖先 HWND（UWP の CoreWindow → ApplicationFrameWindow 解決用）。</summary>
    long GetRootWindow(long hwnd) => hwnd;
    /// <summary>GA_ROOTOWNER 相当のルート所有者 HWND。</summary>
    long GetRootOwnerWindow(long hwnd) => hwnd;
    void RefreshTaskbarRects() { }

    void PruneSpaceSnapshots(HashSet<int> validSpaceIds, HashSet<long>? validWindowHandles = null);
    void ClearFullSpaceSnapshots();
    void InvalidateSpaceSnapshot(int spaceId) { }
    void CaptureWindowPreview(long hwnd);
    /// <summary>直前に撮ったプレビューがなければ撮る。ドラッグ開始時に撮った画像があるドロップでは撮り直さない。</summary>
    void EnsureWindowPreview(long hwnd) => CaptureWindowPreview(hwnd);

    bool IsOverviewVisible { get; }
    bool IsOverviewInteracting { get; }
    void OpenOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null);
    void UpdateOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null);
    void CloseOverview(bool animate = false, long focusHwnd = 0, Action? onBeforeHide = null);
    /// <summary>
    /// クリックしたスペースのカードを起点に、そのスペースの画面全体へ広げながら一覧を閉じる。
    /// <paramref name="states"/> は切替後の状態。広げられないモニターや環境では通常の閉じ方になる。
    /// </summary>
    void CloseOverviewIntoSpace(IReadOnlyList<OverviewState> states, string monitorId, int spaceId, long focusHwnd, Action? onBeforeHide) =>
        CloseOverview(true, focusHwnd, onBeforeHide);
    void RestoreOverviewFocus() { }
    void CancelOverviewCloseAnimation() { }
    /// <summary>スペース一覧の吸い込み・出現アニメが動いている間は処理を後ろへ回し、終わってから実行する。</summary>
    void RunAfterOverviewAnimations(Action action) => action();

    /// <summary>はじめての案内のカードを出す。出ていれば中身を差し替える。前面のウィンドウは変えない。</summary>
    /// <returns>出せなければ false。</returns>
    bool ShowTutorial(TutorialView view, MonitorInfo monitor) => false;
    void HideTutorial() { }

    void OpenSettingsWindow(AppSettings settings, bool startupEnabled);
    void UpdateSettingsWindow(AppSettings settings, bool startupEnabled, string? statusMessage = null, bool statusIsError = false);

    void SetOverviewHotkeyLabel(string label);
    void SetSpaceHotkeyLabels(string addLabel, string removeLabel);
    void SetTheme(string themeId);
    void SetStartupEnabled(bool enabled);
    void SetUpdateState(UpdateUiState state) { }
    void SetLastUpdateCheckTime(DateTimeOffset? checkedAt) { }
    void NotifyTray(string title, string text, bool warning = false);
    void ShowMessageBox(string title, string text, bool warning = false);
    void OpenFolder(string directory);
    void PostUiAction(Action action) => action();
    void RequestQuit();
}
