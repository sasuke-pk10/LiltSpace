using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed partial class SpacesControllerTests
{
    private static readonly SwipeUpdate SwipeEnd = new(SwipePhase.End, 200, -50, -300);

    private static SwipeUpdate SwipeBegin(int direction = -1) => new(SwipePhase.Begin, 100, Direction: direction);

    /// <summary>スペース 1（窓 10・11）・2（窓 20）・3（窓 30）を作り、2 を表示した状態にする。</summary>
    private static void WithThreeSpaces(Action<SpacesController, FakePlatform, FakeWindowHider, FakeTimerScheduler> test, AppSettings? settings = null) =>
        WithThreeSpaces((ctrl, platform, hider, timers, _) => test(ctrl, platform, hider, timers), settings);

    private static void WithThreeSpaces(Action<SpacesController, FakePlatform, FakeWindowHider, FakeTimerScheduler, string> test, AppSettings? settings = null)
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            var timers = new FakeTimerScheduler();
            platform.AllWindows.Add(new(new WindowRef(10, 1, "One"), "M1"));
            platform.AllWindows.Add(new(new WindowRef(11, 1, "One"), "M1"));
            platform.WindowRects[10] = new(100, 100, 700, 600);
            platform.WindowRects[11] = new(300, 200, 900, 800);
            platform.ForegroundHwnd = 11;
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), settings ?? AppSettings.Defaults(),
                Path.Combine(dir, "settings.json"),
                new SessionLayoutStore(Path.Combine(dir, "session-layout.json")), sessionId: 3);
            ctrl.Start();
            foreach (var h in new[] { 20L, 30L })
            {
                ctrl.AddSpaceOnTargetMonitor();
                platform.AllWindows.Add(new(new WindowRef(h, (int)h, "App"), "M1"));
                platform.WindowRects[h] = new(200, 100, 1000, 700);
                platform.ForegroundHwnd = h;
                timers.FireInterval("ctrl_reconcile");
            }
            ctrl.SwitchSpaceOnTargetMonitor(-1);
            Assert.Equal(1, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
            platform.Events.Clear();
            hider.HideCalls.Clear();
            hider.ShowCalls.Clear();
            test(ctrl, platform, hider, timers, dir);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Touching_The_Pad_Moves_Only_The_Picture_Until_The_Fingers_Are_Lifted() => WithThreeSpaces((ctrl, platform, hider, _) =>
    {
        ctrl.OnTouchpadSwipe(SwipeBegin());
        ctrl.OnTouchpadSwipe(new(SwipePhase.Move, 108, -12.5));

        Assert.Equal(["swipe_begin:100", "swipe_drag:-12.5@108"], platform.Events);
        Assert.Empty(hider.HideCalls);
        Assert.Empty(hider.ShowCalls);
        Assert.Equal(1, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
    });

    [Fact]
    public void The_Swipe_Shows_The_Current_Space_Between_Its_Neighbours_With_The_Focused_Window_In_Front() => WithThreeSpaces((ctrl, platform, _, _) =>
    {
        ctrl.OnTouchpadSwipe(SwipeBegin());

        var scene = platform.LastSwipeScene!;
        Assert.Equal([20L], scene.Current.WindowHandles);
        Assert.Equal([10L, 11L], scene.Left!.WindowHandles);
        Assert.Equal([30L], scene.Right!.WindowHandles);
        Assert.Equal([(11L, new PixelRect(300, 200, 900, 800)), (10L, new PixelRect(100, 100, 700, 600))], scene.Left.Windows);
        Assert.Equal(80, platform.LastSwipeTravelMm);
    });

    [Theory]
    [InlineData(-1, 0, 10L, 11L)]
    [InlineData(1, 2, 30L)]
    public void Lifting_The_Fingers_Switches_Behind_The_Moving_Picture(int slot, int index, params long[] shown) => WithThreeSpaces((ctrl, platform, hider, _) =>
    {
        platform.SwipeReleaseSlot = slot;
        var slides = platform.SlideBeginCount;
        ctrl.OnTouchpadSwipe(SwipeBegin());
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal(index, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
        Assert.Equal([20L], hider.HideCalls);
        Assert.Equal(shown, hider.ShowCalls.Order());
        Assert.Equal(shown, platform.LastLanding!.WindowHandles.Order());
        Assert.Equal(slides, platform.SlideBeginCount);
        // 前面化の準備は、ウィンドウを動かす前に済ませる
        Assert.Equal(["swipe_begin:100", "swipe_release:-50:-300", "claim_foreground", $"hud:M1:{index + 1}/3", $"swipe_land:{slot}"], platform.Events);

        platform.ActivatedHandles.Clear();
        platform.PendingSwipeFinish!();
        Assert.Equal([shown[^1]], platform.ActivatedHandles);
    });

    [Fact]
    public void Letting_Go_Before_Halfway_Leaves_Every_Window_Alone() => WithThreeSpaces((ctrl, platform, hider, _) =>
    {
        platform.SwipeReleaseSlot = 0;
        ctrl.OnTouchpadSwipe(SwipeBegin());
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal(["swipe_begin:100", "swipe_release:-50:-300"], platform.Events);
        Assert.Empty(hider.HideCalls);
        Assert.Equal(1, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
    });

    [Fact]
    public void A_Swipe_Right_After_A_Shortcut_Key_Does_Not_Stop_The_Window_From_Coming_To_The_Front() => WithThreeSpaces((ctrl, platform, _, timers) =>
    {
        ctrl.SwitchSpaceOnTargetMonitor(1);
        platform.ActivatedHandles.Clear();
        ctrl.OnTouchpadSwipe(SwipeBegin());

        // 隠したウィンドウが前面のまま残ると、あとで元のスペースへ引き戻される
        timers.FireOnce("ctrl_pre_focus");
        Assert.Equal([30L], platform.ActivatedHandles);
    });

    [Fact]
    public void An_Interrupted_Swipe_Returns_The_Picture() => WithThreeSpaces((ctrl, platform, hider, _) =>
    {
        ctrl.OnTouchpadSwipe(SwipeBegin());
        ctrl.OnTouchpadSwipe(new(SwipePhase.Cancel));
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal(["swipe_begin:100", "swipe_return"], platform.Events);
        Assert.Empty(hider.HideCalls);
    });

    [Fact]
    public void A_Space_That_Disappeared_During_The_Swipe_Is_Not_Switched_To() => WithThreeSpaces((ctrl, platform, hider, _) =>
    {
        platform.SwipeReleaseSlot = 1;
        ctrl.OnTouchpadSwipe(SwipeBegin());
        ctrl.RemoveSpaceOnTargetMonitor("M1", platform.LastSwipeScene!.Right!.SpaceId);
        hider.HideCalls.Clear();
        platform.Events.Clear();
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal(["swipe_release:-50:-300", "swipe_return"], platform.Events);
        Assert.Empty(hider.HideCalls);
        Assert.Equal(1, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
    });

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(1, 0)]
    public void While_The_Overview_Is_Open_A_Swipe_Moves_One_Space_Without_Following(int direction, int index) => WithThreeSpaces((ctrl, platform, _, _) =>
    {
        ctrl.ToggleOverview();
        Assert.True(platform.IsOverviewVisible);
        platform.Events.Clear();

        ctrl.OnTouchpadSwipe(SwipeBegin(direction));
        ctrl.OnTouchpadSwipe(new(SwipePhase.Move, 108, 40 * direction));
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal(index, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
        Assert.DoesNotContain(platform.Events, e => e.StartsWith("swipe", StringComparison.Ordinal));
    });

    [Fact]
    public void Without_The_Following_Display_A_Swipe_Still_Switches_Once() => WithThreeSpaces((ctrl, platform, _, _) =>
    {
        platform.SwipeAvailable = false;
        ctrl.OnTouchpadSwipe(SwipeBegin(-1));
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal(2, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
        Assert.Equal("claim_foreground", platform.Events.SkipWhile(e => !e.StartsWith("swipe_begin", StringComparison.Ordinal)).ElementAt(1));
        Assert.Contains("slide_begin:M1", platform.Events);
    });

    [Fact]
    public void Windows_Opened_During_A_Swipe_Are_Not_Collected_Until_It_Ends() => WithThreeSpaces((ctrl, platform, _, timers) =>
    {
        ctrl.OnTouchpadSwipe(SwipeBegin());
        platform.AllWindows.Add(new(new WindowRef(40, 40, "Late"), "M1"));

        timers.FireInterval("ctrl_reconcile");
        Assert.Equal([20L], ctrl.Manager.ActiveWindows("M1").Select(w => w.Handle));

        platform.IsSwipeActive = false;
        timers.FireInterval("ctrl_reconcile");
        Assert.Equal([20L, 40L], ctrl.Manager.ActiveWindows("M1").Select(w => w.Handle));
    });

    [Fact]
    public void A_Window_Opened_Just_Before_Or_During_The_Swipe_Stays_In_The_Space_It_Was_Opened_In() => WithThreeSpaces((ctrl, platform, hider, _) =>
    {
        platform.SwipeReleaseSlot = 1;
        platform.AllWindows.Add(new(new WindowRef(40, 40, "Before"), "M1"));
        ctrl.OnTouchpadSwipe(SwipeBegin());
        Assert.Equal([20L, 40L], platform.LastSwipeScene!.Current.WindowHandles);

        platform.AllWindows.Add(new(new WindowRef(50, 50, "During"), "M1"));
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal([20L, 40L, 50L], hider.HideCalls.Order());
        Assert.Equal([30L], ctrl.Manager.ActiveWindows("M1").Select(w => w.Handle));
    });

    [Fact]
    public void A_Switch_That_Could_Not_Be_Made_Returns_The_Picture() => WithThreeSpaces((ctrl, platform, hider, _, dir) =>
    {
        platform.SwipeReleaseSlot = 1;
        ctrl.OnTouchpadSwipe(SwipeBegin());
        var journal = Path.Combine(dir, "recovery.json");
        File.Delete(journal);
        Directory.CreateDirectory(journal);
        ctrl.OnTouchpadSwipe(SwipeEnd);

        Assert.Equal("swipe_return", platform.Events[^1]);
        Assert.Empty(hider.HideCalls);
        Assert.Equal(1, ctrl.Manager.GetMonitorSnapshot("M1").ActiveIndex);
    });

    [Fact]
    public void Nothing_Is_Shown_Beyond_The_First_Space() => WithThreeSpaces((ctrl, platform, _, _) =>
    {
        ctrl.SwitchSpaceOnTargetMonitor(-1);
        ctrl.OnTouchpadSwipe(SwipeBegin());

        Assert.Null(platform.LastSwipeScene!.Left);
        Assert.Equal([20L], platform.LastSwipeScene.Right!.WindowHandles);
    });

    [Fact]
    public void The_Pad_Is_Not_Read_Unless_The_Setting_Is_On()
    {
        WithThreeSpaces((_, platform, _, _) => Assert.Equal(0, platform.TouchpadSwipeFingers));
        WithThreeSpaces(
            (ctrl, platform, _, _) =>
            {
                Assert.Equal(3, platform.TouchpadSwipeFingers);
                ctrl.OnTouchpadSwipe(SwipeBegin());
                Assert.Equal(60, platform.LastSwipeTravelMm);
            },
            AppSettings.Defaults() with { TouchpadSwipeFingers = 3, TouchpadSwipeTravel = AppSettings.SwipeTravelShort });
    }

    [Fact]
    public void Turning_The_Swipe_On_In_The_Settings_Is_Saved_And_Applied_At_Once() => WithThreeSpaces((ctrl, platform, _, _, dir) =>
    {
        ctrl.SetTouchpadSwipeFingers(4);
        ctrl.SetTouchpadSwipeTravel(AppSettings.SwipeTravelLong);

        Assert.Equal(4, platform.TouchpadSwipeFingers);
        ctrl.OnTouchpadSwipe(SwipeBegin());
        Assert.Equal(100, platform.LastSwipeTravelMm);
        Assert.Equal([false, false], platform.SettingsStatusUpdates.Select(u => u.IsError));
        var saved = SettingsStore.Load(Path.Combine(dir, "settings.json")).Settings;
        Assert.Equal((4, AppSettings.SwipeTravelLong), (saved.TouchpadSwipeFingers, saved.TouchpadSwipeTravel));

        platform.TouchpadPresent = false;
        ctrl.SetTouchpadSwipeFingers(3);
        Assert.True(platform.SettingsStatusUpdates[^1].IsError);
        Assert.Contains("見つかりません", platform.SettingsStatusUpdates[^1].Status);
        ctrl.SetTouchpadSwipeFingers(0);
        Assert.Equal(0, platform.TouchpadSwipeFingers);
    });
}
