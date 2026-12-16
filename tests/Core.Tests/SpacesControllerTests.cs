using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class SpacesControllerTests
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
    }

    private sealed class FakeWindowHider : IWindowHider
    {
        public readonly HashSet<long> HiddenHandles = [];
        public readonly HashSet<long> ParkedHandles = [];
        public readonly HashSet<long> FailShowHandles = [];
        public readonly List<long> HideCalls = [];
        public readonly List<long> ShowCalls = [];
        public bool ParkEnabled { get; set; } = true;
        public string HideMode { get; private set; } = AppSettings.DefaultHideMode;

        public void SetHideMode(string hideMode) => HideMode = AppSettings.NormalizeHideMode(hideMode);

        public bool Hide(WindowRef window)
        {
            HideCalls.Add(window.Handle);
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
        public string? UpdateReadyLabel { get; private set; }
        public bool QuitRequested { get; private set; }
        public int SlideBeginCount { get; private set; }
        public int SlideAnimateCount { get; private set; }
        public int SlideCancelCount { get; private set; }
        public List<long> ActivatedHandles { get; } = [];
        public List<long> CapturedPreviews { get; } = [];
        public List<string> Events { get; } = [];
        public List<(string Title, string Text, bool Warning)> Notifications { get; } = [];
        public List<(long Hwnd, string TargetMonitor)> Relocations { get; } = [];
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
        public PixelRect? GetWindowRect(long hwnd) => new(100, 100, 1000, 700);
        public PixelRect? GetWindowNormalRect(long hwnd) => new(100, 100, 1000, 700);
        public bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect = null, string? hideMode = null)
        {
            Relocations.Add((window.Handle, targetMonitor.Id));
            var idx = AllWindows.FindIndex(w => w.Window.Handle == window.Handle);
            if (idx >= 0) AllWindows[idx] = new VisibleWindow(window, targetMonitor.Id);
            return true;
        }
        public long GetForegroundWindow() => ForegroundHwnd;
        public bool TryActivateWindow(long hwnd, bool restoreMinimized = true, bool behindOverlay = false)
        {
            ActivatedHandles.Add(hwnd);
            ForegroundHwnd = hwnd;
            return true;
        }
        public int RegisterHotkey(int hotkeyId, Hotkey hotkey) => 0;
        public void UnregisterHotkey(int hotkeyId) { }
        public void ShowOverlay(MonitorInfo monitor, SpaceStatus status, string? message = null) =>
            Events.Add($"hud:{monitor.Id}:{status.Current}/{status.Total}");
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
            Events.Add($"slide_begin:{monitor.Id}");
        }
        public void AnimateSpaceTransition(int targetSpaceId = 0, IEnumerable<long>? targetWindowHandles = null, Action? onPanStarted = null, Action? onFinished = null, int? settleMs = null, SlideLanding? landing = null)
        {
            SlideAnimateCount++;
            Events.Add("slide_pan_start");
            onPanStarted?.Invoke();
            Events.Add("slide_finish");
            onFinished?.Invoke();
        }
        public void CancelSpaceTransition() => SlideCancelCount++;
        public void PruneSpaceSnapshots(HashSet<int> validSpaceIds, HashSet<long>? validWindowHandles = null) { }
        public void ClearFullSpaceSnapshots() { }
        public void InvalidateSpaceSnapshot(int spaceId) { }
        public void CaptureWindowPreview(long hwnd) => CapturedPreviews.Add(hwnd);
        public void OpenOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
        {
            LastOverviewStates = states;
            IsOverviewVisible = true;
        }
        public void UpdateOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null) => LastOverviewStates = states;
        public void CloseOverview(bool animate = false, long focusHwnd = 0, Action? onBeforeHide = null)
        {
            onBeforeHide?.Invoke();
            IsOverviewVisible = false;
        }
        public void OpenSettingsWindow(AppSettings settings, bool startupEnabled) { }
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
        public void SetUpdateReadyLabel(string? versionLabel) => UpdateReadyLabel = versionLabel;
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

            var ctrl2 = new SpacesController(
                new SpaceManager(), platform2, hider2, new FakeTimerScheduler(),
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                new SessionLayoutStore(layoutPath), sessionId: 42);

            ctrl2.Start();

            Assert.Equal(new SpaceStatus(2, 2), ctrl2.Manager.GetStatus("M1"));
            Assert.Contains(w1.Handle, hider2.HiddenHandles);
            Assert.DoesNotContain(w2.Handle, hider2.HiddenHandles);

            ctrl2.RestoreEverything();
            Assert.Empty(hider2.HiddenHandles);
            Assert.False(File.Exists(layoutPath));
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
    public void AutoUpdate_Ready_And_ApplyUpdateAndRestart_HandsOff_Msi_And_Saves_Session()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var journalPath = Path.Combine(dir, "recovery.json");
            var layoutPath = Path.Combine(dir, "session-layout.json");
            var fakeMsi = Path.Combine(dir, "LiltSpace-v1.5.0-win-x64.msi");

            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var w1 = new WindowRef(901, 50, "App");
            platform.AllWindows.Add(new(w1, "M1"));

            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(journalPath), AppSettings.Defaults(), settingsPath,
                new SessionLayoutStore(layoutPath), sessionId: 7,
                prepareApplyUpdateHandler: () => (true, fakeMsi, null));

            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");

            ctrl.OnUpdateAvailable("1.5.0", manual: false);
            Assert.Equal("1.5.0", platform.UpdateReadyLabel);
            Assert.Single(platform.Notifications);
            // 同一バージョンの定期再確認では重複通知しないこと
            ctrl.OnUpdateAvailable("1.5.0", manual: false);
            Assert.Single(platform.Notifications);
            // 手動確認時は再通知すること
            ctrl.OnUpdateAvailable("1.5.0", manual: true);
            Assert.Equal(2, platform.Notifications.Count);

            ctrl.ApplyUpdateAndRestart();
            Assert.Equal(fakeMsi, ctrl.PendingUpdateMsiPathAfterExit);
            Assert.True(platform.QuitRequested);
            Assert.Empty(hider.HiddenHandles);
            Assert.True(File.Exists(layoutPath));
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
}
