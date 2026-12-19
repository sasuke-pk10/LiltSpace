using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

/// <summary>スペース一覧のカードクリックで閉じる動き。</summary>
public sealed partial class SpacesControllerTests
{
    [Fact]
    public void Clicking_An_Inactive_Space_Card_Expands_Into_That_Space_Without_Sliding_The_Overview_First()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            var manager = new SpaceManager();
            var w1 = new WindowRef(711, 30, "One");
            var w2 = new WindowRef(712, 31, "Two");
            platform.AllWindows.Add(new(w1, "M1"));
            var ctrl = new SpacesController(
                manager, platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");
            platform.AllWindows.Add(new(w2, "M1"));
            platform.ForegroundHwnd = w2.Handle;
            ctrl.Reconcile(showNotice: false);
            var spaces = manager.GetMonitorSnapshot("M1").Spaces;

            ctrl.OpenOverview();
            var updatesBefore = platform.OverviewUpdateCount;
            ctrl.OnOverviewOpenSpace("M1", spaces[0].SpaceId);

            Assert.Equal(new SpaceStatus(1, 2), manager.GetStatus("M1"));
            var close = Assert.Single(platform.ExpandCloses);
            Assert.Equal(("M1", spaces[0].SpaceId), (close.MonitorId, close.SpaceId));
            // 閉じる動きには切替後の状態（クリックしたスペースが表示中）を渡す
            var m1 = close.States.Single(s => s.Monitor.Id == "M1");
            Assert.Equal(spaces[0].SpaceId, m1.Spaces.Single(s => s.IsActive).SpaceId);
            Assert.Contains(m1.Windows, w => w.Hwnd == w1.Handle);
            // 一覧の中で横スライドさせない（切替後に一覧を更新しない）
            Assert.Equal(updatesBefore, platform.OverviewUpdateCount);
            Assert.False(platform.IsOverviewVisible);
            Assert.Equal(w1.Handle, close.FocusHwnd);
            Assert.Contains(w1.Handle, platform.ActivatedHandles);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Clicking_The_Active_Space_Card_Closes_Normally()
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var manager = new SpaceManager();
            platform.AllWindows.Add(new(new WindowRef(721, 30, "One"), "M1"));
            var ctrl = new SpacesController(
                manager, platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.OpenOverview();

            ctrl.OnOverviewOpenSpace("M1", manager.ActiveSpaceId("M1"));

            Assert.False(platform.IsOverviewVisible);
            Assert.Empty(platform.ExpandCloses);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

public sealed partial class SpacesControllerTests
{
    [Fact]
    public void Switching_Spaces_Inside_The_Overview_Updates_It_To_The_New_Space_Without_Closing()
    {
        // 一覧の中で ←/→ で切り替えると一覧を新しいスペースの状態へ更新する（横スライドの起点）
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var manager = new SpaceManager();
            platform.AllWindows.Add(new(new WindowRef(731, 30, "One"), "M1"));
            var ctrl = new SpacesController(
                manager, platform, hider, new FakeTimerScheduler(),
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
            ctrl.Start();
            ctrl.AddSpaceOnTargetMonitor("M1");
            var spaces = manager.GetMonitorSnapshot("M1").Spaces;
            ctrl.OpenOverview();
            var updatesBefore = platform.OverviewUpdateCount;

            ctrl.OnOverviewNavigateSpace("M1", -1);

            Assert.Equal(new SpaceStatus(1, 2), manager.GetStatus("M1"));
            Assert.True(platform.OverviewUpdateCount > updatesBefore);
            Assert.True(platform.IsOverviewVisible);
            Assert.Empty(platform.ExpandCloses);
            Assert.Equal(spaces[0].SpaceId, platform.LastOverviewStates!.Single(s => s.Monitor.Id == "M1").Spaces.Single(s => s.IsActive).SpaceId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
