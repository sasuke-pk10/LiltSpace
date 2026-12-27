using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Core.Tutorial;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed partial class SpacesControllerTests
{
    private sealed record Guide(SpacesController Ctrl, FakePlatform Platform, FakeWindowHider Hider, FakeTimerScheduler Timers, SessionLayoutStore Store)
    {
        public TutorialView View => Platform.Tutorial!;
        public int Spaces => Ctrl.Manager.GetStatus("M1").Total;
        public int Current => Ctrl.Manager.GetStatus("M1").Current;
        public void Press(HotkeyAction action) => Ctrl.HandleHotkey((int)action + 1);
        public void Click(TutorialCommand command) => Ctrl.OnTutorialCommand(command);

        /// <summary>「できました」の表示が終わるまで待つ。</summary>
        public void Next() => Timers.FireOnce("ctrl_tutorial_next");

        public void ToggleOverview()
        {
            Press(HotkeyAction.ToggleMissionControl);
            if (!Platform.IsOverviewVisible) Ctrl.OnOverviewHidden();
        }
    }

    /// <summary>窓 10・11 が開いた、入れたばかりの状態。</summary>
    private static void WithGuide(Action<Guide> test, bool withWindows = true, Action<FakePlatform>? prepare = null)
    {
        var dir = NewTempDir();
        try
        {
            var hider = new FakeWindowHider();
            var platform = new FakePlatform(hider);
            UseStableIds(platform);
            if (withWindows)
            {
                platform.AllWindows.Add(new(new WindowRef(10, 1, "One"), "M1"));
                platform.AllWindows.Add(new(new WindowRef(11, 1, "One"), "M1"));
                platform.ForegroundHwnd = 11;
            }
            prepare?.Invoke(platform);
            var timers = new FakeTimerScheduler();
            var store = new SessionLayoutStore(Path.Combine(dir, "session-layout.json"));
            var ctrl = new SpacesController(
                new SpaceManager(), platform, hider, timers,
                new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(),
                Path.Combine(dir, "settings.json"), store, sessionId: 3);
            ctrl.Start();
            test(new Guide(ctrl, platform, hider, timers, store));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, false, true, true, false)] // インストーラーとショートカットは、いつも --settings を付けて起動する
    [InlineData(true, true, false, false, false)]
    [InlineData(false, false, false, false, true)]
    [InlineData(false, true, true, false, true)]
    [InlineData(false, true, false, false, false)]
    public void Only_The_First_Launch_By_The_User_Shows_The_Guide_Instead_Of_The_Settings(
        bool firstRun, bool background, bool settingsRequested, bool guide, bool settings) => WithGuide(g =>
    {
        g.Ctrl.OpenInitialWindow(firstRun, background, settingsRequested);

        Assert.Equal(guide, g.Platform.Tutorial is not null);
        Assert.Equal(settings ? 1 : 0, g.Platform.SettingsOpenCount);
    });

    [Fact]
    public void If_The_Guide_Cannot_Be_Drawn_The_First_Launch_Opens_The_Settings() => WithGuide(g =>
    {
        g.Platform.TutorialAvailable = false;
        g.Ctrl.OpenInitialWindow(firstRun: true, background: false, settingsRequested: false);

        Assert.Equal(1, g.Platform.SettingsOpenCount);
        g.Press(HotkeyAction.AddSpace);
        Assert.Null(g.Platform.Tutorial);
    });

    [Fact]
    public void Pressing_The_Shown_Shortcuts_Finishes_The_Guide_And_Puts_Everything_Back() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Click(TutorialCommand.Start);

        foreach (var (step, action) in new[]
                 {
                     (TutorialStep.AddSpace, HotkeyAction.AddSpace),
                     (TutorialStep.GoBack, HotkeyAction.SwitchLeft),
                     (TutorialStep.MoveWindow, HotkeyAction.MoveWindowRight),
                     (TutorialStep.FollowWindow, HotkeyAction.SwitchRight),
                     (TutorialStep.Overview, HotkeyAction.ToggleMissionControl),
                     (TutorialStep.RemoveSpace, HotkeyAction.RemoveSpace),
                 })
        {
            Assert.Equal((step, action, false), (g.View.Step, g.View.Action, g.View.Done));
            if (step == TutorialStep.Overview)
            {
                g.ToggleOverview();
                Assert.Equal((step, true), (g.View.Step, g.View.OverviewOpen));
                g.ToggleOverview();
                continue;
            }
            g.Press(action);
            Assert.Equal((step, true), (g.View.Step, g.View.Done));
            g.Next();
        }

        Assert.Equal(TutorialStep.Finished, g.View.Step);
        Assert.Equal([[10L, 11L]], SpaceWindows(g.Ctrl, "M1"));
        g.Click(TutorialCommand.Close);
        Assert.Null(g.Platform.Tutorial);
        Assert.Equal(0, g.Platform.SettingsOpenCount);
    });

    [Fact]
    public void Pressing_Only_Next_Also_Finishes_The_Guide_Wherever_The_Cursor_And_Focus_Are() => WithGuide(g =>
    {
        g.Platform.AllWindows.Add(new(new WindowRef(90, 9, "Other"), "M2"));
        g.Ctrl.StartTutorial();
        g.Click(TutorialCommand.Start);
        g.Platform.CursorMonitor = g.Platform.Monitors[1];

        FinishWithNextOnly(g, foreground: 90);

        Assert.Equal("M1", g.Platform.TutorialMonitorId);
        Assert.Equal([10L, 11L], SpaceWindows(g.Ctrl, "M1").Single().Order());
        Assert.Equal([[90L]], SpaceWindows(g.Ctrl, "M2"));
    });

    [Fact]
    public void Next_While_A_Step_Is_Shown_As_Done_Only_Moves_On_To_The_Following_Step() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Click(TutorialCommand.Start);
        g.Press(HotkeyAction.AddSpace);
        Assert.True(g.View.Done);

        g.Click(TutorialCommand.Next);

        Assert.Equal((TutorialStep.GoBack, HotkeyAction.SwitchLeft, false), (g.View.Step, g.View.Action, g.View.Done));
        Assert.Equal((2, 2), (g.Current, g.Spaces));
    });

    [Fact]
    public void With_One_Screen_The_Guide_Does_Not_Mention_Where_The_Cursor_Has_To_Be() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        Assert.True(g.View.SwitchesAtCursor);

        Unplug(g.Platform, "M2");
        SettleDisplayChange(g.Ctrl, g.Timers);
        Assert.False(g.View.SwitchesAtCursor);
    });

    [Fact]
    public void Pressing_Two_Shortcuts_In_A_Row_Never_Leaves_The_Guide_Waiting() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Click(TutorialCommand.Start);
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Next();

        Assert.Equal((TutorialStep.MoveWindow, HotkeyAction.MoveWindowRight), (g.View.Step, g.View.Action));
    });

    [Fact]
    public void Adding_One_Space_Too_Many_Does_Not_Leave_The_Guide_Stuck() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.AddSpace);
        g.Next();
        Assert.Equal((TutorialStep.GoBack, HotkeyAction.SwitchLeft), (g.View.Step, g.View.Action));

        FinishWithNextOnly(g, foreground: 11);

        Assert.Equal([[10L, 11L], []], SpaceWindows(g.Ctrl, "M1").Select(s => s.Order().ToArray()));
    });

    [Fact]
    public void Removing_Your_Own_Space_Instead_Of_The_Practice_One_Still_Ends_The_Guide() => WithGuide(g =>
    {
        ReachRemoveStep(g);
        g.Press(HotkeyAction.SwitchLeft);
        g.Press(HotkeyAction.RemoveSpace);
        g.Next();
        Assert.Equal(TutorialStep.Finished, g.View.Step);

        g.Click(TutorialCommand.Close);
        Assert.Equal([10L, 11L], SpaceWindows(g.Ctrl, "M1").Single().Order());
        Assert.Empty(g.Hider.HiddenHandles);
    });

    [Fact]
    public void A_Space_Added_After_The_Guide_Is_Finished_Is_Yours_To_Keep() => WithGuide(g =>
    {
        ReachRemoveStep(g);
        g.Press(HotkeyAction.SwitchLeft);
        g.Press(HotkeyAction.RemoveSpace);
        g.Next();
        g.Press(HotkeyAction.AddSpace);

        g.Click(TutorialCommand.Close);

        Assert.Equal(2, g.Spaces);
    });

    [Fact]
    public void Before_Removing_The_Guide_Leads_Back_To_The_Practice_Space_So_Your_Own_Space_Is_Kept() => WithGuide(g =>
    {
        ReachRemoveStep(g);
        g.Press(HotkeyAction.SwitchLeft);
        Assert.Equal((TutorialStep.RemoveSpace, HotkeyAction.SwitchRight), (g.View.Step, g.View.Action));

        g.Click(TutorialCommand.Next);
        Assert.Equal(HotkeyAction.RemoveSpace, g.View.Action);
        g.Press(HotkeyAction.RemoveSpace);
        Assert.Equal([10L, 11L], SpaceWindows(g.Ctrl, "M1").Single().Order());
    });

    [Fact]
    public void Wandering_To_The_Empty_Practice_Space_Does_Not_Skip_Moving_A_Window() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Next();
        g.Press(HotkeyAction.SwitchRight);

        Assert.Equal((TutorialStep.MoveWindow, HotkeyAction.SwitchLeft), (g.View.Step, g.View.Action));
        g.Press(HotkeyAction.SwitchLeft);
        Assert.Equal(HotkeyAction.MoveWindowRight, g.View.Action);
    });

    [Fact]
    public void With_No_Windows_Open_The_Guide_Skips_Moving_One() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Next();

        Assert.Equal(TutorialStep.Overview, g.View.Step);
    }, withWindows: false);

    [Fact]
    public void Closing_The_Last_Window_While_Asked_To_Move_One_Goes_On_To_The_Overview() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Next();
        Assert.Equal(TutorialStep.MoveWindow, g.View.Step);

        g.Platform.AllWindows.Clear();
        g.Timers.FireInterval("ctrl_reconcile");

        Assert.Equal(TutorialStep.Overview, g.View.Step);
    });

    [Fact]
    public void With_Every_Window_Minimized_The_Guide_Skips_Moving_One() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Hider.KeptMinimizedHandles.UnionWith([10L, 11L]);
        g.Press(HotkeyAction.SwitchLeft);
        g.Next();

        Assert.Equal(TutorialStep.Overview, g.View.Step);
    });

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Skipping_Halfway_Brings_The_Moved_Window_Back(bool firstRun, int settingsOpened) => WithGuide(g =>
    {
        g.Ctrl.StartTutorial(firstRun);
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Press(HotkeyAction.MoveWindowRight);
        Assert.Contains(11L, g.Hider.HiddenHandles);

        g.Click(TutorialCommand.Skip);

        Assert.Null(g.Platform.Tutorial);
        Assert.Equal([10L, 11L], SpaceWindows(g.Ctrl, "M1").Single().Order());
        Assert.Empty(g.Hider.HiddenHandles);
        Assert.Equal(settingsOpened, g.Platform.SettingsOpenCount);
    });

    [Fact]
    public void Skipping_Keeps_Spaces_That_Are_Not_Part_Of_The_Practice() => WithGuide(g =>
    {
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.AddSpace);
        Assert.Equal(4, g.Spaces);

        g.Click(TutorialCommand.Skip);

        Assert.Equal((3, 1), (g.Spaces, g.Current));
    });

    [Fact]
    public void Someone_With_Several_Spaces_Ends_Up_Where_They_Started() => WithGuide(g =>
    {
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Ctrl.StartTutorial();
        ReachRemoveStep(g);
        g.Press(HotkeyAction.RemoveSpace);
        g.Next();

        Assert.Equal((TutorialStep.Finished, 2, 1), (g.View.Step, g.Spaces, g.Current));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Store の更新が始まる前の知らせ
    public void Quitting_During_The_Guide_Does_Not_Bring_The_Practice_Space_Back_Next_Time(bool storeUpdate) => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Press(HotkeyAction.MoveWindowRight);

        if (storeUpdate) g.Ctrl.PrepareForAppUpdateEndSession();
        else g.Ctrl.Shutdown();

        var saved = SavedTopology(g.Store, TopologyKey.From(["panel-a", "panel-b"])!)!;
        Assert.Equal([10L, 11L], saved.Monitors[0].Spaces.Single().Windows.Select(w => w.Window.Handle).Order());
        Assert.Empty(g.Hider.HiddenHandles);
        Assert.Null(g.Platform.Tutorial);
    });

    [Fact]
    public void A_Display_Change_Tidies_Up_And_Lets_The_Practice_Start_Again() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Press(HotkeyAction.MoveWindowRight);
        Unplug(g.Platform, "M2");
        SettleDisplayChange(g.Ctrl, g.Timers);

        Assert.Equal((TutorialStep.AddSpace, 1), (g.View.Step, g.Spaces));
        Assert.Empty(g.Hider.HiddenHandles);
        g.Press(HotkeyAction.AddSpace);
        g.Next();
        Assert.Equal(TutorialStep.GoBack, g.View.Step);
    });

    [Fact]
    public void Unplugging_The_Screen_Used_For_Practice_Leaves_No_Practice_Space_Behind() => WithGuide(g =>
    {
        g.Platform.CursorMonitor = g.Platform.Monitors[1];
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Platform.ForegroundHwnd = 20;
        g.Press(HotkeyAction.MoveWindowRight);
        Assert.Equal([[], [20L]], SpaceWindows(g.Ctrl, "M2"));

        var external = Unplug(g.Platform, "M2");
        g.Platform.CursorMonitor = null;
        SettleDisplayChange(g.Ctrl, g.Timers);
        Assert.Equal((TutorialStep.AddSpace, "M1"), (g.View.Step, g.Platform.TutorialMonitorId));
        Assert.Equal([[10L, 11L], [20L]], SpaceWindows(g.Ctrl, "M1").Select(s => s.Order().ToArray()));

        g.Click(TutorialCommand.Next);
        Assert.Equal((3, true), (g.Spaces, g.View.Done));
        g.Click(TutorialCommand.Skip);

        g.Platform.Monitors.Add(external);
        SettleDisplayChange(g.Ctrl, g.Timers);
        Assert.Equal([10L, 11L], SpaceWindows(g.Ctrl, "M1").Single().Order());
        Assert.Equal([[20L]], SpaceWindows(g.Ctrl, "M2"));
    }, prepare: p => p.AllWindows.Add(new(new WindowRef(20, 2, "Two"), "M2")));

    [Fact]
    public void Skipping_While_An_Unplugged_Screen_Settles_Just_Closes_The_Guide() => WithGuide(g =>
    {
        g.Platform.CursorMonitor = g.Platform.Monitors[1];
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.AddSpace);
        Unplug(g.Platform, "M2");
        g.Ctrl.HandleDisplayChange();

        g.Click(TutorialCommand.Skip);

        Assert.Null(g.Platform.Tutorial);
    });

    [Fact]
    public void Restoring_All_Windows_Closes_The_Guide() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Ctrl.RestoreEverything();
        g.Next();

        Assert.Null(g.Platform.Tutorial);
    });

    [Fact]
    public void The_Guide_Knows_Which_Shortcuts_Are_Taken_And_Notices_When_That_Is_Fixed() => WithGuide(g =>
    {
        g.Ctrl.StartTutorial();
        Assert.Equal([HotkeyAction.AddSpace], g.View.Unavailable);

        Assert.True(Hotkey.TryParse("Ctrl+Alt+M", out var free, out _));
        g.Platform.TakenHotkeyIds.Clear();
        Assert.True(g.Ctrl.UpdateHotkey(HotkeyAction.AddSpace, free!).Ok);
        Assert.Empty(g.View.Unavailable);
        Assert.Equal("Ctrl+Alt+M", g.View.Hotkeys[HotkeyAction.AddSpace].DisplayText);

        g.Platform.TakenHotkeyIds.Add((int)HotkeyAction.SwitchLeft + 1);
        g.Ctrl.ResetHotkeysToDefault();
        Assert.Equal([HotkeyAction.SwitchLeft], g.View.Unavailable);
    }, prepare: p => p.TakenHotkeyIds.Add((int)HotkeyAction.AddSpace + 1));

    private static void FinishWithNextOnly(Guide g, long foreground)
    {
        for (var i = 0; i < 20 && g.View.Step != TutorialStep.Finished; i++)
        {
            g.Platform.ForegroundHwnd = foreground;
            g.Click(TutorialCommand.Next);
            if (g.View is { Step: TutorialStep.Overview, OverviewOpen: true } && !g.Platform.IsOverviewVisible) g.Ctrl.OnOverviewHidden();
            g.Next();
        }
        Assert.Equal(TutorialStep.Finished, g.View.Step);
    }

    private static void ReachRemoveStep(Guide g)
    {
        g.Ctrl.StartTutorial();
        g.Press(HotkeyAction.AddSpace);
        g.Press(HotkeyAction.SwitchLeft);
        g.Press(HotkeyAction.MoveWindowRight);
        g.Press(HotkeyAction.SwitchRight);
        g.Next();
        g.ToggleOverview();
        g.ToggleOverview();
        Assert.Equal((TutorialStep.RemoveSpace, HotkeyAction.RemoveSpace), (g.View.Step, g.View.Action));
    }
}
