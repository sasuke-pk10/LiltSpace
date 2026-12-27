using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Core.Tutorial;
using LiltSpace.Win32;

namespace LiltSpace.App;

/// <summary>
/// はじめての案内。実際のスペースを動かしながら覚えてもらうため、途中でどうやめても、足した練習用のスペースだけを片付ける。
/// </summary>
public sealed partial class SpacesController
{
    private const string TimerTutorialNext = "ctrl_tutorial_next";
    private const int TutorialDoneMs = 1150;

    private sealed class TutorialRun(string monitorId, bool firstRun)
    {
        public bool FirstRun { get; } = firstRun;

        /// <summary>カードを出しているモニター。練習用のスペースができたら、そのモニターへ移る。</summary>
        public string MonitorId { get; set; } = monitorId;
        public TutorialFlow Flow { get; set; } = new();

        /// <summary>案内とは関係なく使っているスペース。消してはいけない。</summary>
        public HashSet<int> OwnSpaces { get; set; } = [];
        public int PracticeId { get; set; }

        /// <summary>練習用のスペースを足す前に見ていたスペース。モニターごと。</summary>
        public Dictionary<string, int> ActiveBefore { get; } = new(StringComparer.Ordinal);
        public int OriginId { get; set; }

        /// <summary>「できました」と見せている手順。</summary>
        public TutorialStep? Celebrating { get; set; }

        /// <summary>モニター構成が落ち着くまで、スペースの増減を案内の操作とみなさない。</summary>
        public bool Paused { get; set; }
        public TutorialView? Shown { get; set; }
    }

    private TutorialRun? _tutorial;

    /// <summary>起動したときに最初に見せるもの。はじめて使う人には設定画面の代わりに案内を出す。</summary>
    public void OpenInitialWindow(bool firstRun, bool background, bool settingsRequested)
    {
        // インストーラーとスタートメニューのショートカットは、いつも設定画面を求める引数付きで起動する
        if (firstRun && !background) StartTutorial(firstRun: true);
        else if (!background || settingsRequested) OpenSettings();
    }

    public void StartTutorial(bool firstRun = false)
    {
        if (_shuttingDown) return;
        if (_tutorial is { Flow.Step: TutorialStep.Finished }) EndTutorial();
        if (_tutorial is null)
        {
            if (ResolveTargetMonitor() is not { } monitor) return;
            _tutorial = new TutorialRun(monitor.Id, firstRun) { Paused = _displaySettling };
            NoteOwnSpaces(_tutorial);
        }
        ShowTutorialCard(force: true);
        if (_tutorial is not null) return;

        if (firstRun) OpenSettings();
        else _platform.NotifyTray("LiltSpace", "使い方を表示できませんでした", warning: true);
    }

    public void OnTutorialCommand(TutorialCommand command)
    {
        if (_shuttingDown || _tutorial is not { } run) return;
        switch (command)
        {
            case TutorialCommand.Start:
                run.Flow.Begin();
                AdvanceTutorial();
                break;
            case TutorialCommand.Next when !run.Paused:
                if (run.Celebrating is null)
                {
                    PerformNextAction(run);
                    break;
                }
                _timers.Cancel(TimerTutorialNext);
                ShowNextTutorialStep();
                break;
            case TutorialCommand.Skip:
                if (_platform.IsOverviewVisible) CloseOverview(animate: false);
                var leavesPractice = LocateSpace(run.PracticeId)?.Space.IsActive == true;
                EndTutorial();
                var moved = ReturnToOrigin(run, quietly: run.FirstRun);
                if (run.FirstRun) OpenSettings();
                else if (leavesPractice && !moved && ChooseUsableFocus(run.MonitorId) is { } hwnd) _platform.TryActivateWindow(hwnd, restoreMinimized: false);
                break;
            case TutorialCommand.OpenSettings:
                EndTutorial();
                OpenSettings();
                break;
            case TutorialCommand.Close:
                EndTutorial();
                break;
        }
    }

    /// <summary>スペースやウィンドウが動いたあと、案内を進める。操作の途中で割り込まないよう後回しにする。</summary>
    private void QueueTutorialAdvance()
    {
        if (_tutorial is not null) _platform.PostUiAction(AdvanceTutorial);
    }

    private void AdvanceTutorial()
    {
        if (_shuttingDown || _tutorial is not { Paused: false } run) return;
        FindPracticeSpace(run);
        var before = run.Flow.Step;
        // 一覧は閉じたことが見て分かるので、「できました」を挟まない
        if (run.Flow.Observe(ObserveScene(run)) is { } done && done != TutorialStep.Overview)
        {
            run.Celebrating = done;
            _timers.SetOnce(TimerTutorialNext, TutorialDoneMs, ShowNextTutorialStep);
        }
        else if (run.Flow.Step == TutorialStep.Finished && before != TutorialStep.Finished && run.Celebrating is null)
        {
            ReturnToOrigin(run);
        }
        ShowTutorialCard();
    }

    private void ShowNextTutorialStep()
    {
        if (_shuttingDown || _tutorial is not { } run) return;
        run.Celebrating = null;
        if (run.Flow.Step == TutorialStep.Finished) ReturnToOrigin(run);
        ShowTutorialCard();
    }

