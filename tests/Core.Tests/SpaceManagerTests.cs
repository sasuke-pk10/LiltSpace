using LiltSpace.Core.Spaces;

namespace LiltSpace.Core.Tests;

public sealed class SpaceManagerTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.FromSeconds(100).Ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private static WindowRef W(long h, int pid = 10, string cls = "App") => new(h, pid, cls);

    [Fact]
    public void Switch_Add_Remove_And_Reorder_Are_Per_Monitor()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };

        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1");
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M1"));
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M2"));

        // M1 にスペース追加 -> w1 が隠れ M2 は影響なし
        var add = sm.AddSpace("M1");
        Assert.NotNull(add);
        Assert.Equal([w1], add!.Hide);
        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("M1"));
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M2"));

        // M1 のスペース 2 に w3 が現れる
        sm.Reconcile(["M1", "M2"], [new(w2, "M2"), new(w3, "M1")], alive.Contains, "M1");

        // 並べ替え: スペース 2 (index 1, active) を index 0 へ移動 -> アクティブ追従
        var idsBefore = sm.GetMonitorSnapshot("M1").Spaces.Select(s => s.SpaceId).ToList();
        Assert.True(sm.ReorderSpace("M1", 1, 0));
        Assert.Equal(new SpaceStatus(1, 2), sm.GetStatus("M1"));
        Assert.Equal([idsBefore[1], idsBefore[0]], sm.GetMonitorSnapshot("M1").Spaces.Select(s => s.SpaceId).ToList());

        // 切替で w3 隠れ w1 表示
        var sw = sm.Switch("M1", +1);
        Assert.NotNull(sw);
        Assert.Equal([w3], sw!.Hide);
        Assert.Equal([w1], sw.Show);
        Assert.Equal(w1.Handle, sw.Focus);

        // スペース削除 -> 隣へ合流し w3 が表示される
        var rem = sm.RemoveSpace("M1");
        Assert.NotNull(rem);
        Assert.Equal([w3], rem!.Show);
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M1"));
        // 最後の 1 つは削除不可
        Assert.Null(sm.RemoveSpace("M1"));
    }

    [Fact]
    public void CrossMonitor_Move_And_Monitor_Disconnect_Reconnect_Restore()
    {
        var sm = new SpaceManager();
        var w1 = W(101);
        var w2 = W(201);
        var w3 = W(202);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };

        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1");
        sm.AddSpace("M2");
        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w3, "M2")], alive.Contains, "M1");
        // M2: space 0 = [w2] (hidden), space 1 = [w3] (active)

        // クロスモニター移動: M1 の w1 を M2 の space 0（非アクティブ）へ移動 -> relocate + hide
        var mv = sm.MoveWindowToMonitorSpace(w1, "M2", 0);
        Assert.NotNull(mv);
        Assert.Equal([w1], mv!.Plan.Hide);
        Assert.Contains(new WindowRelocation(w1, "M2"), mv.Plan.EffectiveRelocate);

        // M2 切断 -> M2 の 2 スペースが M1 の末尾へ統合され、M2 アクティブだった w3 が隠蔽される
        var disc = sm.Reconcile(["M1"], [], alive.Contains, "M1");
        Assert.Equal(new SpaceStatus(1, 3), sm.GetStatus("M1"));
        Assert.Contains(w3, disc.Hide);
        Assert.NotNull(sm.PopTopologyNotice());

        // M2 再接続 -> M2 の元の 2 スペース構成とアクティブ位置 (space 1: w3) が自動復元される
        var recon = sm.Reconcile(["M1", "M2"], [], alive.Contains, "M1");
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M1"));
        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("M2"));
        Assert.Contains(w3, recon.Show);
        Assert.Contains(new WindowRelocation(w3, "M2"), recon.EffectiveRelocate);
        Assert.Contains(w1, sm.GetMonitorSnapshot("M2").Spaces[0].Windows);
        Assert.Contains(w2, sm.GetMonitorSnapshot("M2").Spaces[0].Windows);
    }

    [Fact]
    public void SessionLayout_Export_And_Import_Restores_Spaces_And_Windows_On_Restart()
    {
        var sm1 = new SpaceManager();
        var w1 = W(1001, 50, "Editor");
        var w2 = W(1002, 51, "Browser");
        var w3 = W(1003, 52, "Terminal");
        var wDead = W(1004, 53, "ClosedApp");
        var wNew = W(1005, 54, "NewApp");
        var alive1 = new HashSet<WindowRef> { w1, w2, w3, wDead };

        sm1.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w3, "M2")], alive1.Contains, "M1");
        sm1.AddSpace("M1");
        sm1.Reconcile(["M1", "M2"], [new(w2, "M1"), new(wDead, "M1"), new(w3, "M2")], alive1.Contains, "M1");
        sm1.NoteFocus("M1", w2.Handle);

        var exported = sm1.ExportSessionLayout(sessionId: 7);

        // 再起動後の新しい SpaceManager: 全ウィンドウが表示復元された状態（wDead は閉じて wNew が新規登場）
        var sm2 = new SpaceManager();
        var visibleAfterRestart = new List<VisibleWindow>
        {
            new(w1, "M1"),
            new(w2, "M1"),
            new(w3, "M2"),
            new(wNew, "M2"),
        };

        var plan = sm2.ImportSessionLayout(exported, ["M1", "M2"], visibleAfterRestart);

        // M1 は 2 スペース・アクティブはスペース 2（w2）、スペース 1 の w1 は Hide 対象
        Assert.Equal(new SpaceStatus(2, 2), sm2.GetStatus("M1"));
        Assert.Equal([w1], sm2.GetMonitorSnapshot("M1").Spaces[0].Windows);
        Assert.Equal([w2], sm2.GetMonitorSnapshot("M1").Spaces[1].Windows);
        Assert.Equal([w1], plan.Hide);
        Assert.Equal(w2.Handle, plan.Focus);

        // M2 は w3 と新規 wNew がアクティブスペースに収容
        Assert.Equal(new SpaceStatus(1, 1), sm2.GetStatus("M2"));
        Assert.Contains(w3, sm2.ActiveWindows("M2"));
        Assert.Contains(wNew, sm2.ActiveWindows("M2"));
    }

    [Fact]
    public void Snapshot_And_RestoreState_Rolls_Back_On_Journal_Failure()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var alive = new HashSet<WindowRef> { w1 };
        sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");

        var snap = sm.SnapshotState();
        sm.AddSpace("M1");
        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("M1"));

        sm.RestoreState(snap);
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M1"));
        Assert.Empty(sm.HiddenWindows());
    }

    [Fact]
    public void PendingGrace_Protects_Against_Async_ShowWindow_Race()
    {
        var time = new FakeTimeProvider();
        var sm = new SpaceManager(time);
        var w1 = W(10);
        var alive = new HashSet<WindowRef> { w1 };

        sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");
        sm.AddSpace("M1"); // w1 へ Hide 要求

        // 猶予内（1 秒）にまだ見えていても、アクティブスペースへ戻さず隠蔽待ちとして維持
        time.Advance(TimeSpan.FromSeconds(1));
        var p1 = sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");
        Assert.Empty(p1.Show);
        Assert.Equal([w1], sm.HiddenWindows());

        // 猶予経過後（+2 秒）になお見えていれば、自ら現れたとみなしアクティブスペースへ編入＋表示要求
        time.Advance(TimeSpan.FromSeconds(2));
        var p2 = sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");
        Assert.Equal([w1], p2.Show);
        Assert.Equal([w1], sm.ActiveWindows("M1"));
    }

    [Fact]
    public void Reconnect_Preserves_New_Windows_Created_On_Merged_Spaces_While_Disconnected()
    {
        var sm = new SpaceManager();
        var w1 = W(10);
        var w2 = W(20);
        var wNewOnMerged = W(30);
        var alive = new HashSet<WindowRef> { w1, w2, wNewOnMerged };

        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1");
        // M2 切断 -> M2 のスペースが M1 の index 1 へ統合される
        sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");
        Assert.Equal(new SpaceStatus(1, 2), sm.GetStatus("M1"));

        // M1 で統合された M2 由来スペースへ切替 → 新規ウィンドウ wNewOnMerged が開く → 再び space 0 へ戻る（wNewOnMerged 非表示）
        sm.SwitchTo("M1", 1);
        sm.Reconcile(["M1"], [new(w2, "M1"), new(wNewOnMerged, "M1")], alive.Contains, "M1");
        sm.SwitchTo("M1", 0);
        Assert.Contains(wNewOnMerged, sm.HiddenWindows());

        // M2 再接続 -> 切断中に作られた wNewOnMerged も取りこぼさず M2 へ復元・表示される
        var recon = sm.Reconcile(["M1", "M2"], [new(w1, "M1")], alive.Contains, "M1");
        Assert.Contains(wNewOnMerged, sm.ActiveWindows("M2"));
        Assert.Contains(wNewOnMerged, recon.Show);
    }

    [Fact]
    public void MoveSpaceToMonitor_Moves_Windows_Leaves_Empty_Space_And_Rejects_Empty_Last_Space()
    {
        var sm = new SpaceManager();
        var w1 = W(10);
        var w2 = W(20);
        var alive = new HashSet<WindowRef> { w1, w2 };

        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1");

        // 1 スペースのみでもウィンドウがあれば M1 に空スペースを残して M2 へ移動できる
        var moved = sm.MoveSpaceToMonitor("M1", 0, "M2", toIndex: 0);
        Assert.NotNull(moved);
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M1"));
        Assert.Empty(sm.ActiveWindows("M1"));
        Assert.Equal(new SpaceStatus(1, 2), sm.GetStatus("M2"));
        Assert.Equal([w1], sm.ActiveWindows("M2"));
        Assert.Equal([w2], moved!.Hide);
        Assert.Contains(new WindowRelocation(w1, "M2"), moved.EffectiveRelocate);

        // 移動元が空の 1 スペースのみなら移動不可 (null)
        Assert.Null(sm.MoveSpaceToMonitor("M1", 0, "M2"));

        // 同モニター指定時は並べ替えのみ行い空プランを返す
        var sameMon = sm.MoveSpaceToMonitor("M2", 0, "M2", toIndex: 1);
        Assert.NotNull(sameMon);
        Assert.Empty(sameMon!.Hide);
        Assert.Empty(sameMon.Show);
        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("M2"));
    }

    [Fact]
    public void Reconcile_Respects_MinimizeHiding_Parked_KeepInPlace_RelocateGrace_And_RecentShowEvents()
    {
        var time = new FakeTimeProvider();
        var sm = new SpaceManager(time);
        var w1 = W(10);
        var w2 = W(20);
        var alive = new HashSet<WindowRef> { w1, w2 };

        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1");
        sm.AddSpace("M1");
        time.Advance(TimeSpan.FromSeconds(5));

        // minimizeHiding=true で isMinimized/isParked の非表示窓は元のスペースに残る
        var pMin = sm.Reconcile(["M1", "M2"], [new(w1, "M1", IsMinimized: true), new(w2, "M2")], alive.Contains, "M1", minimizeHiding: true);
        Assert.Empty(pMin.Show);
        Assert.Equal(("M1", 0), sm.LocateWindow(w1.Handle));

        var pParked = sm.Reconcile(["M1", "M2"], [new(w1, "M1", IsParked: true), new(w2, "M2")], alive.Contains, "M1", minimizeHiding: true);
        Assert.Empty(pParked.Show);
        Assert.Equal(("M1", 0), sm.LocateWindow(w1.Handle));

        // keepInPlace 指定時は表示されていても直後の切替のため元のスペースに残る
        var pKeep = sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1", keepInPlace: [w1.Handle], minimizeHiding: true);
        Assert.Empty(pKeep.Show);
        Assert.Equal(("M1", 0), sm.LocateWindow(w1.Handle));

        // スペース切替で Show 発行 -> hide で上書きされず ConsumeRecentShowEvent が 1 件消費できる
        var swBack = sm.SwitchTo("M1", 0);
        Assert.NotNull(swBack);
        Assert.True(sm.HasRecentShowRequest(w1.Handle));
        var swAway = sm.SwitchTo("M1", 1);
        Assert.NotNull(swAway);
        Assert.True(sm.HasRecentHideRequest(w1.Handle));
        Assert.NotNull(sm.HideRequestAt(w1.Handle));
        Assert.True(sm.ConsumeRecentShowEvent(w1.Handle));
        Assert.False(sm.ConsumeRecentShowEvent(w1.Handle));

        // 別モニターへ移動直後は relocate 猶予内なら旧モニターと読まれても引き戻されない
        sm.SwitchTo("M1", 0);
        var mv = sm.MoveWindowToMonitorSpace(w1, "M2", 0);
        Assert.NotNull(mv);
        Assert.Equal(w1.Handle, mv!.Plan.Focus);
        time.Advance(TimeSpan.FromSeconds(1));
        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M2")], alive.Contains, "M1");
        Assert.Equal(("M2", 0), sm.LocateWindow(w1.Handle));
    }
}
