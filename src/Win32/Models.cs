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
    bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect, string? hideMode);
    /// <param name="maximized">記憶した最大化状態。null なら現在の状態を保つ。</param>
    bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect, string? hideMode, bool? maximized) =>
        MoveWindowToMonitor(window, targetMonitor, savedRect, hideMode);
    long GetForegroundWindow();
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
        int? settleMs = null,
        SlideLanding? landing = null);
    void CancelSpaceTransition();
    string LastTransitionBeginSource => "live_screen";
    bool IsPreCoverActive => false;
    void PreCaptureSpaceTransition(IReadOnlyList<PreCaptureTarget> targets, bool cacheable = true) { }
    void ShowPreCover(int timeoutMs = TransitionTimings.PreCoverTimeoutMs) { }
    void CancelPreCover(bool keepCapture = false) { }
    void SetPreCoverArmed(bool armed) { }
    bool IsTaskbarWindow(long hwnd) => false;
    void RefreshTaskbarRects() { }

    void PruneSpaceSnapshots(HashSet<int> validSpaceIds, HashSet<long>? validWindowHandles = null);
    void ClearFullSpaceSnapshots();
    void InvalidateSpaceSnapshot(int spaceId) { }
    void CaptureWindowPreview(long hwnd);

    bool IsOverviewVisible { get; }
    bool IsOverviewInteracting { get; }
    void OpenOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null);
    void UpdateOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null);
    void CloseOverview(bool animate = false, long focusHwnd = 0, Action? onBeforeHide = null);
    void RestoreOverviewFocus() { }
    void CancelOverviewCloseAnimation() { }

    void OpenSettingsWindow(AppSettings settings, bool startupEnabled);
    void UpdateSettingsWindow(AppSettings settings, bool startupEnabled, string? statusMessage = null, bool statusIsError = false);

    void SetOverviewHotkeyLabel(string label);
    void SetSpaceHotkeyLabels(string addLabel, string removeLabel);
    void SetTheme(string themeId);
    void SetStartupEnabled(bool enabled);
    void SetUpdateReadyLabel(string? versionLabel) { }
    void NotifyTray(string title, string text, bool warning = false);
    void ShowMessageBox(string title, string text, bool warning = false);
    void OpenFolder(string directory);
    void PostUiAction(Action action) => action();
    void RequestQuit();
}