    private void FindPracticeSpace(TutorialRun run)
    {
        if (run.PracticeId != 0)
        {
            if (LocateSpace(run.PracticeId) is not var (at, _) || _manager.GetStatus(at).Total > 1) return;
            // 元のスペースのほうが消され、練習用だけが残った。最後の 1 つは消せないので、これからはふつうのスペースとして扱う
            run.PracticeId = 0;
            NoteOwnSpaces(run);
            return;
        }
        // 案内が終わってから足したスペースは、利用者のもの
        if (run.Flow.Step == TutorialStep.Finished) return;
        foreach (var monitor in _platform.GetAllMonitors())
        {
            var spaces = _manager.GetMonitorSnapshot(monitor.Id).Spaces;
            // つないだばかりのモニターの最初のスペースは、足したものではない
            var added = spaces.Count > 1 ? spaces.FirstOrDefault(s => !run.OwnSpaces.Contains(s.SpaceId)) : null;
            if (added is null) continue;
            run.PracticeId = added.SpaceId;
            run.MonitorId = monitor.Id;
            run.OriginId = run.ActiveBefore.GetValueOrDefault(monitor.Id);
            return;
        }
        NoteOwnSpaces(run);
    }

    private void NoteOwnSpaces(TutorialRun run)
    {
        run.OwnSpaces = _manager.AllSpaceIds();
        foreach (var monitor in _platform.GetAllMonitors()) run.ActiveBefore[monitor.Id] = _manager.ActiveSpaceId(monitor.Id);
    }

    /// <summary>スペースのある場所。モニターが外れた直後は、もうつながっていないモニターを返すことがある。</summary>
    private (string MonitorId, SpaceSnapshot Space)? LocateSpace(int spaceId)
    {
        if (spaceId == 0) return null;
        foreach (var monitorId in _manager.Monitors)
        {
            if (_manager.GetMonitorSnapshot(monitorId).Spaces.FirstOrDefault(s => s.SpaceId == spaceId) is { } space) return (monitorId, space);
        }
        return null;
    }

    private TutorialScene ObserveScene(TutorialRun run)
    {
        var overview = _platform.IsOverviewVisible;
        if (LocateSpace(run.PracticeId) is not var (monitorId, practice)) return new(false, false, false, false, false, overview);
        var monitor = _manager.GetMonitorSnapshot(monitorId);
        var home = monitor.Spaces.FirstOrDefault(s => s.Index == practice.Index + HomeDirection(practice));
        return new(
            HasPractice: true,
            OnPractice: practice.IsActive,
            BackHome: (monitor.ActiveIndex - practice.Index) * HomeDirection(practice) > 0,
            PracticeHasWindow: practice.Windows.Count > 0,
            CanMoveWindow: home?.Windows.Any(w => !home.IsActive || !IsLeftMinimized(w.Handle)) == true,
            overview);
    }

    /// <summary>練習用のスペースから見て、元のスペースがある向き。足したスペースは右端にできるので、ふつうは左。</summary>
    private static int HomeDirection(SpaceSnapshot practice) => practice.Index > 0 ? -1 : 1;

    /// <summary>いま押してほしい操作。寄り道していたら、先に練習の場所へ戻ってもらう。</summary>
    private HotkeyAction? NextTutorialAction(TutorialRun run)
    {
        static HotkeyAction Switch(int delta) => delta < 0 ? HotkeyAction.SwitchLeft : HotkeyAction.SwitchRight;

        if (run.Celebrating is { } done) return UsualAction(done);
        var step = run.Flow.Step;
        if (step is TutorialStep.AddSpace or TutorialStep.Overview || LocateSpace(run.PracticeId) is not var (monitorId, practice)) return UsualAction(step);

        var home = HomeDirection(practice);
        var toPractice = practice.Index - _manager.GetMonitorSnapshot(monitorId).ActiveIndex;
        var toHome = toPractice + home;
        return step switch
        {
            TutorialStep.GoBack => Switch(home),
            TutorialStep.MoveWindow when toHome != 0 => Switch(toHome),
            TutorialStep.MoveWindow => home < 0 ? HotkeyAction.MoveWindowRight : HotkeyAction.MoveWindowLeft,
            TutorialStep.FollowWindow => Switch(toPractice),
            TutorialStep.RemoveSpace when !practice.IsActive => Switch(toPractice),
            _ => UsualAction(step),
        };
    }

    private static HotkeyAction? UsualAction(TutorialStep step) => step switch
    {
        TutorialStep.AddSpace => HotkeyAction.AddSpace,
        TutorialStep.GoBack => HotkeyAction.SwitchLeft,
        TutorialStep.MoveWindow => HotkeyAction.MoveWindowRight,
        TutorialStep.FollowWindow => HotkeyAction.SwitchRight,
        TutorialStep.Overview => HotkeyAction.ToggleMissionControl,
        TutorialStep.RemoveSpace => HotkeyAction.RemoveSpace,
        _ => null,
    };

