using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed partial class SpacesControllerTests
{
    private sealed class FakeTimerScheduler : ITimerScheduler
    {
        public readonly Dictionary<string, Action> PendingOnce = [];
        public readonly Dictionary<string, Action> Intervals = [];

        public void SetOnce(string name, int delayMs, Action callback) => PendingOnce[name] = callback;
        public void SetInterval(string name, int intervalMs, Action callback) => Intervals[name] = callback;
        public void Cancel(string name) { PendingOnce.Remove(name); Intervals.Remove(name); }
        public void CancelAll() { PendingOnce.Clear(); Intervals.Clear(); }

        public void FireOnce(string name)
        {
            if (PendingOnce.Remove(name, out var cb)) cb();
        }

        public void FireInterval(string name)
        {
            if (Intervals.TryGetValue(name, out var cb)) cb();
        }
    }

    private sealed class FakeWindowHider : IWindowHider
    {
        public readonly HashSet<long> HiddenHandles = [];
        public readonly HashSet<long> ParkedHandles = [];
        public readonly HashSet<long> FailShowHandles = [];
        public readonly HashSet<long> KeptMinimizedHandles = [];
        public readonly List<long> HideCalls = [];
        public readonly List<long> ShowCalls = [];
        public readonly List<long> ClearedUserMinimized = [];
        public Action<long>? OnHideCallback { get; set; }
        public bool ParkEnabled { get; set; } = true;
        public string HideMode { get; private set; } = AppSettings.DefaultHideMode;

        public void SetHideMode(string hideMode) => HideMode = AppSettings.NormalizeHideMode(hideMode);

        public bool Hide(WindowRef window)
        {
            HideCalls.Add(window.Handle);
            OnHideCallback?.Invoke(window.Handle);
            HiddenHandles.Add(window.Handle);
            if (HideMode == AppSettings.HideModeMinimize && ParkEnabled) ParkedHandles.Add(window.Handle);
            else ParkedHandles.Remove(window.Handle);
            return true;
        }

        public bool Show(WindowRef window)
        {
            ShowCalls.Add(window.Handle);
            if (FailShowHandles.Contains(window.Handle)) return false;
            HiddenHandles.Remove(window.Handle);
            ParkedHandles.Remove(window.Handle);
            return true;
        }

        public bool IsParked(WindowRef window) => ParkedHandles.Contains(window.Handle);
        public bool IsKeptMinimized(WindowRef window) => KeptMinimizedHandles.Contains(window.Handle);
        public void ClearUserMinimized(long hwnd)
        {
            ClearedUserMinimized.Add(hwnd);
            KeptMinimizedHandles.Remove(hwnd);
        }
        public bool ParksWindows() => ParkEnabled && HideMode == AppSettings.HideModeMinimize;
        public bool HasMinimizedHidden() => HideMode == AppSettings.HideModeMinimize && HiddenHandles.Except(ParkedHandles).Any();
    }

    private sealed class FakePlatform : IPlatformAdapter
    {
        private readonly FakeWindowHider _hider;
        public FakePlatform(FakeWindowHider hider) => _hider = hider;

        public int OwnPid => 9999;
        public bool IsElevated => false;
        public List<MonitorInfo> Monitors { get; } =
        [
            new("M1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), IsPrimary: true, DpiScale: 1.0),
            new("M2", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1040), IsPrimary: false, DpiScale: 1.0),
        ];
        public List<VisibleWindow> AllWindows { get; } = [];
        public MonitorInfo? CursorMonitor { get; set; }
        public long ForegroundHwnd { get; set; }
        public string ActiveTheme { get; private set; } = AppSettings.DefaultTheme;
        public bool StartupEnabled { get; private set; }
        public bool IsOverviewVisible { get; private set; }
        public bool IsOverviewInteracting => false;
        public bool IsPreCoverActive { get; set; }
        public bool PreCoverArmed { get; private set; }
        public string LastTransitionBeginSource { get; set; } = "";
        public List<UpdateUiState> UpdateStates { get; } = [];
        public UpdateUiState UpdateState => UpdateStates.Count > 0 ? UpdateStates[^1] : UpdateUiState.Idle;
        public DateTimeOffset? LastUpdateCheckTime { get; private set; }
        public HashSet<int> RegisteredHotkeyIds { get; } = [];
        public bool QuitRequested { get; private set; }
        public int SlideBeginCount { get; private set; }
        public int SlideAnimateCount { get; private set; }
        public int SlideCancelCount { get; private set; }
        public List<long> ActivatedHandles { get; } = [];
        public List<long> CapturedPreviews { get; } = [];
        public List<string> Events { get; } = [];
        public List<string> OverlayMessages { get; } = [];
        public List<(string Title, string Text, bool Warning)> Notifications { get; } = [];
        public List<(long Hwnd, string TargetMonitor)> Relocations { get; } = [];
        public List<(long Hwnd, string TargetMonitor, PixelRect? SavedRect, bool? Maximized)> Moves { get; } = [];
        public Dictionary<long, PixelRect> WindowRects { get; } = [];
        public HashSet<long> ZoomedHandles { get; } = [];
        public HashSet<long> MinimizedHandles { get; } = [];
        public SlideLanding? LastLanding { get; private set; }
        public List<(string? Status, bool IsError)> SettingsStatusUpdates { get; } = [];
        public IReadOnlyList<OverviewState>? LastOverviewStates { get; private set; }

        public IReadOnlyList<MonitorInfo> GetAllMonitors() => Monitors;
        public MonitorInfo? MonitorFromCursor() => CursorMonitor ?? Monitors.FirstOrDefault();
        public MonitorInfo? MonitorFromWindow(long hwnd)
        {
            var found = AllWindows.FirstOrDefault(w => w.Window.Handle == hwnd);
            return found.Window.Handle != 0 ? Monitors.FirstOrDefault(m => m.Id == found.MonitorId) : Monitors.FirstOrDefault();
        }

        public IReadOnlyList<VisibleWindow> GetManageableWindows(int ownPid, List<WindowRef> skipped) =>
            AllWindows.Where(w => !_hider.HiddenHandles.Contains(w.Window.Handle) || _hider.ParkedHandles.Contains(w.Window.Handle))
                .Select(w => w with { IsParked = _hider.ParkedHandles.Contains(w.Window.Handle) })
                .ToList();

        public bool IsSameWindowAlive(WindowRef window) => AllWindows.Any(w => w.Window == window);
        public string GetWindowTitle(long hwnd) => $"Window {hwnd}";
        public string GetProcessDisplayName(int processId) => $"Proc{processId}";
        public PixelRect? GetWindowRect(long hwnd) => WindowRects.TryGetValue(hwnd, out var r) ? r : new(100, 100, 1000, 700);
        public PixelRect? GetWindowNormalRect(long hwnd) => GetWindowRect(hwnd);
        public bool IsWindowZoomed(long hwnd) => ZoomedHandles.Contains(hwnd);
        public bool IsWindowMinimized(long hwnd) => MinimizedHandles.Contains(hwnd);
        public bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect, string? hideMode, bool? maximized)
        {
            Relocations.Add((window.Handle, targetMonitor.Id));
            Moves.Add((window.Handle, targetMonitor.Id, savedRect, maximized));
            var idx = AllWindows.FindIndex(w => w.Window.Handle == window.Handle);
            if (idx >= 0) AllWindows[idx] = new VisibleWindow(window, targetMonitor.Id);
            if (savedRect is { } r && !ZoomedHandles.Contains(window.Handle)) WindowRects[window.Handle] = r;
            if (maximized == true) ZoomedHandles.Add(window.Handle);
            if (maximized == false) ZoomedHandles.Remove(window.Handle);
            return true;
        }
        public long GetForegroundWindow() => ForegroundHwnd;
        public Dictionary<long, List<long>> OwnerChains { get; } = [];
        public HashSet<long> DisabledHandles { get; } = [];
        public Dictionary<long, int> ThreadIds { get; } = [];
        public HashSet<long> TaskSwitcherHandles { get; } = [];
        public HashSet<long> ForegroundStagingHandles { get; } = [];
        public HashSet<long> OwnProcessHandles { get; } = [];
        public uint? LastInputTick { get; set; }
        public uint? CurrentTickCount { get; set; }
        public bool WindowSwitchKeyActive { get; set; }
        public bool DeferSlideFinish { get; set; }
        public Action? PendingSlideFinish { get; private set; }
        public Dictionary<long, long> RootWindows { get; } = [];
        public Dictionary<long, long> RootOwnerWindows { get; } = [];
        public List<(string MonitorId, bool CacheSource, bool PreferCached)> TransitionBegins { get; } = [];
        public IReadOnlyList<long> GetOwnerChain(long hwnd) => OwnerChains.TryGetValue(hwnd, out var chain) ? chain : [];
        public bool IsTaskSwitcherWindow(long hwnd) => TaskSwitcherHandles.Contains(hwnd);
        public bool IsForegroundStagingWindow(long hwnd) => ForegroundStagingHandles.Contains(hwnd);
        public bool IsOwnProcessWindow(long hwnd) => OwnProcessHandles.Contains(hwnd);
        public uint? GetLastInputTick() => LastInputTick;
        public uint? GetCurrentTickCount() => CurrentTickCount;
        public bool IsWindowSwitchKeyActiveOrPressed() => WindowSwitchKeyActive;
        public void ClearWindowSwitchKeyLatch() => WindowSwitchKeyActive = false;
        public long GetRootWindow(long hwnd) => RootWindows.TryGetValue(hwnd, out var r) ? r : hwnd;
        public long GetRootOwnerWindow(long hwnd) => RootOwnerWindows.TryGetValue(hwnd, out var r) ? r : hwnd;
        public bool IsWindowEnabled(long hwnd) => !DisabledHandles.Contains(hwnd);
        public int GetWindowThreadId(long hwnd) => ThreadIds.TryGetValue(hwnd, out var tid) ? tid : 0;
        public bool TryActivateWindow(long hwnd, bool restoreMinimized = true, bool behindOverlay = false)
        {
            ActivatedHandles.Add(hwnd);
            ForegroundHwnd = hwnd;
            return true;
        }
        public HashSet<int> TakenHotkeyIds { get; } = [];
        public int RegisterHotkey(int hotkeyId, Hotkey hotkey)
        {
            if (TakenHotkeyIds.Contains(hotkeyId)) return 1409;
            RegisteredHotkeyIds.Add(hotkeyId);
            return 0;
        }
        public void UnregisterHotkey(int hotkeyId) => RegisteredHotkeyIds.Remove(hotkeyId);
        public void ShowOverlay(MonitorInfo monitor, SpaceStatus status, string? message = null)
        {
            Events.Add($"hud:{monitor.Id}:{status.Current}/{status.Total}");
            if (message is not null) OverlayMessages.Add(message);
        }
        public void PreCaptureSpaceTransition(IReadOnlyList<PreCaptureTarget> targets, bool cacheable = true) =>
            Events.Add($"precapture:{targets.Count}");
        public void ShowPreCover(int timeoutMs = TransitionTimings.PreCoverTimeoutMs)
        {
            IsPreCoverActive = true;
            Events.Add("precover_show");
        }
        public void CancelPreCover(bool keepCapture = false)
        {
            IsPreCoverActive = false;
            Events.Add("precover_cancel");
        }
        public void SetPreCoverArmed(bool armed) => PreCoverArmed = armed;
        public void BeginSpaceTransition(MonitorInfo monitor, int direction, int sourceSpaceId = 0, IEnumerable<long>? sourceWindowHandles = null, bool cacheSourceSnapshot = true, bool preferCachedSource = false)
        {
            SlideBeginCount++;
            IsPreCoverActive = false;
            TransitionBegins.Add((monitor.Id, cacheSourceSnapshot, preferCachedSource));
            Events.Add($"slide_begin:{monitor.Id}");
        }
        public void AnimateSpaceTransition(int targetSpaceId = 0, IEnumerable<long>? targetWindowHandles = null, Action? onPanStarted = null, Action? onFinished = null, SlideLanding? landing = null)
        {
            SlideAnimateCount++;
            LastLanding = landing;
            Events.Add("slide_pan_start");
            onPanStarted?.Invoke();
            if (DeferSlideFinish)
            {
                PendingSlideFinish = onFinished;
                return;
            }
            Events.Add("slide_finish");
            onFinished?.Invoke();
        }
        public void CancelSpaceTransition() => SlideCancelCount++;

        // 指に追従する表示。離したときの行き先はテストが決める
        public bool IsSwipeActive { get; set; }
        public bool SwipeAvailable { get; set; } = true;
        public int SwipeReleaseSlot { get; set; }
        public int TouchpadSwipeFingers { get; private set; } = -1;
        public SwipeScene? LastSwipeScene { get; private set; }
        public double LastSwipeTravelMm { get; private set; }
        public Action? PendingSwipeFinish { get; private set; }
        public bool TouchpadPresent { get; set; } = true;
        public bool SetTouchpadSwipe(int fingers)
        {
            TouchpadSwipeFingers = fingers;
            return fingers != 0 && TouchpadPresent;
        }
        public void ClaimForegroundRight() => Events.Add("claim_foreground");
        public bool BeginSwipe(SwipeScene scene, double startedMs, double travelMm)
        {
            LastSwipeScene = scene;
            LastSwipeTravelMm = travelMm;
            Events.Add($"swipe_begin:{startedMs}");
            return IsSwipeActive = SwipeAvailable;
        }
        public void DragSwipe(double offsetMm, double timeMs) => Events.Add($"swipe_drag:{offsetMm}@{timeMs}");
        public int ReleaseSwipe(double offsetMm, double velocityMmPerSec)
        {
            Events.Add($"swipe_release:{offsetMm}:{velocityMmPerSec}");
            return SwipeReleaseSlot;
        }
        public void LandSwipe(int slot, SlideLanding? landing, Action? onFinished)
        {
            Events.Add($"swipe_land:{slot}");
            LastLanding = landing;
            PendingSwipeFinish = onFinished;
        }
        public void ReturnSwipe() => Events.Add("swipe_return");
        public void PruneSpaceSnapshots(HashSet<int> validSpaceIds, HashSet<long>? validWindowHandles = null) { }
        public void ClearFullSpaceSnapshots() { }
        public void InvalidateSpaceSnapshot(int spaceId) { }
        public void CaptureWindowPreview(long hwnd)
        {
            CapturedPreviews.Add(hwnd);
            Events.Add($"capture_preview:{hwnd}");
        }
        public void OpenOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
        {
            LastOverviewStates = states;
            IsOverviewVisible = true;
        }
        public int OverviewUpdateCount { get; private set; }
        public List<(string MonitorId, int SpaceId, long FocusHwnd, IReadOnlyList<OverviewState> States)> ExpandCloses { get; } = [];
        public void UpdateOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
        {
            OverviewUpdateCount++;
            LastOverviewStates = states;
        }
        public void CloseOverview(bool animate = false, long focusHwnd = 0, Action? onBeforeHide = null)
        {
            onBeforeHide?.Invoke();
            IsOverviewVisible = false;
        }
        public void CloseOverviewIntoSpace(IReadOnlyList<OverviewState> states, string monitorId, int spaceId, long focusHwnd, Action? onBeforeHide)
        {
            ExpandCloses.Add((monitorId, spaceId, focusHwnd, states));
            CloseOverview(animate: true, focusHwnd, onBeforeHide);
        }
        public int SettingsOpenCount { get; private set; }
        public void OpenSettingsWindow(AppSettings settings, bool startupEnabled) => SettingsOpenCount++;
        public bool TutorialAvailable { get; set; } = true;
        public TutorialView? Tutorial { get; private set; }
        public string? TutorialMonitorId { get; private set; }
        public bool ShowTutorial(TutorialView view, MonitorInfo monitor)
        {
            if (!TutorialAvailable) return false;
            (Tutorial, TutorialMonitorId) = (view, monitor.Id);
            return true;
        }
        public void HideTutorial() => Tutorial = null;
        public void UpdateSettingsWindow(AppSettings settings, bool startupEnabled, string? statusMessage = null, bool statusIsError = false) =>
            SettingsStatusUpdates.Add((statusMessage, statusIsError));
        public void SetOverviewHotkeyLabel(string label) { }
        public void SetSpaceHotkeyLabels(string addLabel, string removeLabel) { }
        public void SetTheme(string themeId)
        {
            ActiveTheme = themeId;
            Events.Add($"set_theme:{themeId}");
        }
        public void SetStartupEnabled(bool enabled) => StartupEnabled = enabled;
        public void SetUpdateState(UpdateUiState state) => UpdateStates.Add(state);
        public void SetLastUpdateCheckTime(DateTimeOffset? checkedAt) => LastUpdateCheckTime = checkedAt;
        public void NotifyTray(string title, string text, bool warning = false) => Notifications.Add((title, text, warning));
        public void ShowMessageBox(string title, string text, bool warning = false) { }
        public void OpenFolder(string directory) { }
        public void RequestQuit() => QuitRequested = true;
    }

    private static void UseStableIds(FakePlatform platform)
    {
        platform.Monitors[0] = platform.Monitors[0] with { StableId = "panel-a" };
        platform.Monitors[1] = platform.Monitors[1] with { StableId = "panel-b" };
    }

    private static MonitorInfo Unplug(FakePlatform platform, string monitorId)
    {
        var removed = platform.Monitors.Single(m => m.Id == monitorId);
        platform.Monitors.Remove(removed);
        var primary = platform.Monitors.Single(m => m.IsPrimary).Id;
        for (var i = 0; i < platform.AllWindows.Count; i++)
        {
            if (platform.AllWindows[i].MonitorId == monitorId)
            {
                platform.AllWindows[i] = platform.AllWindows[i] with { MonitorId = primary };
            }
        }
        return removed;
    }

    private static void SettleDisplayChange(SpacesController ctrl, FakeTimerScheduler timers)
    {
        ctrl.HandleDisplayChange();
        timers.FireOnce("ctrl_display_debounce");
    }

    private static long[][] SpaceWindows(SpacesController ctrl, string monitorId) =>
        ctrl.Manager.GetMonitorSnapshot(monitorId).Spaces.Select(s => s.Windows.Select(w => w.Handle).ToArray()).ToArray();

    private static TopologySnapshot? SavedTopology(SessionLayoutStore store, string key) =>
        store.Load(expectedSessionId: 3) is { } dto ? SessionLayoutStore.ReadTopologies(dto).FirstOrDefault(t => t.Key == key) : null;

    [Fact]
    public void Going_Back_And_Forth_Between_One_Two_And_Three_Monitors_Restores_Each_Arrangement_Even_With_Restart_Restore_Off()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            UseStableIds(platform);
            platform.Monitors.Add(new("M3", new PixelRect(3840, 0, 5760, 1080), new PixelRect(3840, 0, 5760, 1040), IsPrimary: false, DpiScale: 1.0, StableId: "panel-c"));
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            var w3 = new WindowRef(30, 3, "App3");
            var w4 = new WindowRef(40, 4, "App4");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            platform.AllWindows.Add(new(w3, "M3"));

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults() with { RestoreLayoutOnRestart = false },
                Path.Combine(dir, "settings.json"),
                new SessionLayoutStore(Path.Combine(dir, "session-layout.json")), sessionId: 3);

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M3");
            platform.AllWindows.Add(new(w4, "M3"));
            ctrl.Reconcile(showNotice: false);

            var third = Unplug(platform, "M3");
            SettleDisplayChange(ctrl, timers);
            var second = Unplug(platform, "M2");
            SettleDisplayChange(ctrl, timers);

            var merged = ctrl.Manager.GetMonitorSnapshot("M1").Spaces;
            ctrl.OnOverviewReorderSpace("M1", merged[^1].SpaceId, 0);
            ctrl.Reconcile(showNotice: false);
            var arrangedForOne = SpaceWindows(ctrl, "M1");
            Assert.Equal(merged[^1].Windows.Select(w => w.Handle).ToArray(), arrangedForOne[0]);

            platform.Monitors.Add(second with { Id = "M6" });
            SettleDisplayChange(ctrl, timers);
            Assert.Equal([[w2.Handle]], SpaceWindows(ctrl, "M6"));

            platform.Monitors.Add(third with { Id = "M7" });
            platform.OverlayMessages.Clear();
            SettleDisplayChange(ctrl, timers);
            Assert.Equal([[w1.Handle]], SpaceWindows(ctrl, "M1"));
            Assert.Equal([[w2.Handle]], SpaceWindows(ctrl, "M6"));
            Assert.Equal([[w3.Handle], [w4.Handle]], SpaceWindows(ctrl, "M7"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M7"));
            Assert.Contains("モニター構成に合わせてスペースを復元しました", platform.OverlayMessages);

            Unplug(platform, "M6");
            Unplug(platform, "M7");
            platform.OverlayMessages.Clear();
            SettleDisplayChange(ctrl, timers);

            Assert.Equal(arrangedForOne, SpaceWindows(ctrl, "M1"));
            Assert.Contains("モニター構成に合わせてスペースを復元しました", platform.OverlayMessages);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static (SpacesController Ctrl, FakePlatform Platform, FakeWindowHider Hider, FakeTimerScheduler Timers, SessionLayoutStore Store) NewTwoMonitorController(string dir)
    {
        var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));
        var hider = new FakeWindowHider();
        var platform = new FakePlatform(hider);
        var timers = new FakeTimerScheduler();
        UseStableIds(platform);
        var ctrl = new SpacesController(
            new SpaceManager(), platform, hider, timers,
            new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(),
            Path.Combine(dir, "settings.json"), store, sessionId: 3);
        return (ctrl, platform, hider, timers, store);
    }

    [Fact]
    public void Reconnected_Monitor_Gets_Window_Positions_Sizes_And_Maximized_State_Back_Relative_To_Its_Work_Area()
    {
        var dir = NewTempDir();
        try
        {
            var (ctrl, platform, _, timers, _) = NewTwoMonitorController(dir);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            var w3 = new WindowRef(30, 3, "App3");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            platform.AllWindows.Add(new(w3, "M2"));
            platform.WindowRects[w2.Handle] = new PixelRect(2000, 50, 2900, 650);
            platform.WindowRects[w3.Handle] = new PixelRect(2100, 80, 3000, 700);
            ctrl.Start();
            platform.ZoomedHandles.Add(w3.Handle);
            platform.WindowRects[w3.Handle] = new PixelRect(1920, 0, 3840, 1040);
            ctrl.Reconcile(showNotice: false);

            var external = Unplug(platform, "M2");
            platform.WindowRects[w2.Handle] = new PixelRect(100, 100, 1000, 700);
            SettleDisplayChange(ctrl, timers);
            platform.Moves.Clear();
            platform.Monitors.Add(external with { Id = "M5", WorkArea = new PixelRect(1968, 0, 3840, 1080) });
            SettleDisplayChange(ctrl, timers);

            Assert.Contains((w2.Handle, "M5", (PixelRect?)new PixelRect(2048, 50, 2948, 650), (bool?)false), platform.Moves);
            Assert.Contains((w3.Handle, "M5", (PixelRect?)new PixelRect(2148, 80, 3048, 700), (bool?)true), platform.Moves);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Maximized_Window_On_An_Unaffected_Monitor_Is_Left_As_It_Is_When_A_Layout_Is_Restored()
    {
        var dir = NewTempDir();
        try
        {
            var (ctrl, platform, _, timers, _) = NewTwoMonitorController(dir);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            platform.ZoomedHandles.Add(w1.Handle);
            platform.WindowRects[w1.Handle] = new PixelRect(0, 0, 1920, 1040);
            ctrl.Start();

            var external = Unplug(platform, "M2");
            SettleDisplayChange(ctrl, timers);
            platform.Monitors.Add(external with { Id = "M5" });
            SettleDisplayChange(ctrl, timers);

            Assert.DoesNotContain(platform.Moves, m => m.Hwnd == w1.Handle);
            Assert.Contains(platform.Moves, m => m.Hwnd == w2.Handle && m.TargetMonitor == "M5");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Monitor_Renumbered_Without_Changing_The_Setup_Keeps_The_Remembered_Placement_Of_Its_Hidden_Windows()
    {
        var dir = NewTempDir();
        try
        {
            var (ctrl, platform, hider, timers, store) = NewTwoMonitorController(dir);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            platform.WindowRects[w2.Handle] = new PixelRect(2000, 50, 2900, 650);
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M2");
            Assert.Contains(w2.Handle, hider.HiddenHandles);

            var m2 = platform.Monitors.Single(m => m.Id == "M2");
            platform.Monitors[platform.Monitors.IndexOf(m2)] = m2 with { Id = "M5" };
            for (var i = 0; i < platform.AllWindows.Count; i++)
            {
                if (platform.AllWindows[i].MonitorId == "M2") platform.AllWindows[i] = platform.AllWindows[i] with { MonitorId = "M5" };
            }
            SettleDisplayChange(ctrl, timers);
            ctrl.Shutdown(saveSessionLayout: true);

            var saved = SavedTopology(store, TopologyKey.From(["panel-a", "panel-b"])!);
            Assert.NotNull(saved);
            var remembered = saved.Monitors.Single(m => m.StableId == "panel-b").Spaces.SelectMany(s => s.Windows).Single(w => w.Window == w2);
            Assert.Equal(new SavedRect(80, 50, 900, 600), remembered.Rect);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Resolution_Change_On_The_Same_Monitors_Leaves_Windows_Where_Windows_Put_Them()
    {
        var dir = NewTempDir();
        try
        {
            var (ctrl, platform, _, timers, _) = NewTwoMonitorController(dir);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            platform.WindowRects[w1.Handle] = new PixelRect(200, 100, 1400, 900);
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M2");

            platform.Monitors[0] = platform.Monitors[0] with { Bounds = new PixelRect(0, 0, 1600, 900), WorkArea = new PixelRect(0, 0, 1600, 860) };
            platform.WindowRects[w1.Handle] = new PixelRect(100, 50, 1300, 850);
            platform.Moves.Clear();
            platform.OverlayMessages.Clear();
            SettleDisplayChange(ctrl, timers);

            Assert.Empty(platform.Moves);
            Assert.DoesNotContain("モニター構成に合わせてスペースを復元しました", platform.OverlayMessages);
            Assert.Equal([[10L]], SpaceWindows(ctrl, "M1"));
            Assert.Equal([[20L], []], SpaceWindows(ctrl, "M2"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Space_Added_Just_Before_Unplugging_Comes_Back_With_The_Monitor()
    {
        var dir = NewTempDir();
        try
        {
            var (ctrl, platform, _, timers, _) = NewTwoMonitorController(dir);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M2");

            var external = Unplug(platform, "M2");
            SettleDisplayChange(ctrl, timers);
            platform.Monitors.Add(external with { Id = "M5" });
            SettleDisplayChange(ctrl, timers);

            Assert.Equal([[20L], []], SpaceWindows(ctrl, "M5"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M5"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Layout_Remembered_Before_A_Display_Change_Is_Not_Overwritten_While_It_Settles()
    {
        var dir = NewTempDir();
        try
        {
            var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            UseStableIds(platform);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            var w3 = new WindowRef(30, 3, "App3");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(),
                Path.Combine(dir, "settings.json"), store, sessionId: 3);
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M2");
            platform.AllWindows.Add(new(w3, "M2"));
            ctrl.Reconcile(showNotice: false);

            Unplug(platform, "M2");
            ctrl.HandleDisplayChange();
            ctrl.AddSpaceOnTargetMonitor("M1");
            ctrl.Reconcile(showNotice: false);
            ctrl.Shutdown(saveSessionLayout: true);

            var saved = store.Load(expectedSessionId: 3);
            Assert.NotNull(saved);
            var topologies = SessionLayoutStore.ReadTopologies(saved);
            var two = Assert.Single(topologies);
            Assert.Equal(TopologyKey.From(["panel-a", "panel-b"]), two.Key);
            var external = two.Monitors.Single(m => m.StableId == "panel-b");
            Assert.Equal(1, external.ActiveIndex);
            Assert.Equal([[w2.Handle], [w3.Handle]], external.Spaces.Select(s => s.Windows.Select(w => w.Window.Handle).ToArray()));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Rapid_Display_Changes_Apply_Only_The_Final_Monitor_Setup()
    {
        var dir = NewTempDir();
        try
        {
            var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            UseStableIds(platform);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            var w3 = new WindowRef(30, 3, "App3");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(),
                Path.Combine(dir, "settings.json"), store, sessionId: 3);
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M2");
            platform.AllWindows.Add(new(w3, "M2"));
            ctrl.Reconcile(showNotice: false);

            var external = Unplug(platform, "M2");
            ctrl.HandleDisplayChange();
            platform.Monitors.Add(external with { Id = "M5" });
            ctrl.HandleDisplayChange();
            timers.FireOnce("ctrl_display_debounce");

            Assert.False(timers.PendingOnce.ContainsKey("ctrl_display_debounce"));
            Assert.Equal([[w2.Handle], [w3.Handle]], SpaceWindows(ctrl, "M5"));
            Assert.Equal([[w1.Handle]], SpaceWindows(ctrl, "M1"));

            ctrl.Shutdown(saveSessionLayout: true);
            Assert.Null(SavedTopology(store, TopologyKey.From(["panel-a"])!));
            Assert.NotNull(SavedTopology(store, TopologyKey.From(["panel-a", "panel-b"])!));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Reconnecting_A_Monitor_Under_A_New_Number_Brings_Its_Spaces_Back_Even_With_Restart_Restore_Off()
    {
        var dir = NewTempDir();
        try
        {
            var layoutPath = Path.Combine(dir, "session-layout.json");
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            UseStableIds(platform);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            var w3 = new WindowRef(30, 3, "App3");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults() with { RestoreLayoutOnRestart = false },
                Path.Combine(dir, "settings.json"),
                new SessionLayoutStore(layoutPath), sessionId: 3);

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M2");
            platform.AllWindows.Add(new(w3, "M2"));
            ctrl.Reconcile(showNotice: false);

            var external = Unplug(platform, "M2");
            SettleDisplayChange(ctrl, timers);

            platform.Monitors.Add(external with { Id = "M5" });
            platform.Events.Clear();
            SettleDisplayChange(ctrl, timers);

            Assert.Equal(new SpaceStatus(1, 1), ctrl.Manager.GetStatus("M1"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M5"));
            Assert.Equal([w3], ctrl.Manager.ActiveWindows("M5"));
            Assert.Contains((w3.Handle, "M5"), platform.Relocations);
            Assert.Contains(w2.Handle, hider.HiddenHandles);
            Assert.Contains(platform.Events, e => e.StartsWith("hud:", StringComparison.Ordinal));
            Assert.False(File.Exists(layoutPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Layout_Of_A_Monitor_Setup_Not_Connected_At_Restart_Comes_Back_When_It_Is_Reconnected()
    {
        var dir = NewTempDir();
        try
        {
            var layoutPath = Path.Combine(dir, "session-layout.json");
            var journalPath = Path.Combine(dir, "recovery.json");
            var settingsPath = Path.Combine(dir, "settings.json");
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            var w3 = new WindowRef(30, 3, "App3");

            var hider1 = new FakeWindowHider();
            var platform1 = new FakePlatform(hider1);
            var timers1 = new FakeTimerScheduler();
            UseStableIds(platform1);
            platform1.AllWindows.Add(new(w1, "M1"));
            platform1.AllWindows.Add(new(w2, "M2"));
            var ctrl1 = new SpacesController(
                new SpaceManager(), platform1, hider1, timers1,
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                new SessionLayoutStore(layoutPath), sessionId: 5);
            ctrl1.Start();
            ctrl1.AddSpaceOnTargetMonitor("M2");
            platform1.AllWindows.Add(new(w3, "M2"));
            ctrl1.Reconcile(showNotice: false);
            var external = Unplug(platform1, "M2");
            SettleDisplayChange(ctrl1, timers1);
            ctrl1.Shutdown(saveSessionLayout: true);

            var saved = new SessionLayoutStore(layoutPath).Load(expectedSessionId: 5);
            Assert.NotNull(saved);
            Assert.Equal(2, SessionLayoutStore.ReadTopologies(saved!).Count);

            var hider2 = new FakeWindowHider();
            var platform2 = new FakePlatform(hider2);
            var timers2 = new FakeTimerScheduler();
            UseStableIds(platform2);
            Unplug(platform2, "M2");
            platform2.AllWindows.Add(new(w1, "M1"));
            platform2.AllWindows.Add(new(w2, "M1"));
            platform2.AllWindows.Add(new(w3, "M1"));
            var ctrl2 = new SpacesController(
                new SpaceManager(), platform2, hider2, timers2,
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                new SessionLayoutStore(layoutPath), sessionId: 5);
            ctrl2.Start();

            platform2.Monitors.Add(external with { Id = "M7" });
            SettleDisplayChange(ctrl2, timers2);

            Assert.Equal(new SpaceStatus(1, 1), ctrl2.Manager.GetStatus("M1"));
            Assert.Equal([w1], ctrl2.Manager.ActiveWindows("M1"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl2.Manager.GetStatus("M7"));
            Assert.Equal([w3], ctrl2.Manager.ActiveWindows("M7"));
            Assert.Contains((w2.Handle, "M7"), platform2.Relocations);
            Assert.Contains((w3.Handle, "M7"), platform2.Relocations);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Layout_File_Is_Written_Only_After_A_Change_And_Is_Removed_When_Restore_Is_Turned_Off_Or_The_User_Logs_Off()
    {
        var dir = NewTempDir();
        try
        {
            var layoutPath = Path.Combine(dir, "session-layout.json");
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            var w1 = new WindowRef(10, 1, "App1");
            platform.AllWindows.Add(new(w1, "M1"));
            var store = new SessionLayoutStore(layoutPath);
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(),
                Path.Combine(dir, "settings.json"), store, sessionId: 9);

            ctrl.Start();
            Assert.True(File.Exists(layoutPath));
            var firstWrite = File.GetLastWriteTimeUtc(layoutPath);
            File.SetLastWriteTimeUtc(layoutPath, firstWrite.AddMinutes(-5));

            ctrl.Reconcile(showNotice: false);
            Assert.False(timers.PendingOnce.ContainsKey("ctrl_layout_save"));

            ctrl.AddSpaceOnTargetMonitor("M1");
            ctrl.Reconcile(showNotice: false);
            Assert.True(timers.PendingOnce.ContainsKey("ctrl_layout_save"));
            timers.FireOnce("ctrl_layout_save");
            var written = SessionLayoutStore.ReadTopologies(store.Load(expectedSessionId: 9)!);
            Assert.Equal(2, written.Single().Monitors.Single(m => m.DeviceName == "M1").Spaces.Count);

            ctrl.SetRestoreLayoutOnRestart(false);
            Assert.False(File.Exists(layoutPath));
            ctrl.AddSpaceOnTargetMonitor("M1");
            ctrl.Reconcile(showNotice: false);
            timers.FireOnce("ctrl_layout_save");
            Assert.False(File.Exists(layoutPath));

            ctrl.SetRestoreLayoutOnRestart(true);
            Assert.True(File.Exists(layoutPath));
            ctrl.HandleEndSession();
            Assert.False(File.Exists(layoutPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "LiltSpaceTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void CleanShutdown_Saves_SessionLayout_And_Restart_AutoRestores_Spaces_And_Windows()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var journalPath = Path.Combine(dir, "recovery.json");
            var layoutPath = Path.Combine(dir, "session-layout.json");

            var w1 = new WindowRef(101, 10, "Code");
            var w2 = new WindowRef(102, 11, "Chrome");

            var hider1 = new FakeWindowHider();
            var platform1 = new FakePlatform(hider1);
            platform1.AllWindows.Add(new(w1, "M1"));
            platform1.ForegroundHwnd = w1.Handle;

            var ctrl1 = new SpacesController(
                new SpaceManager(), platform1, hider1, new FakeTimerScheduler(),
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                new SessionLayoutStore(layoutPath), sessionId: 42);

            ctrl1.Start();
            ctrl1.AddSpaceOnTargetMonitor("M1");
            Assert.Contains(w1.Handle, hider1.HiddenHandles);

            platform1.AllWindows.Add(new(w2, "M1"));
            ctrl1.Reconcile(showNotice: false);
            ctrl1.Shutdown(saveSessionLayout: true);

            Assert.Empty(hider1.HiddenHandles);
            Assert.True(File.Exists(layoutPath));

            var hider2 = new FakeWindowHider();
            var platform2 = new FakePlatform(hider2);
            platform2.AllWindows.Add(new(w1, "M1"));
            platform2.AllWindows.Add(new(w2, "M1"));

            var timers2 = new FakeTimerScheduler();
            var ctrl2 = new SpacesController(
                new SpaceManager(), platform2, hider2, timers2,
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                new SessionLayoutStore(layoutPath), sessionId: 42);

            ctrl2.Start();

            Assert.Equal(new SpaceStatus(2, 2), ctrl2.Manager.GetStatus("M1"));
            Assert.Contains(w1.Handle, hider2.HiddenHandles);
            Assert.DoesNotContain(w2.Handle, hider2.HiddenHandles);

            ctrl2.RestoreEverything();
            Assert.Empty(hider2.HiddenHandles);
            Assert.False(File.Exists(layoutPath));

            ctrl2.Reconcile(showNotice: false);
            timers2.FireOnce("ctrl_layout_save");
            var rewritten = new SessionLayoutStore(layoutPath).Load(expectedSessionId: 42);
            Assert.NotNull(rewritten);
            var only = Assert.Single(SessionLayoutStore.ReadTopologies(rewritten));
            Assert.All(only.Monitors, m => Assert.Single(m.Spaces));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Journal_WriteFailure_Rolls_Back_State_And_Never_Hides_Windows()
    {
        var dir = NewTempDir();
        try
        {
            var badJournalPath = Path.Combine(dir, "journal_is_a_dir");
            Directory.CreateDirectory(badJournalPath);

            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var w1 = new WindowRef(501, 20, "Notepad");
            platform.AllWindows.Add(new(w1, "M1"));

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(badJournalPath), AppSettings.Defaults(), Path.Combine(dir, "settings.json"));

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");

            Assert.Equal(new SpaceStatus(1, 1), ctrl.Manager.GetStatus("M1"));
            Assert.Empty(hider.HideCalls);
            Assert.True(platform.SlideCancelCount >= 1);
            Assert.Contains(platform.Notifications, n => n.Warning);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Overview_Actions_ThemeIconOrder_Startup_HideMode_And_MoveSpaceToMonitor_Work()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var journalPath = Path.Combine(dir, "recovery.json");

            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            var w1 = new WindowRef(701, 30, "Code");
            platform.AllWindows.Add(new(w1, "M1"));

            var startupFlag = false;
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                isStartupEnabledQuery: () => startupFlag,
                setStartupHandler: v => { startupFlag = v; return true; },
                applyThemeIconsHandler: th => platform.Events.Add($"apply_icons:{th}"));

            ctrl.Start();
            Assert.False(platform.StartupEnabled);

            // 自動起動トグル
            ctrl.ToggleStartup();
            Assert.True(startupFlag);
            Assert.True(platform.StartupEnabled);

            // テーマ変更: アイコン書き出しが SetTheme より先に走り、recent_themes と settings.json へ保存される
            platform.Events.Clear();
            ctrl.ChangeTheme("forest");
            Assert.Equal("forest", platform.ActiveTheme);
            var idxIcon = platform.Events.IndexOf("apply_icons:forest");
            var idxTheme = platform.Events.IndexOf("set_theme:forest");
            Assert.True(idxIcon >= 0 && idxTheme > idxIcon);
            var reloaded = SettingsStore.Load(settingsPath).Settings;
            Assert.Equal("forest", reloaded.Theme);
            Assert.Equal("forest", reloaded.EffectiveRecentThemes[0]);

            // 隠し方ライブ切替（minimize -> hide）で隠蔽中ウィンドウを隠し直し永続化
            ctrl.AddSpaceOnTargetMonitor("M1"); // w1 はスペース 1 に隠蔽
            hider.HideCalls.Clear();
            ctrl.SetHideMode(AppSettings.HideModeHide);
            Assert.Equal(AppSettings.HideModeHide, hider.HideMode);
            Assert.Contains(w1.Handle, hider.HideCalls);
            Assert.Equal(AppSettings.HideModeHide, SettingsStore.Load(settingsPath).Settings.HideMode);

            // スペース一覧: スペース 1 (index=0, w1 入り) を M2 へ丸ごと移動
            ctrl.OpenOverview();
            Assert.True(platform.IsOverviewVisible);
            ctrl.OnOverviewMoveSpaceToMonitor("M1", 0, "M2", 0);
            Assert.Equal(2, ctrl.Manager.GetStatus("M2").Total);
            Assert.Contains((w1.Handle, "M2"), platform.Relocations);

            // スペースクリック（OnOverviewOpenSpace）で切替＆一覧クローズし、遅延更新タイマーもキャンセルされること
            var m2Space0 = ctrl.Manager.GetMonitorSnapshot("M2").Spaces[0].SpaceId;
            ctrl.OnOverviewOpenSpace("M2", m2Space0);
            Assert.False(platform.IsOverviewVisible);
            Assert.False(timers.PendingOnce.ContainsKey("ctrl_mc_thumb_refresh"));
            Assert.False(timers.PendingOnce.ContainsKey("ctrl_mc_refocus"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond * 100;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void AdvanceSeconds(double seconds) => _ticks += (long)(seconds * TimeSpan.TicksPerSecond);
    }

    [Fact]
    public void Foreground_Follow_And_MinimizeEnd_Follow_Switch_To_Hidden_Window_Space()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var journalPath = Path.Combine(dir, "recovery.json");
            var clock = new ManualTimeProvider();
            var manager = new SpaceManager(clock);
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();

            var w1 = new WindowRef(801, 40, "Editor");
            var w2 = new WindowRef(802, 41, "Terminal");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.ForegroundHwnd = w1.Handle;

            var ctrl = new SpacesController(
                manager, platform, hider, timers,
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath);

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1"); // Space 2 へ（w1 は Space 1 に隠蔽）
            platform.AllWindows.Add(new(w2, "M1"));
            ctrl.Reconcile(showNotice: false);
            Assert.Equal(new SpaceStatus(2, 2), manager.GetStatus("M1"));
            Assert.Contains(w1.Handle, hider.HiddenHandles);

            // 1) 全窓パーキング時は PreCoverArmed==false かつ showPreCover: true でも PreCover 非発動（コントローラ側抑止）
            //    クリック時刻記録により 0.5 秒以内の parked 窓前面化へ 60ms 追従する
            Assert.False(platform.PreCoverArmed);
            clock.AdvanceSeconds(0.1);
            ctrl.OnTaskbarMouseDown(cacheable: true);
            ctrl.OnTaskbarMouseUp(showPreCover: true);
            Assert.False(platform.IsPreCoverActive);

            clock.AdvanceSeconds(0.1);
            platform.ForegroundHwnd = w1.Handle;
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            timers.FireOnce("ctrl_follow_foreground");

            Assert.Equal(new SpaceStatus(1, 2), manager.GetStatus("M1"));
            Assert.DoesNotContain(w1.Handle, hider.HiddenHandles);
            Assert.Contains(w2.Handle, hider.HiddenHandles);

            // 2) 最小化フォールバック窓あり（非パーキング）時は PreCoverArmed==true & PreCover 発動 → MINIMIZEEND で 0ms 追従
            hider.ParkedHandles.Remove(w2.Handle);
            ctrl.OnOverviewHidden();
            Assert.True(platform.PreCoverArmed);
            clock.AdvanceSeconds(0.1);
            ctrl.OnTaskbarMouseDown(cacheable: true);
            ctrl.OnTaskbarMouseUp(showPreCover: true);
            Assert.True(platform.IsPreCoverActive);

            clock.AdvanceSeconds(0.05);
            ctrl.OnWindowRestored(w2.Handle, w2.Handle);
            Assert.Equal(new SpaceStatus(2, 2), manager.GetStatus("M1"));
            Assert.DoesNotContain(w2.Handle, hider.HiddenHandles);
            Assert.False(platform.IsPreCoverActive);

            // 3) アクティブスペース上の管理窓 (w2) が前面化したとき、rootOwner が別スペース窓 (w1) でも誤切替しないこと
            clock.AdvanceSeconds(3.0);
            platform.ForegroundHwnd = w2.Handle;
            ctrl.OnForegroundChanged(w2.Handle, w1.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(2, 2), manager.GetStatus("M1"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RestoreEverything_Retains_FailedWindows_In_PendingShow_And_CrashRecovery_Handles_PartialFailure()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var journalPath = Path.Combine(dir, "recovery.json");

            var w1 = new WindowRef(1001, 60, "HungApp");
            var w2 = new WindowRef(1002, 61, "HealthyApp");
            var wDead = new WindowRef(1003, 62, "ClosedApp");

            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M1"));

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath);

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");
            Assert.Contains(w1.Handle, hider.HiddenHandles);
            Assert.Contains(w2.Handle, hider.HiddenHandles);

            // w1 が一時ハングして Show 失敗 → RestoreEverything 後も _pendingShow とジャーナルに残ること
            hider.FailShowHandles.Add(w1.Handle);
            ctrl.RestoreEverything();
            Assert.Contains(w1, ctrl.PendingShow);
            Assert.Equal([w1], new RecoveryJournal(journalPath).Read().Windows);

            // CleanupAfterCrash は二重 Show やジャーナル消去を行わないこと
            var showCountBefore = hider.ShowCalls.Count;
            ctrl.CleanupAfterCrash();
            Assert.Equal(showCountBefore, hider.ShowCalls.Count);
            Assert.Equal([w1], new RecoveryJournal(journalPath).Read().Windows);

            // CrashRecovery.RestoreFromJournalDetailed: 死亡窓はスキップ、失敗窓は残し、成功でクリア
            var j2 = Path.Combine(dir, "recovery2.json");
            new RecoveryJournal(j2).Write([w1, w2, wDead]);
            var hiderRec = new FakeWindowHider();
            hiderRec.FailShowHandles.Add(w1.Handle);
            var out1 = CrashRecovery.RestoreFromJournalDetailed(j2, hiderOverride: hiderRec, isAliveOverride: w => w != wDead);
            Assert.Equal(JournalStatus.Ok, out1.Status);
            Assert.Equal([w2], out1.RestoredWindows);
            Assert.Equal([w1], out1.RemainingWindows);
            Assert.Equal([w1], new RecoveryJournal(j2).Read().Windows);

            hiderRec.FailShowHandles.Remove(w1.Handle);
            var out2 = CrashRecovery.RestoreFromJournalDetailed(j2, hiderOverride: hiderRec, isAliveOverride: _ => true);
            Assert.Equal([w1], out2.RestoredWindows);
            Assert.Empty(out2.RemainingWindows);
            Assert.False(File.Exists(j2));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LogonLuid_Mismatch_Prevents_False_Restore_After_Reboot_And_Arrow_Hotkeys_Parse()
    {
        Assert.True(Hotkey.TryParse("Ctrl+Alt+↑", out var arrowHk, out _));
        Assert.NotNull(arrowHk);
        Assert.Equal("Ctrl+Alt+↑", arrowHk!.DisplayText);

        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            File.WriteAllText(settingsPath, """
            {
              "restoreLayoutOnRestart": false,
              "hotkeys": {
                "AddSpace": "Ctrl+Alt+Left"
              }
            }
            """);
            var loaded = SettingsStore.Load(settingsPath);
            Assert.False(loaded.Settings.RestoreLayoutOnRestart);
            Assert.NotEmpty(loaded.Problems);
            Assert.Equal("Ctrl+Alt+N", loaded.Settings.Hotkeys[HotkeyAction.AddSpace].DisplayText);

            var layoutPath = Path.Combine(dir, "session-layout.json");
            var store = new SessionLayoutStore(layoutPath);
            var w1 = new WindowRef(11, 1, "App");
            store.SaveTopologies(
                [new TopologySnapshot("m1", [new TopologyMonitor("M1", "M1", true, 0, 0, 1920, 1080, 1,
                    [new TopologySpace(null, [new TopologyWindow(w1, null, false)]), new TopologySpace(null, [])])])],
                sessionId: 1,
                logonLuid: "00000000:00011111");

            Assert.NotNull(store.Load(expectedSessionId: 1, expectedLogonLuid: "00000000:00011111"));
            Assert.Null(store.Load(expectedSessionId: 1, expectedLogonLuid: "00000000:00099999"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Slide_Waits_Only_For_Windows_That_Come_Back_On_Screen_And_Knows_When_One_Was_Minimized()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var kept = new WindowRef(10, 1, "Kept");
            var restored = new WindowRef(20, 2, "Restored");
            var plain = new WindowRef(30, 3, "Plain");
            platform.AllWindows.Add(new(kept, "M1"));
            platform.AllWindows.Add(new(restored, "M1"));
            platform.AllWindows.Add(new(plain, "M1"));
            platform.CursorMonitor = platform.Monitors[0];
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");

            hider.KeptMinimizedHandles.Add(kept.Handle);
            platform.MinimizedHandles.Add(restored.Handle);
            ctrl.SwitchSpaceOnTargetMonitor(-1);

            var landing = Assert.IsType<SlideLanding>(platform.LastLanding);
            Assert.Equal([restored.Handle, plain.Handle], landing.WindowHandles.Order());
            Assert.True(landing.RestoresMinimized);

            platform.MinimizedHandles.Clear();
            ctrl.SwitchSpaceOnTargetMonitor(+1);
            ctrl.SwitchSpaceOnTargetMonitor(-1);
            Assert.False(platform.LastLanding!.RestoresMinimized);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cursor_Monitor_Is_Preferred_By_Default_Hud_Shows_During_Slide_And_Settings_Persist()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var w1 = new WindowRef(10, 1, "App1");
            var w2 = new WindowRef(20, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M2"));
            platform.ForegroundHwnd = w1.Handle;
            platform.CursorMonitor = platform.Monitors[1];

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), settingsPath);

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor();
            Assert.Equal(new SpaceStatus(1, 1), ctrl.Manager.GetStatus("M1"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M2"));

            platform.Events.Clear();
            ctrl.SwitchSpaceOnTargetMonitor(-1);
            var idxBegin = platform.Events.IndexOf("slide_begin:M2");
            var idxHud = platform.Events.IndexOf("hud:M2:1/2");
            var idxPan = platform.Events.IndexOf("slide_pan_start");
            Assert.True(idxBegin >= 0 && idxHud > idxBegin && idxHud < idxPan);

            ctrl.AddSpaceOnTargetMonitor("M1");
            ctrl.SwitchSpace(platform.Monitors[0], -1, useSlide: false);
            platform.ForegroundHwnd = w1.Handle;
            ctrl.MoveForegroundWindow(+1);
            Assert.Contains(w1.Handle, platform.CapturedPreviews);
            ctrl.OpenOverview();
            var m1Overview = platform.LastOverviewStates!.First(s => s.Monitor.Id == "M1");
            Assert.Equal(w1.Handle, m1Overview.Spaces[1].FrontWindowHwnd);

            ctrl.SetTargetMonitorMode(AppSettings.MonitorModeActiveWindow);
            Assert.True(Hotkey.TryFromModifiersAndVk(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x4D, out var newHk, out _));
            var (ok, err) = ctrl.UpdateHotkey(HotkeyAction.AddSpace, newHk!);
            Assert.True(ok, err);
            var reloaded = SettingsStore.Load(settingsPath).Settings;
            Assert.Equal(AppSettings.MonitorModeActiveWindow, reloaded.TargetMonitorMode);
            Assert.Equal("Ctrl+Alt+M", reloaded.Hotkeys[HotkeyAction.AddSpace].DisplayText);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Overview_Prefers_NonMinimized_Window_For_FrontWindow_And_WindowRects()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var wLive = new WindowRef(101, 1, "LiveApp");
            var wMin = new WindowRef(102, 2, "MinApp");
            platform.AllWindows.Add(new(wLive, "M1"));
            platform.AllWindows.Add(new(wMin, "M1"));
            platform.WindowRects[wLive.Handle] = new PixelRect(100, 100, 900, 700);
            platform.WindowRects[wMin.Handle] = new PixelRect(200, 120, 1000, 720);
            platform.ForegroundHwnd = wMin.Handle;

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();

            // wMin を前面フォーカスとして記録したうえで最小化し、スペース 2 を作成して移動
            ctrl.AddSpaceOnTargetMonitor("M1");
            hider.KeptMinimizedHandles.Add(wMin.Handle);
            platform.MinimizedHandles.Add(wMin.Handle);
            ctrl.OpenOverview();

            var m1Overview = platform.LastOverviewStates!.First(s => s.Monitor.Id == "M1");
            var sp1 = m1Overview.Spaces[0];
            Assert.Equal(wLive.Handle, sp1.FrontWindowHwnd);
            Assert.NotNull(sp1.WindowRects);
            Assert.Contains(sp1.WindowRects!, r => r.Hwnd == wLive.Handle);
            Assert.DoesNotContain(sp1.WindowRects!, r => r.Hwnd == wMin.Handle);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Overview_Move_To_Space_And_New_Space_Captures_Preview_Before_Hiding_And_Populates_Card()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            hider.OnHideCallback = hwnd => platform.Events.Add($"hide:{hwnd}");
            var w1 = new WindowRef(201, 1, "App1");
            var w2 = new WindowRef(202, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.AllWindows.Add(new(w2, "M1"));
            platform.WindowRects[w1.Handle] = new PixelRect(80, 80, 960, 680);
            platform.WindowRects[w2.Handle] = new PixelRect(120, 120, 1020, 720);

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.OpenOverview();

            // 1. + ドロップ新規スペースへ移動: 隠蔽より前にプレビュー撮影され、新スペースカードに前面/矩形が載る
            platform.Events.Clear();
            Assert.True(ctrl.OnOverviewMoveWindowToNewSpace(w1.Handle, "M1"));
            var capNew = platform.Events.IndexOf($"capture_preview:{w1.Handle}");
            var hideNew = platform.Events.IndexOf($"hide:{w1.Handle}");
            Assert.True(capNew >= 0 && hideNew > capNew, $"Expected capture before hide, got: {string.Join(", ", platform.Events)}");

            var afterNew = platform.LastOverviewStates!.First(s => s.Monitor.Id == "M1");
            Assert.Equal(2, afterNew.Spaces.Count);
            var newSpaceCard = afterNew.Spaces[1];
            Assert.Equal(w1.Handle, newSpaceCard.FrontWindowHwnd);
            Assert.Contains(newSpaceCard.WindowRects!, r => r.Hwnd == w1.Handle);

            // 2. 既存スペースへ移動: 隠蔽より前にプレビュー撮影され、移動先スペースカードに前面/矩形が載る
            platform.Events.Clear();
            Assert.True(ctrl.OnOverviewMoveWindowToSpace(w2.Handle, "M1", newSpaceCard.SpaceId));
            var capMove = platform.Events.IndexOf($"capture_preview:{w2.Handle}");
            var hideMove = platform.Events.IndexOf($"hide:{w2.Handle}");
            Assert.True(capMove >= 0 && hideMove > capMove, $"Expected capture before hide, got: {string.Join(", ", platform.Events)}");

            var afterMove = platform.LastOverviewStates!.First(s => s.Monitor.Id == "M1");
            var targetCard = afterMove.Spaces.First(s => s.SpaceId == newSpaceCard.SpaceId);
            Assert.Equal(w2.Handle, targetCard.FrontWindowHwnd);
            Assert.Contains(targetCard.WindowRects!, r => r.Hwnd == w2.Handle);

            // 3. カードの間で離した新規スペース: 指定した位置に入り、表示中のスペースは変わらない
            var shownId = afterMove.Spaces.Single(s => s.IsActive).SpaceId;
            Assert.True(ctrl.OnOverviewMoveWindowToNewSpace(w1.Handle, "M1", 0));
            var afterInsert = platform.LastOverviewStates!.First(s => s.Monitor.Id == "M1");
            Assert.Equal(3, afterInsert.Spaces.Count);
            Assert.Equal(w1.Handle, afterInsert.Spaces[0].FrontWindowHwnd);
            Assert.Equal(shownId, afterInsert.Spaces.Single(s => s.IsActive).SpaceId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HideMode_Session_Restore_Captures_Inactive_NonMinimized_Window_Previews_Before_Hiding()
    {
        var dir = NewTempDir();
        try
        {
            var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));
            var settings = AppSettings.Defaults() with { HideMode = AppSettings.HideModeHide };
            var wActive = new WindowRef(301, 1, "ActiveApp");
            var wInactiveLive = new WindowRef(302, 2, "InactiveLiveApp");
            var wInactiveMin = new WindowRef(303, 3, "InactiveMinApp");

            // 1 回目の起動で 2 スペース構成を保存して終了（復元状態を作る）
            var hider1 = new FakeWindowHider();
            var platform1 = new FakePlatform(hider1);
            platform1.AllWindows.Add(new(wActive, "M1"));
            platform1.AllWindows.Add(new(wInactiveLive, "M1"));
            platform1.AllWindows.Add(new(wInactiveMin, "M1"));
            var ctrl1 = new SpacesController(
                new SpaceManager(), platform1, hider1, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                settings, Path.Combine(dir, "settings.json"), store, sessionId: 7);
            ctrl1.Start();
            ctrl1.AddSpaceOnTargetMonitor("M1");
            var sp2Id = ctrl1.Manager.GetMonitorSnapshot("M1").Spaces[1].SpaceId;
            ctrl1.SwitchSpace(platform1.Monitors[0], -1, useSlide: false);
            Assert.True(ctrl1.OnOverviewMoveWindowToSpace(wInactiveLive.Handle, "M1", sp2Id));
            Assert.True(ctrl1.OnOverviewMoveWindowToSpace(wInactiveMin.Handle, "M1", sp2Id));
            ctrl1.Shutdown();

            // 2 回目の起動（HideModeHide で復元）: 非アクティブスペースの非最小化窓のみ Hide より前にプレビュー撮影される
            var hider2 = new FakeWindowHider();
            var platform2 = new FakePlatform(hider2);
            hider2.OnHideCallback = hwnd => platform2.Events.Add($"hide:{hwnd}");
            platform2.AllWindows.Add(new(wActive, "M1"));
            platform2.AllWindows.Add(new(wInactiveLive, "M1"));
            platform2.AllWindows.Add(new(wInactiveMin, "M1"));
            platform2.MinimizedHandles.Add(wInactiveMin.Handle);
            var ctrl2 = new SpacesController(
                new SpaceManager(), platform2, hider2, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                settings, Path.Combine(dir, "settings.json"), store, sessionId: 7);
            ctrl2.Start();

            var capIdx = platform2.Events.IndexOf($"capture_preview:{wInactiveLive.Handle}");
            var hideIdx = platform2.Events.IndexOf($"hide:{wInactiveLive.Handle}");
            Assert.True(capIdx >= 0 && hideIdx > capIdx, $"Expected pre-capture before hide, got: {string.Join(", ", platform2.Events)}");
            Assert.DoesNotContain(wInactiveMin.Handle, platform2.CapturedPreviews);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AltTab_TaskSwitcher_And_UserInput_Follow_Hidden_Window_With_Slide_On_Its_Monitor()
    {
        var dir = NewTempDir();
        try
        {
            var time = new ManualTimeProvider();
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            var wM1a = new WindowRef(101, 1, "AppM1A");
            var wM1b = new WindowRef(102, 2, "AppM1B");
            var wM2a = new WindowRef(201, 3, "AppM2A");
            var wM2b = new WindowRef(202, 4, "AppM2B");
            platform.AllWindows.Add(new(wM1a, "M1"));
            platform.AllWindows.Add(new(wM2a, "M2"));
            platform.LastInputTick = 10_000;

            var ctrl = new SpacesController(
                new SpaceManager(time), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();

            // M1, M2 それぞれにスペース 2 を作り、wM1a / wM2a を非アクティブスペース 1 に隠した直後を作る
            ctrl.AddSpaceOnTargetMonitor("M1");
            platform.AllWindows.Add(new(wM1b, "M1"));
            ctrl.AddSpaceOnTargetMonitor("M2");
            platform.AllWindows.Add(new(wM2b, "M2"));
            ctrl.Reconcile(showNotice: false);
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M2"));

            // 1. OS フォーカス跳ね返り（入力時刻が進んでおらず、スイッチャー経由でもない）は 2 秒以内なら従来どおり抑止
            time.AdvanceSeconds(0.15);
            platform.ForegroundHwnd = wM1a.Handle;
            ctrl.OnForegroundChanged(wM1a.Handle, wM1a.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));

            // 2a. 切替から 0.4 秒後、通常のマウス移動・タイピング（Alt+Tab/Alt+Esc キーなし）で入力時刻が直近 50ms にあっても OS 跳ね返りは抑止
            time.AdvanceSeconds(0.40);
            platform.LastInputTick = 10_550;
            platform.CurrentTickCount = 10_600;
            platform.WindowSwitchKeyActive = false;
            platform.ForegroundHwnd = wM1a.Handle;
            ctrl.OnForegroundChanged(wM1a.Handle, wM1a.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));

            // 2b. クイック Alt+Tab（Alt+Tab キー確認 + 入力時刻が 400ms 進行かつ直近 180ms 以内）で M1 の wM1a を選択 → スライド付きで M1 スペース 1 へ移動
            platform.WindowSwitchKeyActive = true;
            platform.Events.Clear();
            platform.TransitionBegins.Clear();
            platform.ForegroundHwnd = wM1a.Handle;
            ctrl.OnForegroundChanged(wM1a.Handle, wM1a.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(1, 2), ctrl.Manager.GetStatus("M1"));
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M2"));
            Assert.Contains("slide_begin:M1", platform.Events);

            // 3. Alt+Tab タスクスイッチャー窓が前面化 → 直後に別モニター M2 のスペース 1 にある wM2a を選択（2 秒以内でも即追従）
            //    さらに UWP/子窓へフォーカスが移った場合も M2 側のみスライド移動し、スイッチャー残像をキャッシュしないこと
            const long switcherHwnd = 9001;
            const long childHwnd = 9002;
            platform.TaskSwitcherHandles.Add(switcherHwnd);
            platform.RootWindows[childHwnd] = wM2a.Handle;
            platform.RootOwnerWindows[childHwnd] = wM2a.Handle;

            time.AdvanceSeconds(0.10);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);

            time.AdvanceSeconds(0.12);
            platform.Events.Clear();
            platform.TransitionBegins.Clear();
            platform.ForegroundHwnd = childHwnd;
            ctrl.OnForegroundChanged(wM2a.Handle, wM2a.Handle);
            timers.FireOnce("ctrl_follow_foreground");

            Assert.Equal(new SpaceStatus(1, 2), ctrl.Manager.GetStatus("M1"));
            Assert.Equal(new SpaceStatus(1, 2), ctrl.Manager.GetStatus("M2"));
            Assert.Contains("slide_begin:M2", platform.Events);
            var tr = Assert.Single(platform.TransitionBegins);
            Assert.Equal("M2", tr.MonitorId);
            Assert.False(tr.CacheSource);
            Assert.True(tr.PreferCached);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Overview_Uses_The_Destination_Of_A_Window_Still_On_Its_Way_To_Another_Monitor()
    {
        var dir = NewTempDir();
        var hider = new FakeWindowHider();
        var platform = new FakePlatform(hider);
        var normal = new WindowRef(402, 2, "Notes");
        var zoomed = new WindowRef(403, 3, "Browser");
        var minimized = new WindowRef(404, 4, "Player");
        platform.AllWindows.Add(new VisibleWindow(normal, "M1"));
        platform.AllWindows.Add(new VisibleWindow(minimized, "M1"));
        platform.WindowRects[minimized.Handle] = new PixelRect(120, 120, 760, 560);
        platform.AllWindows.Add(new VisibleWindow(zoomed, "M1"));
        platform.WindowRects[normal.Handle] = new PixelRect(120, 120, 760, 560);
        platform.WindowRects[zoomed.Handle] = new PixelRect(0, 0, 1920, 1040);
        platform.ZoomedHandles.Add(zoomed.Handle);
        var ctrl = new SpacesController(
            new SpaceManager(), platform, hider, new FakeTimerScheduler(),
            new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
        ctrl.Start();
        ctrl.OpenOverview();
        OverviewState Destination() => platform.LastOverviewStates!.First(s => s.Monitor.Id == "M2");
        var spaceId = Destination().Spaces.First(s => s.IsActive).SpaceId;
        platform.MinimizedHandles.Add(minimized.Handle);

        // FakePlatform は記憶位置のない窓の矩形を動かさないので、着地前と同じく移動元の矩形が返り続ける
        Assert.True(ctrl.OnOverviewMoveWindowToSpace(normal.Handle, "M2", spaceId));
        Assert.True(ctrl.OnOverviewMoveWindowToSpace(zoomed.Handle, "M2", spaceId));
        Assert.True(ctrl.OnOverviewMoveWindowToSpace(minimized.Handle, "M2", spaceId));

        var workArea = Destination().Monitor.WorkArea;
        var shown = Destination().Windows.Single(c => c.Hwnd == normal.Handle).ScreenRect!.Value;
        Assert.Equal((640, 440), (shown.Width, shown.Height));
        Assert.True(shown.Left >= workArea.Left && shown.Right <= workArea.Right, $"{shown} {workArea}");
        Assert.Equal(workArea, Destination().Windows.Single(c => c.Hwnd == zoomed.Handle).ScreenRect);
        Assert.Equal(shown, Destination().Windows.Single(c => c.Hwnd == minimized.Handle).ScreenRect);
    }

    [Fact]
    public void BuildOverviewStates_Reports_Maximized_And_Small_Window_Sizes_Into_Proportional_Layout()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var wMax = new WindowRef(401, 1, "Browser");
            var wSmall = new WindowRef(402, 2, "Notes");
            platform.AllWindows.Add(new(wMax, "M1"));
            platform.AllWindows.Add(new(wSmall, "M1"));
            platform.ZoomedHandles.Add(wMax.Handle);
            platform.WindowRects[wMax.Handle] = new PixelRect(0, 0, 1920, 1040);
            platform.WindowRects[wSmall.Handle] = new PixelRect(120, 120, 760, 560);

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.OpenOverview();

            var m1 = platform.LastOverviewStates!.First(s => s.Monitor.Id == "M1");
            var maxInfo = m1.Windows.Single(w => w.Hwnd == wMax.Handle);
            var smallInfo = m1.Windows.Single(w => w.Hwnd == wSmall.Handle);
            Assert.True(maxInfo.IsMaximized);
            Assert.False(smallInfo.IsMaximized);
            Assert.Equal(1920, maxInfo.Width);
            Assert.Equal(640, smallInfo.Width);

            var layout = OverviewLayoutCalculator.Compute(m1);
            var maxCard = layout.WindowCards.Single(c => c.Hwnd == wMax.Handle).CardRect;
            var smallCard = layout.WindowCards.Single(c => c.Hwnd == wSmall.Handle).CardRect;
            Assert.True(maxCard.Width > smallCard.Width * 1.4, $"Maximized card {maxCard} should be visibly larger than small card {smallCard}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AltTab_LongHold_EscCancel_StaleInput_ForegroundStaging_And_UserMinimized_Are_Handled_Safely()
    {
        var dir = NewTempDir();
        try
        {
            var time = new ManualTimeProvider();
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            var w1 = new WindowRef(501, 1, "App1");
            var w2 = new WindowRef(502, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.LastInputTick = 20_000;
            platform.CurrentTickCount = 20_000;

            var ctrl = new SpacesController(
                new SpaceManager(time), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");
            platform.AllWindows.Add(new(w2, "M1"));
            ctrl.Reconcile(showNotice: false);
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));

            // 1. ForegroundStaging はタスクバークリックの PreCover を解除せず、スイッチャー判定も誤発動させない
            const long stagingHwnd = 9100;
            platform.ForegroundStagingHandles.Add(stagingHwnd);
            platform.IsPreCoverActive = true;
            platform.ForegroundHwnd = stagingHwnd;
            ctrl.OnForegroundChanged(stagingHwnd, stagingHwnd);
            Assert.True(platform.IsPreCoverActive);

            // 2. 新スペースでの通常操作から 600ms 経過した古い入力時刻では OS 跳ね返りを抑止する
            time.AdvanceSeconds(0.90);
            platform.LastInputTick = 20_300;
            platform.CurrentTickCount = 20_900; // 入力から 600ms > 180ms 経過
            platform.ForegroundHwnd = w1.Handle;
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));

            // 3. Alt+Tab を開いて Esc キャンセル（同じスペースの w2 へ戻る）するとワンショット状態が消費され、
            //    直後の隠し窓跳ね返りは抑止される
            const long switcherHwnd = 9200;
            platform.TaskSwitcherHandles.Add(switcherHwnd);
            time.AdvanceSeconds(0.10);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            platform.ForegroundHwnd = w2.Handle;
            ctrl.OnForegroundChanged(w2.Handle, w2.Handle);
            timers.FireOnce("ctrl_follow_foreground");

            time.AdvanceSeconds(0.10);
            platform.CurrentTickCount = 21_100; // 古い入力のまま
            platform.ForegroundHwnd = w1.Handle;
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));

            // 3b. Alt+Tab を Esc キャンセルして自プロセス設定窓へ戻った場合（OnOwnWindowActivated）もスイッチャー状態が消費される
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            ctrl.OnOwnWindowActivated();
            platform.ForegroundHwnd = w1.Handle;
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(2, 2), ctrl.Manager.GetStatus("M1"));

            // 4. Alt+Tab を 4 秒間長押ししてから、Windows 11 の遷移中シェル窓（ForegroundStaging / Shell_TrayWnd）や
            //    60ms 待機中の一時非管理窓が挟まっても、最終的に前面のユーザー最小化済み隠し窓 w1 へ追従し ClearUserMinimized を呼ぶ
            hider.KeptMinimizedHandles.Add(w1.Handle);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            time.AdvanceSeconds(4.0);
            platform.ForegroundHwnd = stagingHwnd;
            ctrl.OnForegroundChanged(stagingHwnd, stagingHwnd);
            const long transientShellHwnd = 9150;
            platform.ForegroundHwnd = transientShellHwnd;
            ctrl.OnForegroundChanged(transientShellHwnd, transientShellHwnd);
            time.AdvanceSeconds(0.10);

            platform.TransitionBegins.Clear();
            hider.ClearedUserMinimized.Clear();
            platform.ForegroundHwnd = w1.Handle;
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            // 60ms 待機中に一時的な非管理窓が割り込んでも、発火時点で前面が w1 なら取りこぼさない
            const long transientPopupHwnd = 9160;
            ctrl.OnForegroundChanged(transientPopupHwnd, transientPopupHwnd);
            platform.ForegroundHwnd = w1.Handle;
            timers.FireOnce("ctrl_follow_foreground");

            Assert.Equal(new SpaceStatus(1, 2), ctrl.Manager.GetStatus("M1"));
            Assert.Contains(w1.Handle, hider.ClearedUserMinimized);
            var tr = Assert.Single(platform.TransitionBegins);
            Assert.False(tr.CacheSource);
            Assert.True(tr.PreferCached);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Slide_Focus_Callbacks_Activate_Normally_And_Yield_Only_For_Genuine_User_Switch()
    {
        var dir = NewTempDir();
        try
        {
            var time = new ManualTimeProvider();
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider) { DeferSlideFinish = true };
            var timers = new FakeTimerScheduler();
            var w1 = new WindowRef(601, 1, "App1");
            var w2 = new WindowRef(602, 2, "App2");
            platform.AllWindows.Add(new(w1, "M1"));
            platform.LastInputTick = 30_000;
            platform.CurrentTickCount = 30_000;

            var ctrl = new SpacesController(
                new SpaceManager(time), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");
            platform.AllWindows.Add(new(w2, "M1"));
            ctrl.Reconcile(showNotice: false);
            // スペース 1 に戻し、w1 が前面の状態を作る
            ctrl.SwitchSpace(platform.Monitors[0], -1, useSlide: false);
            platform.ForegroundHwnd = w1.Handle;

            // 1. 通常スライド切替（前面が旧スペース窓 w1 のまま / Shell_TrayWnd 一時前面化 / 抑止される OS 跳ね返り）では
            //    PreFocus も onFinished も確実に切替先 w2 をアクティブ化する
            platform.ActivatedHandles.Clear();
            ctrl.SwitchSpace(platform.Monitors[0], 1, useSlide: true);
            Assert.NotNull(platform.PendingSlideFinish);
            // 退避に伴う Shell_TrayWnd 一時前面化が挟まっても阻害されない
            const long trayHwnd = 9250;
            ctrl.OnForegroundChanged(trayHwnd, trayHwnd);
            // 隠蔽直後の OS 跳ね返り（スイッチャーなし・切替キーなし）が来ても阻害されない
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            timers.FireOnce("ctrl_pre_focus");
            platform.PendingSlideFinish!.Invoke();
            Assert.Equal(2, platform.ActivatedHandles.Count(h => h == w2.Handle));

            // 2. スライド中に Alt+Tab スイッチャーが開かれたら、PreFocus も onFinished もフォーカスを奪わない
            platform.ActivatedHandles.Clear();
            ctrl.SwitchSpace(platform.Monitors[0], -1, useSlide: true);
            const long switcherHwnd = 9300;
            platform.TaskSwitcherHandles.Add(switcherHwnd);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            timers.FireOnce("ctrl_pre_focus");
            platform.PendingSlideFinish!.Invoke();
            Assert.Empty(platform.ActivatedHandles);

            // 3. スライド中にユーザー明示の Alt+Tab 選択で別スペース隠し窓へ切り替わった（Shell_TrayWnd 猶予中・WinEvent 遅延中含む）ときも
            //    ReconcileCore / PreFocus / onFinished はスイッチャー状態を消さずフォーカスを譲歩し、その後の追従が成功する
            ctrl.OnOwnWindowActivated();
            platform.ActivatedHandles.Clear();
            ctrl.SwitchSpace(platform.Monitors[0], 1, useSlide: true);
            time.AdvanceSeconds(0.10);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            // Alt+Tab 解放直後、OS の GetForegroundWindow は w1 だが WinEvent 配送前に Reconcile と onFinished が割り込むレース
            platform.ForegroundHwnd = w1.Handle;
            ctrl.Reconcile(showNotice: false);
            timers.FireOnce("ctrl_pre_focus");
            platform.PendingSlideFinish!.Invoke();
            Assert.Empty(platform.ActivatedHandles);
            // その後 Shell_TrayWnd 一時窓が挟まって猶予中でも譲歩し、続いて届いた OnForegroundChanged(w1) で追従する
            ctrl.OnForegroundChanged(trayHwnd, trayHwnd);
            platform.PendingSlideFinish!.Invoke();
            Assert.Empty(platform.ActivatedHandles);
            platform.ForegroundHwnd = w1.Handle;
            ctrl.OnForegroundChanged(w1.Handle, w1.Handle);
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(1, 2), ctrl.Manager.GetStatus("M1"));

            // 4. スライド中に自プロセス設定窓が前面化したら、PreFocus も onFinished も設定窓からフォーカスを奪わない
            const long ownSettingsHwnd = 9400;
            platform.OwnProcessHandles.Add(ownSettingsHwnd);
            platform.ActivatedHandles.Clear();
            ctrl.SwitchSpace(platform.Monitors[0], 1, useSlide: true);
            platform.ForegroundHwnd = ownSettingsHwnd;
            ctrl.OnOwnWindowActivated();
            timers.FireOnce("ctrl_pre_focus");
            platform.PendingSlideFinish!.Invoke();
            Assert.Empty(platform.ActivatedHandles);

            // 5. Alt+Tab 解放後に Shell_TrayWnd だけで OnForegroundChanged が来て w1 の WinEvent が遅れても、
            //    FollowForeground が curFg==w1 でスイッチャー状態を引き継ぎ消費し、新スライドのフォーカス設定も阻害しない
            platform.TransitionBegins.Clear();
            platform.ActivatedHandles.Clear();
            time.AdvanceSeconds(0.10);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            platform.ForegroundHwnd = trayHwnd;
            ctrl.OnForegroundChanged(trayHwnd, trayHwnd);
            platform.ForegroundHwnd = w1.Handle;
            timers.FireOnce("ctrl_follow_foreground");
            Assert.Equal(new SpaceStatus(1, 2), ctrl.Manager.GetStatus("M1"));
            var trFollow = Assert.Single(platform.TransitionBegins);
            Assert.False(trFollow.CacheSource);
            Assert.True(trFollow.PreferCached);
            timers.FireOnce("ctrl_pre_focus");
            platform.PendingSlideFinish!.Invoke();
            Assert.Contains(w1.Handle, platform.ActivatedHandles);

            // 6. スイッチャー終了後に WinEvent が欠落（fg == 0 等）しても、猶予 450ms 超過後は自動収束し永続リークしない
            ctrl.SwitchSpace(platform.Monitors[0], 1, useSlide: true);
            platform.ForegroundHwnd = switcherHwnd;
            ctrl.OnForegroundChanged(switcherHwnd, switcherHwnd);
            platform.ForegroundHwnd = 0;
            ctrl.Reconcile(showNotice: false); // 猶予開始
            time.AdvanceSeconds(0.50);         // 450ms 超過で自動収束
            platform.ActivatedHandles.Clear();
            platform.PendingSlideFinish!.Invoke();
            Assert.Single(platform.ActivatedHandles, h => h == w2.Handle);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
