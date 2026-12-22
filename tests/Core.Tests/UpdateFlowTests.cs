using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed partial class SpacesControllerTests
{
    private sealed class FakeUpdateChannel : IAppUpdateChannel
    {
        public bool AllowsBackgroundChecks { get; set; } = true;
        public string? ManualCheckUnavailableMessage { get; set; }
        public UpdateApplyMode ApplyMode { get; set; } = UpdateApplyMode.InPlace;
        public string? InstallerPath { get; set; }
        public List<bool> Checks { get; } = [];
        public int InstallCalls { get; private set; }
        private Action<UpdateCheckOutcome, bool>? _pendingCheck;
        private Action<UpdateInstallOutcome>? _pendingInstall;

        public void Check(bool manual, Action<UpdateCheckOutcome, bool> onCompleted)
        {
            Checks.Add(manual);
            _pendingCheck = onCompleted;
        }

        public void CompleteCheck(UpdateCheckOutcome outcome, bool manual = false)
        {
            var cb = _pendingCheck ?? throw new InvalidOperationException("no check in flight");
            _pendingCheck = null;
            cb(outcome, manual);
        }

        public (bool Ok, string? InstallerPath, string? Error) PrepareInstallerForExit() =>
            InstallerPath is null ? (false, null, "no installer") : (true, InstallerPath, null);

        public void InstallInPlace(Action<UpdateInstallOutcome> onCompleted)
        {
            InstallCalls++;
            _pendingInstall = onCompleted;
        }

        public void CompleteInstall(UpdateInstallOutcome outcome)
        {
            var cb = _pendingInstall ?? throw new InvalidOperationException("no install in flight");
            _pendingInstall = null;
            cb(outcome);
        }
    }

    private sealed record UpdateRig(
        SpacesController Ctrl,
        FakePlatform Platform,
        FakeWindowHider Hider,
        FakeTimerScheduler Timers,
        FakeUpdateChannel Channel,
        List<string> HookCalls);

    private static UpdateRig NewUpdateRig(
        string dir,
        FakeUpdateChannel? channel = null,
        TimeSpan? uptime = null,
        AppSettings? settings = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        var hider = new FakeWindowHider();
        var platform = new FakePlatform(hider);
        var timers = new FakeTimerScheduler();
        var ch = channel ?? new FakeUpdateChannel();
        var hooks = new List<string>();
        var ctrl = new SpacesController(
            new SpaceManager(), platform, hider, timers,
            new RecoveryJournal(Path.Combine(dir, "recovery.json")),
            settings ?? AppSettings.Defaults(),
            Path.Combine(dir, "settings.json"),
            new SessionLayoutStore(Path.Combine(dir, "session-layout.json")), sessionId: 7,
            updateChannel: ch,
            beforeInPlaceUpdate: () => hooks.Add($"before:hidden={hider.HiddenHandles.Count}:hotkeys={platform.RegisteredHotkeyIds.Count}"),
            afterInPlaceUpdateReturned: () => hooks.Add("after"),
            uptime: () => uptime ?? TimeSpan.FromMinutes(10),
            utcNow: utcNow);
        return new UpdateRig(ctrl, platform, hider, timers, ch, hooks);
    }

    private static UpdateCheckOutcome Ready(string version, bool downloadPending = false) =>
        new(UpdateCheckStatus.ReadyToInstall, "0.1.1", RemoteVersion: version, DownloadPending: downloadPending);

    /// <summary>保存された記憶から、モニター M1 のスペース数を読む。保存がなければ null。</summary>
    private static int? SavedSpaceCount(string dir)
    {
        var saved = new SessionLayoutStore(Path.Combine(dir, "session-layout.json")).Load(expectedSessionId: 7);
        if (saved is null) return null;
        return SessionLayoutStore.ReadTopologies(saved).Single().Monitors.Single(m => m.DeviceName == "M1").Spaces.Count;
    }

    /// <summary>M1 に 2 スペース（w1 / w2）を作り、更新の準備ができた状態にする。</summary>
    private static (WindowRef W1, WindowRef W2, long[][] Before) PrepareTwoSpacesAndReadyUpdate(UpdateRig rig)
    {
        var w1 = new WindowRef(11, 1, "App1");
        var w2 = new WindowRef(22, 2, "App2");
        rig.Platform.AllWindows.Add(new(w1, "M1"));
        rig.Ctrl.Start();
        rig.Ctrl.AddSpaceOnTargetMonitor("M1");
        rig.Platform.AllWindows.Add(new(w2, "M1"));
        rig.Ctrl.Reconcile(showNotice: false);
        var before = SpaceWindows(rig.Ctrl, "M1");
        Assert.Equal([[w1.Handle], [w2.Handle]], before);
        rig.Ctrl.CheckForUpdates(manual: false);
        rig.Channel.CompleteCheck(Ready("0.1.2"));
        return (w1, w2, before);
    }

    [Fact]
    public void Msi_Update_Is_Announced_Once_Per_Version_And_Applying_Hands_The_Installer_Over_After_Restoring_Windows()
    {
        var dir = NewTempDir();
        try
        {
            var channel = new FakeUpdateChannel
            {
                ApplyMode = UpdateApplyMode.InstallerAfterExit,
                InstallerPath = Path.Combine(dir, "LiltSpace-v1.5.0-win-x64.msi"),
            };
            var rig = NewUpdateRig(dir, channel);
            var w1 = new WindowRef(901, 50, "App");
            rig.Platform.AllWindows.Add(new(w1, "M1"));
            rig.Ctrl.Start();
            rig.Ctrl.AddSpaceOnTargetMonitor("M1");
            Assert.Contains(w1.Handle, rig.Hider.HiddenHandles);

            rig.Ctrl.CheckForUpdates(manual: false);
            channel.CompleteCheck(Ready("1.5.0"));
            Assert.Equal(new UpdateUiState(UpdatePhase.Ready, "1.5.0"), rig.Platform.UpdateState);
            Assert.Single(rig.Platform.Notifications);

            rig.Ctrl.CheckForUpdates(manual: false);
            channel.CompleteCheck(Ready("1.5.0"));
            Assert.Single(rig.Platform.Notifications);

            rig.Ctrl.CheckForUpdates(manual: true);
            channel.CompleteCheck(Ready("1.5.0"), manual: true);
            Assert.Equal(2, rig.Platform.Notifications.Count);

            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(channel.InstallerPath, rig.Ctrl.PendingUpdateMsiPathAfterExit);
            Assert.True(rig.Platform.QuitRequested);
            Assert.Empty(rig.Hider.HiddenHandles);
            // 起動時の 1 スペースではなく、適用直前の 2 スペースが記憶に残る
            Assert.Equal(2, SavedSpaceCount(dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Store_Update_Without_A_Version_Number_Is_Announced_Once_As_A_New_Version()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            var storeReady = new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, "0.1.1");

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(storeReady);
            Assert.Equal(UpdatePhase.Ready, rig.Platform.UpdateState.Phase);
            Assert.Equal("更新して再起動", UpdateUiText.TrayItems(rig.Platform.UpdateState).Apply);
            var note = Assert.Single(rig.Platform.Notifications);
            Assert.Contains("新しいバージョン", note.Text);

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(storeReady);
            Assert.Single(rig.Platform.Notifications);

            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(1, rig.Channel.InstallCalls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Pressing_Check_Repeatedly_Runs_One_Check_And_Reports_It_As_Manual()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Ctrl.CheckForUpdates(manual: true);
            rig.Ctrl.CheckForUpdates(manual: true);

            Assert.Equal([false], rig.Channel.Checks);
            Assert.Equal(UpdatePhase.Checking, rig.Platform.UpdateState.Phase);

            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.1"));
            Assert.Equal(UpdateUiState.Idle, rig.Platform.UpdateState);
            var note = Assert.Single(rig.Platform.Notifications);
            Assert.Contains("最新バージョンです", note.Text);
            Assert.Contains(rig.Platform.SettingsStatusUpdates, u => u.Status?.Contains("最新バージョンです") == true && !u.IsError);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Background_Check_Failure_Is_Quiet_While_A_Manual_Failure_Is_Shown()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.Failed, "0.1.1", ErrorMessage: "network down"));
            Assert.Empty(rig.Platform.Notifications);
            Assert.Equal(UpdateUiState.Idle, rig.Platform.UpdateState);

            rig.Ctrl.CheckForUpdates(manual: true);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.Failed, "0.1.1", ErrorMessage: "network down"), manual: true);
            var note = Assert.Single(rig.Platform.Notifications);
            Assert.True(note.Warning);
            Assert.Contains(rig.Platform.SettingsStatusUpdates, u => u.Status == "network down" && u.IsError);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Sideloaded_Store_Build_Explains_Why_It_Cannot_Check_Only_When_Asked()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            var notAvailable = new UpdateCheckOutcome(UpdateCheckStatus.NotAvailable, "0.1.1", ErrorMessage: "Store から入手した版ではありません");

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(notAvailable);
            Assert.Empty(rig.Platform.Notifications);

            rig.Ctrl.CheckForUpdates(manual: true);
            rig.Channel.CompleteCheck(notAvailable, manual: true);
            var note = Assert.Single(rig.Platform.Notifications);
            Assert.False(note.Warning);
            Assert.Equal(notAvailable.ErrorMessage, note.Text);
            Assert.Equal(UpdateUiState.Idle, rig.Platform.UpdateState);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Github_Channel_Checks_Only_From_The_Msi_Install_And_Explains_Itself_In_The_Portable_Build()
    {
        var dir = NewTempDir();
        try
        {
            using var updater = new GitHubReleaseUpdater(dir, "0.1.1");
            var portable = new GitHubUpdateChannel(updater, installed: false, "0.1.1", () => AutoUpdateSettings.DefaultRepo);
            Assert.False(portable.AllowsBackgroundChecks);
            Assert.Equal(GitHubUpdateChannel.PortableMessage, portable.ManualCheckUnavailableMessage);

            var installed = new GitHubUpdateChannel(updater, installed: true, "0.1.1", () => AutoUpdateSettings.DefaultRepo);
            Assert.True(installed.AllowsBackgroundChecks);
            Assert.Null(installed.ManualCheckUnavailableMessage);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Background_Recheck_While_Ready_Keeps_The_Apply_Button_Even_If_It_Fails()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(Ready("0.1.2"));
            var seen = rig.Platform.UpdateStates.Count;

            rig.Ctrl.CheckForUpdates(manual: false);
            Assert.DoesNotContain(rig.Platform.UpdateStates.Skip(seen), s => s.Phase == UpdatePhase.Checking);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.Failed, "0.1.1", ErrorMessage: "offline"));
            Assert.Equal(new UpdateUiState(UpdatePhase.Ready, "0.1.2"), rig.Platform.UpdateState);

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.NotAvailable, "0.1.1"));
            Assert.Equal(new UpdateUiState(UpdatePhase.Ready, "0.1.2"), rig.Platform.UpdateState);

            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(1, rig.Channel.InstallCalls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Portable_Build_Answers_A_Manual_Check_Without_Contacting_Anything_And_Never_Checks_In_The_Background()
    {
        var dir = NewTempDir();
        try
        {
            var channel = new FakeUpdateChannel { AllowsBackgroundChecks = false, ManualCheckUnavailableMessage = GitHubUpdateChannel.PortableMessage };
            var rig = NewUpdateRig(dir, channel);
            rig.Ctrl.Start();

            Assert.DoesNotContain("ctrl_update_startup", rig.Timers.PendingOnce.Keys);
            Assert.DoesNotContain("ctrl_update_periodic", rig.Timers.Intervals.Keys);

            rig.Ctrl.CheckForUpdates(manual: true);
            Assert.Empty(channel.Checks);
            Assert.Equal(GitHubUpdateChannel.PortableMessage, Assert.Single(rig.Platform.Notifications).Text);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Auto_Update_Toggle_Is_Saved_And_Starts_Or_Stops_Background_Checks()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            Assert.Contains("ctrl_update_startup", rig.Timers.PendingOnce.Keys);
            Assert.Contains("ctrl_update_periodic", rig.Timers.Intervals.Keys);

            rig.Ctrl.SetAutoUpdateEnabled(false);
            Assert.DoesNotContain("ctrl_update_startup", rig.Timers.PendingOnce.Keys);
            Assert.DoesNotContain("ctrl_update_periodic", rig.Timers.Intervals.Keys);
            Assert.False(SettingsStore.Load(Path.Combine(dir, "settings.json")).Settings.EffectiveAutoUpdate.Enabled);
            Assert.False(rig.Ctrl.Settings.EffectiveAutoUpdate.Enabled);

            rig.Ctrl.SetAutoUpdateEnabled(true);
            Assert.Contains("ctrl_update_periodic", rig.Timers.Intervals.Keys);
            Assert.True(SettingsStore.Load(Path.Combine(dir, "settings.json")).Settings.EffectiveAutoUpdate.Enabled);

            rig.Timers.FireOnce("ctrl_update_startup");
            Assert.Equal([false], rig.Channel.Checks);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Store_Update_Restores_Windows_Before_Installing_And_Puts_The_Spaces_Back_When_It_Is_Canceled()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            var w1 = new WindowRef(11, 1, "App1");
            var w2 = new WindowRef(22, 2, "App2");
            rig.Platform.AllWindows.Add(new(w1, "M1"));
            rig.Ctrl.Start();
            rig.Ctrl.AddSpaceOnTargetMonitor("M1");
            rig.Platform.AllWindows.Add(new(w2, "M1"));
            rig.Ctrl.Reconcile(showNotice: false);
            var before = SpaceWindows(rig.Ctrl, "M1");
            Assert.Equal([[w1.Handle], [w2.Handle]], before);
            Assert.Contains(w1.Handle, rig.Hider.HiddenHandles);
            var hotkeys = rig.Platform.RegisteredHotkeyIds.Count;
            Assert.True(hotkeys > 0);

            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(Ready("0.1.2"));
            rig.Ctrl.ApplyUpdateAndRestart();

            Assert.Equal(1, rig.Channel.InstallCalls);
            Assert.Equal(["before:hidden=0:hotkeys=0"], rig.HookCalls);
            Assert.Equal(UpdatePhase.Applying, rig.Platform.UpdateState.Phase);
            Assert.Empty(rig.Timers.Intervals);
            Assert.Empty(new RecoveryJournal(Path.Combine(dir, "recovery.json")).Read().Windows);
            Assert.Equal(2, SavedSpaceCount(dir));

            // 適用中はスペース操作を受け付けない
            rig.Ctrl.AddSpaceOnTargetMonitor("M1");
            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(1, rig.Channel.InstallCalls);

            rig.Channel.CompleteInstall(new UpdateInstallOutcome(UpdateInstallStatus.Canceled));

            Assert.Equal(["before:hidden=0:hotkeys=0", "after"], rig.HookCalls);
            Assert.Equal(before, SpaceWindows(rig.Ctrl, "M1"));
            Assert.Contains(w1.Handle, rig.Hider.HiddenHandles);
            Assert.Equal(hotkeys, rig.Platform.RegisteredHotkeyIds.Count);
            Assert.Contains("ctrl_reconcile", rig.Timers.Intervals.Keys);
            Assert.Equal(new UpdateUiState(UpdatePhase.Ready, "0.1.2"), rig.Platform.UpdateState);
            Assert.Contains(rig.Platform.Notifications, n => n.Text.Contains("キャンセル") && !n.Warning);
            Assert.False(new SessionLayoutStore(Path.Combine(dir, "session-layout.json")).HasCleanExitMarker(expectedSessionId: 7));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Store_Update_Failure_Is_Reported_As_A_Warning_And_The_Update_Stays_Ready()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(Ready("0.1.2", downloadPending: true));
            rig.Ctrl.ApplyUpdateAndRestart();
            rig.Channel.CompleteInstall(new UpdateInstallOutcome(UpdateInstallStatus.Failed, "0x80070005"));

            Assert.Equal(new UpdateUiState(UpdatePhase.Ready, "0.1.2"), rig.Platform.UpdateState);
            Assert.Contains(rig.Platform.Notifications, n => n.Warning && n.Text.Contains("0x80070005"));
            Assert.Contains(rig.Platform.SettingsStatusUpdates, u => u.IsError && u.Status!.Contains("0x80070005"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Store_Update_Waits_Until_Windows_Would_Restart_The_App_After_Installing()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir, uptime: TimeSpan.FromSeconds(20));
            rig.Ctrl.Start();
            rig.Ctrl.CheckForUpdates(manual: true);
            rig.Channel.CompleteCheck(Ready("0.1.2"), manual: true);

            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(0, rig.Channel.InstallCalls);
            Assert.Equal(UpdatePhase.Applying, rig.Platform.UpdateState.Phase);
            Assert.Contains("ctrl_update_apply", rig.Timers.PendingOnce.Keys);
            // 待っていることと、始まると窓が戻ることを知らせる
            Assert.Contains(rig.Platform.Notifications, n => n.Text.Contains("秒後に更新を始めます") && n.Text.Contains("戻ります"));

            rig.Timers.FireOnce("ctrl_update_apply");
            Assert.Equal(1, rig.Channel.InstallCalls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Quitting_While_A_Store_Update_Runs_Ignores_The_Late_Result()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(Ready("0.1.2"));
            rig.Ctrl.ApplyUpdateAndRestart();

            rig.Ctrl.Shutdown(saveSessionLayout: true);
            rig.Channel.CompleteInstall(new UpdateInstallOutcome(UpdateInstallStatus.Canceled));

            Assert.Equal(["before:hidden=0:hotkeys=0"], rig.HookCalls);
            Assert.Empty(rig.Platform.RegisteredHotkeyIds);
            Assert.Empty(rig.Timers.Intervals);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Windows_Closing_The_App_For_The_Store_Update_Keeps_The_Layout_Saved_For_The_Restart()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            PrepareTwoSpacesAndReadyUpdate(rig);
            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(2, SavedSpaceCount(dir));

            // インストール中に Windows が送る WM_QUERYENDSESSION と WM_ENDSESSION
            rig.Ctrl.HandleEndSession();
            rig.Ctrl.HandleEndSession();

            Assert.Equal(2, SavedSpaceCount(dir));
            Assert.Empty(rig.Platform.RegisteredHotkeyIds);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Signing_Out_Outside_An_Update_Still_Forgets_The_Layouts()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            PrepareTwoSpacesAndReadyUpdate(rig);
            Assert.NotNull(SavedSpaceCount(dir));

            rig.Ctrl.HandleEndSession();

            Assert.Null(SavedSpaceCount(dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Store_Update_With_Layout_Memory_Off_Saves_Nothing_But_Still_Puts_The_Spaces_Back_On_Cancel()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir, settings: AppSettings.Defaults() with { RestoreLayoutOnRestart = false });
            var (w1, _, before) = PrepareTwoSpacesAndReadyUpdate(rig);

            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.False(File.Exists(Path.Combine(dir, "session-layout.json")));
            Assert.Empty(rig.Hider.HiddenHandles);

            rig.Channel.CompleteInstall(new UpdateInstallOutcome(UpdateInstallStatus.Canceled));
            Assert.Equal(before, SpaceWindows(rig.Ctrl, "M1"));
            Assert.Contains(w1.Handle, rig.Hider.HiddenHandles);
            Assert.False(File.Exists(Path.Combine(dir, "session-layout.json")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Canceling_An_Update_Started_Right_After_A_Display_Change_Waits_For_The_Display_And_Then_Restores_The_Spaces()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            var (w1, _, before) = PrepareTwoSpacesAndReadyUpdate(rig);

            rig.Ctrl.HandleDisplayChange();
            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.DoesNotContain("ctrl_display_debounce", rig.Timers.PendingOnce.Keys);

            rig.Channel.CompleteInstall(new UpdateInstallOutcome(UpdateInstallStatus.Canceled));
            Assert.Contains("ctrl_display_debounce", rig.Timers.PendingOnce.Keys);

            rig.Timers.FireOnce("ctrl_display_debounce");
            Assert.Equal(before, SpaceWindows(rig.Ctrl, "M1"));
            Assert.Contains(w1.Handle, rig.Hider.HiddenHandles);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Power_Resume_Schedules_Update_Check_Only_After_Interval_Elapsed_And_Records_Last_Check_Time()
    {
        var dir = NewTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
            var rig = NewUpdateRig(dir, utcNow: () => now);
            rig.Ctrl.Start();

            // 起動 15 秒後の初回確認を完了
            rig.Timers.FireOnce("ctrl_update_startup");
            Assert.Single(rig.Channel.Checks);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.3"));
            Assert.Equal(now, rig.Platform.LastUpdateCheckTime);

            // 2 時間後のスリープ復帰ではまだ 6 時間経過していないため確認予約しない
            now = now.AddHours(2);
            rig.Ctrl.OnPowerResume();
            Assert.DoesNotContain("ctrl_update_resume", rig.Timers.PendingOnce.Keys);

            // 7 時間後（実時計で 6 時間超過）のスリープ復帰で予約され、連続通知でも 1 回のみ
            now = now.AddHours(5);
            rig.Ctrl.OnPowerResume();
            rig.Ctrl.OnPowerResume();
            Assert.Contains("ctrl_update_resume", rig.Timers.PendingOnce.Keys);

            rig.Timers.FireOnce("ctrl_update_resume");
            Assert.Equal(2, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, "0.1.3", DownloadPending: true));
            Assert.Equal(now, rig.Platform.LastUpdateCheckTime);
            Assert.Equal(UpdatePhase.Ready, rig.Platform.UpdateState.Phase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Changing_Auto_Update_Interval_Persists_And_Controls_WallClock_Periodic_Checks()
    {
        var dir = NewTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var rig = NewUpdateRig(dir, utcNow: () => now);
            rig.Ctrl.Start();

            rig.Timers.FireOnce("ctrl_update_startup");
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.3"));
            Assert.Single(rig.Channel.Checks);

            // 1 時間間隔へ変更して保存されることを確認
            rig.Ctrl.SetAutoUpdateIntervalHours(1);
            Assert.Equal(1, rig.Ctrl.Settings.EffectiveAutoUpdate.IntervalHours);
            Assert.Equal(1, SettingsStore.Load(Path.Combine(dir, "settings.json")).Settings.EffectiveAutoUpdate.IntervalHours);

            // 30 分経過時点の定期監視ティックではまだ実行しない
            now = now.AddMinutes(30);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Single(rig.Channel.Checks);

            // 1 時間経過後の定期監視ティックで実行される
            now = now.AddMinutes(30);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Equal(2, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.3"));
            Assert.Equal(now, rig.Platform.LastUpdateCheckTime);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Changing_Interval_Before_First_Check_Keeps_Startup_Timer_And_Shortening_After_Elapsed_Triggers_Immediately()
    {
        var dir = NewTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var rig = NewUpdateRig(dir, utcNow: () => now);
            rig.Ctrl.Start();

            // 起動 15 秒以内（初回未実施）に間隔を変えても初回確認タイマーが消えない
            rig.Ctrl.SetAutoUpdateIntervalHours(24);
            Assert.Contains("ctrl_update_startup", rig.Timers.PendingOnce.Keys);

            rig.Timers.FireOnce("ctrl_update_startup");
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.3"));
            Assert.Single(rig.Channel.Checks);

            // 2 時間経過後に 24 時間→1 時間へ短縮すると、既に経過超過のため即確認が始まる
            now = now.AddHours(2);
            rig.Ctrl.SetAutoUpdateIntervalHours(1);
            Assert.Equal(2, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.3"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Apply_Pressed_During_Ready_Background_Recheck_Waits_Until_Recheck_Finishes()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            rig.Ctrl.Start();
            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Channel.CompleteCheck(Ready("0.1.4"));

            // Ready 中の定期確認が進行している間に「更新して再起動」や重複確認が来ても競合させない
            rig.Ctrl.CheckForUpdates(manual: false);
            rig.Ctrl.CheckForUpdates(manual: false);
            Assert.Equal(2, rig.Channel.Checks.Count);

            rig.Ctrl.ApplyUpdateAndRestart();
            Assert.Equal(0, rig.Channel.InstallCalls);

            // 定期確認が完了した直後に自動で適用へ進む
            rig.Channel.CompleteCheck(Ready("0.1.4"));
            Assert.Equal(1, rig.Channel.InstallCalls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Periodic_And_Resume_Checks_Recover_From_Clock_Rollback_And_Measure_Interval_From_Check_Start()
    {
        var dir = NewTempDir();
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var now = t0;
            var rig = NewUpdateRig(dir, utcNow: () => now);
            rig.Ctrl.Start();
            rig.Ctrl.SetAutoUpdateIntervalHours(1);

            // T0 に確認開始、通信で 20 秒遅れて完了した場合でも基準時刻は開始時刻 T0 に記録される
            rig.Timers.FireOnce("ctrl_update_startup");
            Assert.Single(rig.Channel.Checks);
            now = t0.AddSeconds(20);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.4"));
            Assert.Equal(t0, rig.Platform.LastUpdateCheckTime);

            // T0 + 59m59s ではまだ発火せず、T0 + 60m00s で遅延なく発火する
            now = t0.AddMinutes(59).AddSeconds(59);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Single(rig.Channel.Checks);

            now = t0.AddHours(1);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Equal(2, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.4"));
            Assert.Equal(t0.AddHours(1), rig.Platform.LastUpdateCheckTime);

            // 時計が大きく巻き戻った場合（-2 時間）は次回定期ティックで確認を再開する
            now = now.AddHours(-2);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Equal(3, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.4"));
            Assert.Equal(now, rig.Platform.LastUpdateCheckTime);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Failed_Checks_Back_Off_And_Resume_Grace_Suppresses_Early_Periodic_Tick()
    {
        var dir = NewTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var rig = NewUpdateRig(dir, utcNow: () => now);
            rig.Ctrl.Start();

            // 初回確認が失敗 → 15 分バックオフ
            rig.Timers.FireOnce("ctrl_update_startup");
            Assert.Single(rig.Channel.Checks);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.Failed, "0.1.4", ErrorMessage: "offline"));
            Assert.Null(rig.Platform.LastUpdateCheckTime);

            // 5 分後・10 分後の定期ティックはバックオフ中のためスキップされる
            now = now.AddMinutes(5);
            rig.Timers.FireInterval("ctrl_update_periodic");
            now = now.AddMinutes(5);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Single(rig.Channel.Checks);

            // 15 分経過で再試行され、2 回目失敗 → 30 分バックオフ
            now = now.AddMinutes(5);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Equal(2, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.Failed, "0.1.4", ErrorMessage: "offline"));

            now = now.AddMinutes(20);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Equal(2, rig.Channel.Checks.Count);

            // スリープ復帰時は失敗バックオフを解除して 20 秒後の復帰タイマーを予約し、その間の定期ティックを抑止する
            rig.Ctrl.OnPowerResume();
            Assert.Contains("ctrl_update_resume", rig.Timers.PendingOnce.Keys);

            now = now.AddSeconds(5);
            rig.Timers.FireInterval("ctrl_update_periodic");
            Assert.Equal(2, rig.Channel.Checks.Count);

            // 20 秒経過後に復帰タイマーが発火し、成功すればバックオフも解除される
            now = now.AddSeconds(15);
            rig.Timers.FireOnce("ctrl_update_resume");
            Assert.Equal(3, rig.Channel.Checks.Count);
            rig.Channel.CompleteCheck(new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, "0.1.4"));
            Assert.Equal(now, rig.Platform.LastUpdateCheckTime);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void External_Store_Update_CloseApp_Saves_Spaces_And_Restores_On_Next_Startup()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            var (w1, w2, before) = PrepareTwoSpacesAndReadyUpdate(rig);
            // アプリ内更新（Applying）に入っていない状態で、Microsoft Store 等から ENDSESSION_CLOSEAPP が届く
            rig.Ctrl.HandleEndSession(isAppUpdate: true);
            rig.Ctrl.HandleEndSession(isAppUpdate: true);

            Assert.Equal(2, SavedSpaceCount(dir));
            Assert.Empty(rig.Hider.HiddenHandles);
            Assert.True(new SessionLayoutStore(Path.Combine(dir, "session-layout.json")).HasCleanExitMarker(expectedSessionId: 7));

            // 更新後の新起動で、保存した 2 スペース構成がそのまま復元されること
            var hider2 = new FakeWindowHider();
            var platform2 = new FakePlatform(hider2);
            platform2.AllWindows.Add(new(w1, "M1"));
            platform2.AllWindows.Add(new(w2, "M1"));
            var ctrl2 = new SpacesController(
                new SpaceManager(), platform2, hider2, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"),
                new SessionLayoutStore(Path.Combine(dir, "session-layout.json")),
                sessionId: 7, appVersion: "0.1.5");
            ctrl2.Start();

            Assert.Equal(before, SpaceWindows(ctrl2, "M1"));
            Assert.Contains(w1.Handle, hider2.HiddenHandles);
            Assert.DoesNotContain(w2.Handle, hider2.HiddenHandles);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EndSession_During_Update_Countdown_Still_Saves_And_Preserves_Spaces()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir, uptime: TimeSpan.FromSeconds(20));
            PrepareTwoSpacesAndReadyUpdate(rig);
            rig.Ctrl.ApplyUpdateAndRestart(); // 60 秒待機中で _shuttingDown == false, _updatePhase == Applying

            rig.Ctrl.HandleEndSession(isAppUpdate: false);
            Assert.Equal(2, SavedSpaceCount(dir));
            Assert.Empty(rig.Hider.HiddenHandles);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShouldPreserveAcrossRecovery_Preserves_Version_Upgrade_And_CleanExit_But_Clears_SameVersion_Crash()
    {
        var dir = NewTempDir();
        try
        {
            var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));
            var snap = new TopologySnapshot(
                "m1",
                [new TopologyMonitor("m1", "M1", true, 0, 0, 1920, 1080, 0, [new TopologySpace(null, [])])]);

            // 1. 同一バージョン・異常終了（CleanExit=false）は消去対象
            Assert.True(store.SaveTopologies([snap], sessionId: 2, logonLuid: "0:1", appVersion: "0.1.5", cleanExit: false));
            Assert.False(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.5", isPackaged: true));

            // 2. 同一バージョンでも CleanExit=true（正常終了で 1 窓だけ復元失敗した等）は保持
            Assert.True(store.SaveTopologies([snap], sessionId: 2, logonLuid: "0:1", appVersion: "0.1.5", cleanExit: true));
            Assert.True(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.5", isPackaged: true));

            // 3. 旧バージョンから新バージョンへの更新起動（CleanExit=false でも Store 強制終了後）は保持
            Assert.True(store.SaveTopologies([snap], sessionId: 2, logonLuid: "0:1", appVersion: "0.1.4", cleanExit: false));
            Assert.True(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.5", isPackaged: true));
            Assert.True(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.5", isPackaged: false));

            // 4. AppVersion 未記録の旧版ファイル: Store パッケージ版は更新扱いとして保持、非パッケージ版は安全側で消去
            Assert.True(store.SaveTopologies([snap], sessionId: 2, logonLuid: "0:1", appVersion: null, cleanExit: false));
            Assert.True(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.5", isPackaged: true));
            Assert.False(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.5", isPackaged: false));

            // 5. セッション ID や LUID が異なる（ログオフ・再起動後）場合は絶対に保持しない
            Assert.False(store.ShouldPreserveAcrossRecovery(3, "0:1", "0.1.5", isPackaged: true));
            Assert.False(store.ShouldPreserveAcrossRecovery(2, "0:2", "0.1.5", isPackaged: true));

            // 6. Watchdog の MarkWatchdogRecovered はファイルを消さずに印を付け、更新起動のみ保持・同一版異常終了は消去と判別できる
            Assert.True(store.SaveTopologies([snap], sessionId: 2, logonLuid: "0:1", appVersion: "0.1.4", cleanExit: false));
            Assert.True(store.MarkWatchdogRecovered(2, "0:1"));
            Assert.True(store.HasWatchdogRecoveredMarker(2, "0:1"));
            Assert.True(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.2.0", isPackaged: true));
            Assert.False(store.ShouldPreserveAcrossRecovery(2, "0:1", "0.1.4", isPackaged: true));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void QueryAppUpdate_Is_NonDestructive_And_Startup_Consumes_CleanExit_Marker()
    {
        var dir = NewTempDir();
        try
        {
            var rig = NewUpdateRig(dir);
            var (w1, w2, before) = PrepareTwoSpacesAndReadyUpdate(rig);
            var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));

            // WM_QUERYENDSESSION(ENDSESSION_CLOSEAPP): 非破壊で CleanExit=true を保存し、タイマー・ホットキー・スペースは稼働継続
            rig.Ctrl.PrepareForAppUpdateEndSession();
            Assert.True(store.HasCleanExitMarker(expectedSessionId: 7));
            Assert.NotEmpty(rig.Platform.RegisteredHotkeyIds);
            Assert.Contains(w1.Handle, rig.Hider.HiddenHandles);

            // WM_ENDSESSION(wParam == 0) でキャンセルされたら CleanExit=false へ戻し、スペース操作もそのまま継続できる
            rig.Ctrl.HandleEndSessionCanceled();
            Assert.False(store.HasCleanExitMarker(expectedSessionId: 7));
            Assert.Equal(before, SpaceWindows(rig.Ctrl, "M1"));

            // 実際の更新終了後、新バージョン起動で復元すると即座に CleanExit=false / 新 AppVersion へ書き戻されてワンショット消費される
            rig.Ctrl.HandleEndSession(isAppUpdate: true);
            Assert.True(store.HasCleanExitMarker(expectedSessionId: 7));

            var hider2 = new FakeWindowHider();
            var platform2 = new FakePlatform(hider2);
            platform2.AllWindows.Add(new(w1, "M1"));
            platform2.AllWindows.Add(new(w2, "M1"));
            var ctrl2 = new SpacesController(
                new SpaceManager(), platform2, hider2, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")),
                AppSettings.Defaults(), Path.Combine(dir, "settings.json"),
                store, sessionId: 7, appVersion: "0.2.0");
            ctrl2.Start();

            Assert.Equal(before, SpaceWindows(ctrl2, "M1"));
            var afterBoot = store.Load(expectedSessionId: 7);
            Assert.NotNull(afterBoot);
            Assert.False(afterBoot!.CleanExit);
            Assert.False(afterBoot.WatchdogRecovered);
            Assert.Equal("0.2.0", afterBoot.AppVersion);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