    /// <summary>いま押してほしい操作を代わりに行う。前面のウィンドウやマウスの位置に左右されないよう、相手を名指しして動かす。</summary>
    private void PerformNextAction(TutorialRun run)
    {
        if (NextTutorialAction(run) is not { } action) return;
        if (action == HotkeyAction.ToggleMissionControl)
        {
            ToggleOverview();
            return;
        }
        if (_platform.IsOverviewVisible) CloseOverview(animate: false);
        if (action == HotkeyAction.AddSpace)
        {
            AddSpaceOnTargetMonitor(run.MonitorId);
            return;
        }
        if (LocateSpace(run.PracticeId) is not var (monitorId, practice) ||
            _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monitorId) is not { } monitor) return;

        switch (action)
        {
            case HotkeyAction.SwitchLeft:
            case HotkeyAction.SwitchRight:
                SwitchSpace(monitor, action == HotkeyAction.SwitchLeft ? -1 : 1);
                break;
            case HotkeyAction.MoveWindowLeft:
            case HotkeyAction.MoveWindowRight:
                if (ChooseUsableFocus(monitorId) is { } hwnd) MoveWindow(hwnd, action == HotkeyAction.MoveWindowLeft ? -1 : 1);
                break;
            case HotkeyAction.RemoveSpace:
                RemoveSpaceOnTargetMonitor(monitorId, practice.SpaceId);
                break;
        }
    }

    private void ShowTutorialCard(bool force = false)
    {
        if (_tutorial is not { } run) return;
        var monitors = _platform.GetAllMonitors();
        var monitor = monitors.FirstOrDefault(m => m.Id == run.MonitorId) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        if (monitor is null) return;
        run.MonitorId = monitor.Id;

        var view = new TutorialView(
            run.Celebrating ?? run.Flow.Step,
            NextTutorialAction(run),
            run.Celebrating is not null,
            _platform.IsOverviewVisible,
            _settings.Hotkeys,
            _unavailableHotkeys,
            SwitchesAtCursor: monitors.Count > 1 && AppSettings.NormalizeTargetMonitorMode(_settings.TargetMonitorMode) == AppSettings.MonitorModeCursor);
        if (!force && view == run.Shown) return;

        run.Shown = view;
        if (_platform.ShowTutorial(view, monitor)) return;
        _log?.Warn("使い方の案内を表示できませんでした");
        EndTutorial();
    }

    /// <summary>案内を閉じ、練習用のスペースを片付ける。終了処理や画面構成の変更中にも呼ぶので、画面の演出や整合は行わない。</summary>
    private void EndTutorial()
    {
        if (_tutorial is not { } run) return;
        _tutorial = null;
        _timers.Cancel(TimerTutorialNext);
        _platform.HideTutorial();
        RemovePracticeSpace(run);
    }

    private void RemovePracticeSpace(TutorialRun run)
    {
        if (LocateSpace(run.PracticeId) is not var (monitorId, practice)) return;
        if (practice.IsActive) _platform.CancelSpaceTransition();
        var before = _manager.SnapshotState();
        if (_manager.RemoveSpaceAt(monitorId, practice.Index) is not { } plan) return;
        ApplyPlan(plan, before, _platform.GetAllMonitors(), deferPostJournal: false);
        _platform.InvalidateSpaceSnapshot(practice.SpaceId);
    }

    /// <summary>案内を始める前に見ていたスペースへ戻る。</summary>
    /// <param name="quietly">続けて設定画面を前面に出すとき。切り替えの演出も、ウィンドウの前面化もしない。</param>
    /// <returns>スペースを切り替えたか。</returns>
    private bool ReturnToOrigin(TutorialRun run, bool quietly = false)
    {
        if (LocateSpace(run.OriginId) is not var (monitorId, origin) || origin.IsActive) return false;
        var monitors = _platform.GetAllMonitors();
        if (monitors.FirstOrDefault(m => m.Id == monitorId) is not { } monitor) return false;
        if (quietly)
        {
            var before = _manager.SnapshotState();
            return _manager.SwitchTo(monitorId, origin.Index) is { } plan && ApplyPlan(plan, before, monitors, deferPostJournal: false);
        }
        SwitchSpace(
            monitor,
            origin.Index - _manager.GetMonitorSnapshot(monitorId).ActiveIndex,
            useSlide: !_platform.IsOverviewVisible);
        return true;
    }

    /// <summary>モニター構成が変わる前に練習用のスペースを片付ける。変更前の配置として記憶されると、あとで復元されてしまう。</summary>
    private void PauseTutorial()
    {
        if (_tutorial is not { Paused: false } run) return;
        run.Paused = true;
        run.Celebrating = null;
        _timers.Cancel(TimerTutorialNext);
        RemovePracticeSpace(run);
    }

    private void ResumeTutorial()
    {
        if (_tutorial is not { Paused: true } run) return;
        run.Paused = false;
        if (run.Flow.Step is not (TutorialStep.Welcome or TutorialStep.Finished))
        {
            run.Flow = new TutorialFlow();
            run.Flow.Begin();
        }
        run.PracticeId = 0;
        run.OriginId = 0;
        NoteOwnSpaces(run);
        ShowTutorialCard(force: true);
    }
}
