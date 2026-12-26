using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.App;

/// <summary>タッチパッドの横スワイプによる切り替え。指を離して行き先が決まるまで、実際のウィンドウには触らない。</summary>
public sealed partial class SpacesController
{
    /// <summary>指で動かしている間のスワイプ。途中でスペースが増減しても行き先を取り違えないよう、番号ではなく ID で覚える。</summary>
    private sealed record Swipe(string MonitorId, int SpaceId, int? LeftId, int? RightId);

    private Swipe? _swipe;

    public void OnTouchpadSwipe(SwipeUpdate update)
    {
        switch (update.Phase)
        {
            case SwipePhase.Begin:
                BeginSwipe(update);
                break;
            case SwipePhase.Move when _swipe is not null:
                _platform.DragSwipe(update.OffsetMm, update.TimeMs);
                break;
            case SwipePhase.End when _swipe is { } swipe:
                _swipe = null;
                EndSwipe(swipe, update);
                break;
            case SwipePhase.Cancel when _swipe is not null:
                _swipe = null;
                _platform.ReturnSwipe();
                break;
        }
    }

    public void SetTouchpadSwipeFingers(int fingers)
    {
        fingers = AppSettings.NormalizeTouchpadSwipeFingers(fingers);
        if (_settings.TouchpadSwipeFingers == fingers) return;
        _settings = _settings with { TouchpadSwipeFingers = fingers };
        var usable = _platform.SetTouchpadSwipe(fingers);
        SaveSwipeSettings(
            fingers == 0 ? "タッチパッドの横スワイプをオフにしました"
            : usable ? $"{fingers}本指の横スワイプをオンにしました。次に「Windows の設定を開く」を押してください"
            : "オンにしましたが、使えるタッチパッドが見つかりません（精密タッチパッドが必要です）",
            isError: fingers != 0 && !usable);
    }

    public void SetTouchpadSwipeTravel(string travel)
    {
        _settings = _settings with { TouchpadSwipeTravel = AppSettings.NormalizeTouchpadSwipeTravel(travel) };
        SaveSwipeSettings("指を動かす量を変更しました", isError: false);
    }

    private void SaveSwipeSettings(string message, bool isError)
    {
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        _platform.UpdateSettingsWindow(
            _settings, _isStartupEnabledQuery?.Invoke() ?? false, saved ? message : "設定の保存に失敗しました", isError || !saved);
    }

    private void BeginSwipe(SwipeUpdate update)
    {
        _swipe = null;
        if (_shuttingDown || _displaySettling) return;
        if (_platform.IsOverviewVisible)
        {
            // 一覧の表示中は指に追従せず、1 回につき 1 つ横へ送る
            if (!_platform.IsOverviewInteracting) SwitchSpaceOnTargetMonitor(-update.Direction);
            return;
        }

        // 直前の切り替えが予約した前面化（TimerPreFocus）は止めない。隠した窓が前面のまま残ると、あとで元のスペースへ引き戻される
        CancelPendingFollow();
        _timers.Cancel(TimerDelayedFocus);
        if (ResolveTargetMonitor() is not { } monitor) return;
        Reconcile(showNotice: false);

        var monitors = _platform.GetAllMonitors();
        var spaces = _manager.GetMonitorSnapshot(monitor.Id).Spaces;
        var active = spaces.FirstOrDefault(s => s.IsActive);
        if (active is null || active.SpaceId == 0) return;
        SwipeFace? FaceAt(int index) => spaces.FirstOrDefault(s => s.Index == index) is { } s ? BuildSwipeFace(s, monitor, monitors) : null;
        var scene = new SwipeScene(monitor, BuildSwipeFace(active, monitor, monitors), FaceAt(active.Index - 1), FaceAt(active.Index + 1));

        if (_platform.BeginSwipe(scene, update.TimeMs, AppSettings.TouchpadSwipeTravelMm(_settings.TouchpadSwipeTravel)))
        {
            _swipe = new Swipe(monitor.Id, active.SpaceId, scene.Left?.SpaceId, scene.Right?.SpaceId);
            return;
        }
        // 追従する表示を出せないときは、ショートカットキーと同じ切り替えで代える
        _log?.Warn("スワイプに追従する表示を出せなかったため、通常の切り替えで代えます");
        _platform.ClaimForegroundRight();
        SwitchSpace(monitor, -update.Direction);
    }

    private SwipeFace BuildSwipeFace(SpaceSnapshot space, MonitorInfo monitor, IReadOnlyList<MonitorInfo> monitors)
    {
        var shown = new List<(long Hwnd, PixelRect Rect)>();
        foreach (var w in space.Windows)
        {
            if (!IsLeftMinimized(w.Handle) && ResolveOverviewWindowRect(w.Handle, monitor, monitors) is { } rect) shown.Add((w.Handle, rect));
        }
        return new SwipeFace(
            space.SpaceId,
            space.Windows.Select(w => w.Handle).ToList(),
            OverviewPreviewPlanner.OrderSpaceWindowRects(shown, space.LastFocusedHandle ?? 0, monitor.WorkArea, maxCount: int.MaxValue));
    }

    private void EndSwipe(Swipe swipe, SwipeUpdate update)
    {
        var slot = _platform.ReleaseSwipe(update.OffsetMm, update.VelocityMmPerSec);
        if (slot == 0) return;

        var switched = false;
        try
        {
            // キーでの切り替えと同じく、指を動かしている間に開いた窓を元のスペースへ入れてから切り替える
            CancelPendingFollow();
            Reconcile(showNotice: false);
            var monitor = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == swipe.MonitorId);
            var spaces = _manager.GetMonitorSnapshot(swipe.MonitorId).Spaces;
            var target = spaces.FirstOrDefault(s => s.SpaceId == (slot < 0 ? swipe.LeftId : swipe.RightId));
            if (monitor is null || target is null || _manager.ActiveSpaceId(swipe.MonitorId) != swipe.SpaceId) return;
            _platform.ClaimForegroundRight();
            switched = SwitchToIndex(monitor, target.Index, useSlide: true, swipeSlot: slot);
        }
        finally
        {
            if (!switched) _platform.ReturnSwipe();
        }
    }
}
