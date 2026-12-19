using LiltSpace.App;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

/// <summary>別スペースのアプリのダイアログ・ポップアップが前面に出たときのスペース追従。</summary>
public sealed partial class SpacesControllerTests
{
    private const string FollowTimer = "ctrl_follow_foreground";

    private sealed record PopupRig(
        string Dir, SpacesController Ctrl, SpaceManager Manager, FakePlatform Platform, FakeWindowHider Hider,
        FakeTimerScheduler Timers, ManualTimeProvider Clock, WindowRef App, WindowRef Other) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch { }
        }
    }

    /// <summary>スペース 1 に App（隠れている）、スペース 2 に Other を置き、スペース 2 を表示した状態。</summary>
    private static PopupRig NewPopupRig()
    {
        var dir = NewTempDir();
        var clock = new ManualTimeProvider();
        var manager = new SpaceManager(clock);
        var hider = new FakeWindowHider();
        var platform = new FakePlatform(hider);
        var timers = new FakeTimerScheduler();
        var app = new WindowRef(801, 40, "AppMain");
        var other = new WindowRef(802, 41, "Other");
        platform.AllWindows.Add(new(app, "M1"));
        platform.ForegroundHwnd = app.Handle;

        var ctrl = new SpacesController(
            manager, platform, hider, timers,
            new RecoveryJournal(Path.Combine(dir, "recovery.json")), AppSettings.Defaults(), Path.Combine(dir, "settings.json"));
        ctrl.Start();
        ctrl.AddSpaceOnTargetMonitor("M1");
        platform.AllWindows.Add(new(other, "M1"));
        platform.ForegroundHwnd = other.Handle;
        ctrl.Reconcile(showNotice: false);
        Assert.Equal(new SpaceStatus(2, 2), manager.GetStatus("M1"));
        Assert.Contains(app.Handle, hider.HiddenHandles);
        clock.AdvanceSeconds(3.0); // 隠した直後の猶予を過ぎてから操作する
        return new PopupRig(dir, ctrl, manager, platform, hider, timers, clock, app, other);
    }

    private static void BringToFront(PopupRig rig, long hwnd, long rootOwner)
    {
        rig.Platform.ForegroundHwnd = hwnd;
        rig.Ctrl.OnForegroundChanged(hwnd, rootOwner);
        rig.Timers.FireOnce(FollowTimer);
    }

    [Fact]
    public void Dialog_Without_PopupStyle_Follows_Its_Owner_Even_When_RootOwner_Is_Itself()
    {
        // WPF・Electron 型の所有窓は GA_ROOTOWNER が自分自身を返す。持ち主を 1 段ずつたどって追う
        using var rig = NewPopupRig();
        const long dialog = 901;
        rig.Platform.OwnerChains[dialog] = [rig.App.Handle];

        BringToFront(rig, dialog, rootOwner: dialog);

        Assert.Equal(new SpaceStatus(1, 2), rig.Manager.GetStatus("M1"));
        Assert.DoesNotContain(rig.App.Handle, rig.Hider.HiddenHandles);
        Assert.Contains(rig.Other.Handle, rig.Hider.HiddenHandles);
    }

    [Fact]
    public void Dialog_Follows_A_Managed_Window_In_The_Middle_Of_Its_Owner_Chain()
    {
        // ダイアログ → 管理外の中間窓 → 管理中の窓 → 管理外の隠しルート窓
        using var rig = NewPopupRig();
        const long dialog = 902, middle = 903, hiddenRoot = 904;
        rig.Platform.OwnerChains[dialog] = [middle, rig.App.Handle, hiddenRoot];

        BringToFront(rig, dialog, rootOwner: hiddenRoot);

        Assert.Equal(new SpaceStatus(1, 2), rig.Manager.GetStatus("M1"));
    }

    [Fact]
    public void Dialog_Of_A_Window_In_The_Active_Space_Does_Not_Switch_Even_If_A_Further_Owner_Is_Hidden()
    {
        using var rig = NewPopupRig();
        const long dialog = 905;
        // 近い持ち主（今のスペースの Other）で決まり、その先の別スペースの窓へは流れない
        rig.Platform.OwnerChains[dialog] = [rig.Other.Handle, rig.App.Handle];

        BringToFront(rig, dialog, rootOwner: rig.App.Handle);

        Assert.Equal(new SpaceStatus(2, 2), rig.Manager.GetStatus("M1"));
    }

    [Fact]
    public void New_Unowned_Dialog_Follows_The_Single_Blocked_Window_Of_Its_Thread_And_Joins_That_Space()
    {
        using var rig = NewPopupRig();
        var dialog = new WindowRef(906, 40, "#32770");
        rig.Platform.ThreadIds[rig.App.Handle] = 7;
        rig.Platform.ThreadIds[dialog.Handle] = 7;
        rig.Platform.DisabledHandles.Add(rig.App.Handle);
        rig.Platform.AllWindows.Add(new(dialog, "M1"));

        BringToFront(rig, dialog.Handle, rootOwner: dialog.Handle);

        Assert.Equal(new SpaceStatus(1, 2), rig.Manager.GetStatus("M1"));
        Assert.DoesNotContain(rig.App.Handle, rig.Hider.HiddenHandles);
        Assert.DoesNotContain(dialog.Handle, rig.Hider.HiddenHandles);
        Assert.Equal(("M1", 0), rig.Manager.LocateWindow(dialog.Handle));
    }

    [Fact]
    public void Unowned_Dialog_Does_Not_Switch_When_The_Blocked_Window_Is_Ambiguous_Or_Not_Blocked()
    {
        using var rig = NewPopupRig();
        var dialog = new WindowRef(907, 40, "#32770");
        rig.Platform.ThreadIds[rig.App.Handle] = 7;
        rig.Platform.ThreadIds[dialog.Handle] = 7;
        rig.Platform.AllWindows.Add(new(dialog, "M1"));

        // 待たされていない（操作できる）窓へは追わない
        BringToFront(rig, dialog.Handle, rootOwner: dialog.Handle);
        Assert.Equal(new SpaceStatus(2, 2), rig.Manager.GetStatus("M1"));

        // 今のスペースにも同じスレッドの待たされた窓があれば、どちらのダイアログか分からないので追わない
        rig.Platform.DisabledHandles.Add(rig.App.Handle);
        rig.Platform.ThreadIds[rig.Other.Handle] = 7;
        rig.Platform.DisabledHandles.Add(rig.Other.Handle);
        var second = new WindowRef(908, 40, "#32770");
        rig.Platform.ThreadIds[second.Handle] = 7;
        rig.Platform.AllWindows.Add(new(second, "M1"));
        BringToFront(rig, second.Handle, rootOwner: second.Handle);
        Assert.Equal(new SpaceStatus(2, 2), rig.Manager.GetStatus("M1"));
    }

    [Fact]
    public void Unowned_Window_That_Was_Already_Managed_Does_Not_Switch_To_A_Blocked_Window()
    {
        // 普段使いの窓の切り替えでは、同じスレッドの別の窓が待たされていても追わない
        using var rig = NewPopupRig();
        rig.Platform.ThreadIds[rig.App.Handle] = 7;
        rig.Platform.ThreadIds[rig.Other.Handle] = 7;
        rig.Platform.DisabledHandles.Add(rig.App.Handle);

        BringToFront(rig, rig.Other.Handle, rootOwner: rig.Other.Handle);

        Assert.Equal(new SpaceStatus(2, 2), rig.Manager.GetStatus("M1"));
    }
}
