namespace LiltSpace.Core.Spaces;

/// <summary>
/// モニターごとのスペースとウィンドウ所属を管理する（OS 非依存・v1.4.1 準拠）。
/// モニター切断時のスペース統合・再接続時の復元、スペース並べ替え、別モニターへのスペース移動、
/// クロスモニターウィンドウ移動、最小化/退避隠蔽・前面追従の猶予管理、
/// ジャーナル書き込み失敗時のロールバック、再起動時のセッションレイアウト保存・復元に対応する。
/// </summary>
public sealed class SpaceManager(TimeProvider? time = null)
{
    public static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(2);

    private sealed record Request(bool Visible, long At);
    private sealed record RelocateRequest(string MonitorId, long At);

    private sealed class Space
    {
        public int SpaceId { get; init; }
        public List<WindowRef> Windows { get; } = [];
        public long? LastFocused { get; set; }
        public string? OriginMonitorId { get; set; }
    }

    private sealed class MonitorState
    {
        public List<Space> Spaces { get; set; } = [];
        public int Active { get; set; }
        public Space ActiveSpace => Spaces[Active];
    }

    private sealed class DetachedMonitorBackup
    {
        public required int ActiveIndex { get; init; }
        public required int ActiveSpaceId { get; init; }
        public required List<(int SpaceId, long? LastFocused, List<WindowRef> Windows)> Spaces { get; init; }
    }

    public sealed class StateMemento
    {
        internal int NextSpaceId { get; init; }
        internal Dictionary<string, (int Active, List<(int SpaceId, long? LastFocused, string? OriginMon, List<WindowRef> Windows)> Spaces)> Monitors { get; init; } = new(StringComparer.Ordinal);
        internal Dictionary<long, (bool Visible, long At)> Requests { get; init; } = [];
        internal Dictionary<long, (string MonitorId, long At)> RelocateRequests { get; init; } = [];
        internal Dictionary<long, (int Count, long LastAt)> RecentShowEvents { get; init; } = [];
        internal Dictionary<string, (int Active, int ActiveSpaceId, List<(int SpaceId, long? LastFocused, List<WindowRef> Windows)> Spaces)> Detached { get; init; } = new(StringComparer.Ordinal);
        internal (string MonitorId, string Message)? TopologyNotice { get; init; }
        internal Dictionary<string, string> StableIds { get; init; } = new(StringComparer.Ordinal);
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, MonitorState> _monitors = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Request> _requests = [];
    private readonly Dictionary<long, RelocateRequest> _relocateRequests = [];
    private readonly Dictionary<long, (int Count, long LastAt)> _recentShowEvents = [];
    private readonly Dictionary<string, DetachedMonitorBackup> _detachedMonitors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stableIds = new(StringComparer.Ordinal);
    private int _nextSpaceId = 1;
    private (string MonitorId, string Message)? _topologyNotice;

    public long CurrentTimestamp => _time.GetTimestamp();

    public TimeSpan ElapsedSince(long timestamp) => _time.GetElapsedTime(timestamp);

    public TimeSpan ElapsedBetween(long startTimestamp, long endTimestamp) => _time.GetElapsedTime(startTimestamp, endTimestamp);

    private Space NewSpace(
        IEnumerable<WindowRef>? windows = null,
        long? lastFocused = null,
        string? originMonitorId = null,
        int? spaceId = null)
    {
        var id = spaceId.HasValue && spaceId.Value > 0 ? spaceId.Value : _nextSpaceId++;
        if (id >= _nextSpaceId)
        {
            _nextSpaceId = id + 1;
        }
        var sp = new Space
        {
            SpaceId = id,
            LastFocused = lastFocused,
            OriginMonitorId = originMonitorId,
        };
        if (windows is not null)
        {
            sp.Windows.AddRange(windows);
        }
        return sp;
    }

    private MonitorState NewMonitorState()
    {
        var m = new MonitorState();
        m.Spaces.Add(NewSpace());
        return m;
    }

    public IReadOnlyCollection<string> Monitors => _monitors.Keys;

    public (string MonitorId, string Message)? PopTopologyNotice()
    {
        var n = _topologyNotice;
        _topologyNotice = null;
        return n;
    }

    public SpaceStatus GetStatus(string monitorId) =>
        _monitors.TryGetValue(monitorId, out var m)
            ? new SpaceStatus(m.Active + 1, m.Spaces.Count)
            : new SpaceStatus(1, 1);

    public int ActiveSpaceId(string monitorId) =>
        _monitors.TryGetValue(monitorId, out var m) && m.Active >= 0 && m.Active < m.Spaces.Count
            ? m.Spaces[m.Active].SpaceId
            : 0;

    public HashSet<int> AllSpaceIds()
    {
        var ids = new HashSet<int>();
        foreach (var m in _monitors.Values)
        {
            foreach (var sp in m.Spaces)
            {
                ids.Add(sp.SpaceId);
            }
        }
        foreach (var backup in _detachedMonitors.Values)
        {
            foreach (var (sid, _, _) in backup.Spaces)
            {
                if (sid > 0)
                {
                    ids.Add(sid);
                }
            }
        }
        return ids;
    }

    public HashSet<long> TrackedHandles()
    {
        var handles = new HashSet<long>();
        foreach (var m in _monitors.Values)
        {
            foreach (var sp in m.Spaces)
            {
                foreach (var w in sp.Windows)
                {
                    handles.Add(w.Handle);
                }
            }
        }
        foreach (var backup in _detachedMonitors.Values)
        {
            foreach (var (_, _, wins) in backup.Spaces)
            {
                foreach (var w in wins)
                {
                    handles.Add(w.Handle);
                }
            }
        }
        return handles;
    }

    public string? MonitorOfWindow(long handle)
    {
        var loc = LocateWindow(handle);
        return loc?.MonitorId;
    }

    public (string MonitorId, int SpaceIndex)? LocateWindow(long handle)
    {
        foreach (var (monId, m) in _monitors)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                if (m.Spaces[i].Windows.Any(w => w.Handle == handle))
                {
                    return (monId, i);
                }
            }
        }
        return null;
    }

    public bool SetSpaceFocus(string monitorId, int index, long handle)
    {
        if (!_monitors.TryGetValue(monitorId, out var m) || index < 0 || index >= m.Spaces.Count)
        {
            return false;
        }
        var sp = m.Spaces[index];
        if (!sp.Windows.Any(w => w.Handle == handle))
        {
            return false;
        }
        sp.LastFocused = handle;
        return true;
    }

    public void NoteHidden(IEnumerable<WindowRef> windows)
    {
        var dedup = windows.Distinct().ToList();
        if (dedup.Count > 0)
        {
            RecordPlan(new WindowPlan(dedup, []));
        }
    }

    public bool HasRecentHideRequest(long handle) =>
        _requests.TryGetValue(handle, out var req) &&
        !req.Visible &&
        _time.GetElapsedTime(req.At) < PendingGrace;

    public long? HideRequestAt(long handle) =>
        HasRecentHideRequest(handle) && _requests.TryGetValue(handle, out var req)
            ? req.At
            : null;

    public bool HasRecentShowRequest(long handle) =>
        _requests.TryGetValue(handle, out var req) &&
        req.Visible &&
        _time.GetElapsedTime(req.At) < PendingGrace;

    /// <summary>
    /// 自アプリが表示要求を出したウィンドウに対する未消化の復元通知（EVENT_SYSTEM_MINIMIZEEND）を 1 件消費する。
    /// hide 要求で上書きされないため、3→2→1 連続切替後に通過スペースから遅延到着する自己通知を正確に弾ける。
    /// </summary>
    public bool ConsumeRecentShowEvent(long handle)
    {
        if (!_recentShowEvents.TryGetValue(handle, out var entry))
        {
            return false;
        }
        if (entry.Count <= 0 || _time.GetElapsedTime(entry.LastAt) >= PendingGrace)
        {
            _recentShowEvents.Remove(handle);
            return false;
        }
        if (entry.Count <= 1)
        {
            _recentShowEvents.Remove(handle);
        }
        else
        {
            _recentShowEvents[handle] = (entry.Count - 1, entry.LastAt);
        }
        return true;
    }

    public IReadOnlyList<WindowRef> HiddenWindows() =>
        _monitors.Values
            .SelectMany(m => m.Spaces.Where((_, i) => i != m.Active).SelectMany(s => s.Windows))
            .ToList();

    public IReadOnlyList<WindowRef> ActiveWindows(string monitorId) =>
        _monitors.TryGetValue(monitorId, out var m) ? m.ActiveSpace.Windows.ToList() : [];

    public MonitorSpacesSnapshot GetMonitorSnapshot(string monitorId)
    {
        if (!_monitors.TryGetValue(monitorId, out var m))
        {
            return new MonitorSpacesSnapshot(monitorId, 0, [new SpaceSnapshot(0, 1, true, [], null, 0)]);
        }
        var list = new List<SpaceSnapshot>(m.Spaces.Count);
        for (var i = 0; i < m.Spaces.Count; i++)
        {
            var sp = m.Spaces[i];
            list.Add(new SpaceSnapshot(i, i + 1, i == m.Active, sp.Windows.ToList(), sp.LastFocused, sp.SpaceId));
        }
        return new MonitorSpacesSnapshot(monitorId, m.Active, list);
    }

    public StateMemento SnapshotState() => new()
    {
        NextSpaceId = _nextSpaceId,
        Monitors = _monitors.ToDictionary(
            kv => kv.Key,
            kv => (kv.Value.Active, kv.Value.Spaces.Select(sp => (sp.SpaceId, sp.LastFocused, sp.OriginMonitorId, sp.Windows.ToList())).ToList()),
            StringComparer.Ordinal),
        Requests = _requests.ToDictionary(kv => kv.Key, kv => (kv.Value.Visible, kv.Value.At)),
        RelocateRequests = _relocateRequests.ToDictionary(kv => kv.Key, kv => (kv.Value.MonitorId, kv.Value.At)),
        RecentShowEvents = _recentShowEvents.ToDictionary(kv => kv.Key, kv => kv.Value),
        Detached = _detachedMonitors.ToDictionary(
            kv => kv.Key,
            kv => (kv.Value.ActiveIndex, kv.Value.ActiveSpaceId, kv.Value.Spaces.Select(s => (s.SpaceId, s.LastFocused, s.Windows.ToList())).ToList()),
            StringComparer.Ordinal),
        TopologyNotice = _topologyNotice,
        StableIds = new Dictionary<string, string>(_stableIds, StringComparer.Ordinal),
    };

    public void RestoreState(StateMemento snap)
    {
        _nextSpaceId = snap.NextSpaceId;
        _monitors.Clear();
        foreach (var (monId, data) in snap.Monitors)
        {
            var m = new MonitorState { Active = data.Active };
            foreach (var (spId, lf, oMon, wins) in data.Spaces)
            {
                var sp = new Space
                {
                    SpaceId = spId,
                    LastFocused = lf,
                    OriginMonitorId = oMon,
                };
                sp.Windows.AddRange(wins);
                m.Spaces.Add(sp);
            }
            _monitors[monId] = m;
        }
        _requests.Clear();
        foreach (var (h, req) in snap.Requests)
        {
            _requests[h] = new Request(req.Visible, req.At);
        }
        _relocateRequests.Clear();
        foreach (var (h, req) in snap.RelocateRequests)
        {
            _relocateRequests[h] = new RelocateRequest(req.MonitorId, req.At);
        }
        _recentShowEvents.Clear();
        foreach (var (h, ev) in snap.RecentShowEvents)
        {
            _recentShowEvents[h] = ev;
        }
        _detachedMonitors.Clear();
        foreach (var (monId, d) in snap.Detached)
        {
            _detachedMonitors[monId] = new DetachedMonitorBackup
            {
                ActiveIndex = d.Active,
                ActiveSpaceId = d.ActiveSpaceId,
                Spaces = d.Spaces.Select(s => (s.SpaceId, s.LastFocused, s.Windows.ToList())).ToList(),
            };
        }
        _topologyNotice = snap.TopologyNotice;
        _stableIds.Clear();
        foreach (var (id, stable) in snap.StableIds)
        {
            _stableIds[id] = stable;
        }
    }

    public WindowPlan Reconcile(
        IReadOnlyCollection<string> monitorIds,
        IReadOnlyList<VisibleWindow> visible,
        Func<WindowRef, bool> isAlive,
        string? primaryMonitorId = null,
        IEnumerable<long>? keepInPlace = null,
        bool minimizeHiding = false,
        IReadOnlyDictionary<string, string>? stableIds = null)
    {
        var keepHandles = keepInPlace is null ? new HashSet<long>() : new HashSet<long>(keepInPlace);
        var currentMonitors = monitorIds.Distinct(StringComparer.Ordinal).ToList();
        if (stableIds is not null)
        {
            RemapRenumberedMonitors(currentMonitors, stableIds);
        }
        var currentMonitorSet = new HashSet<string>(currentMonitors, StringComparer.Ordinal);
        var hide = new List<WindowRef>();
        var show = new List<WindowRef>();
        var relocate = new List<WindowRelocation>();
        var relocateHandles = new HashSet<long>();
        var protectedHideHandles = new HashSet<long>();
        var protectedShowHandles = new HashSet<long>();
        var noMinimizeEndShowHandles = new HashSet<long>();
        var topologyAffected = new HashSet<long>();
        _topologyNotice = null;

        // トポロジ変更前の各ウィンドウ可視状態を記録し、変更後の最終状態と一括比較する
        var preVisibility = new Dictionary<long, bool>();
        foreach (var m in _monitors.Values)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                var isVis = i == m.Active;
                foreach (var w in m.Spaces[i].Windows)
                {
                    preVisibility[w.Handle] = isVis;
                }
            }
        }

        var goneIds = _monitors.Keys.Where(k => !currentMonitorSet.Contains(k)).ToList();
        var newIds = currentMonitors.Where(id => !_monitors.ContainsKey(id)).ToList();

        foreach (var id in newIds)
        {
            _monitors[id] = NewMonitorState();
        }

        // 1. 再接続されたモニターがあれば、他モニターへ退避していたスペースを復元する
        foreach (var id in newIds)
        {
            if (!_detachedMonitors.Remove(id, out var detached))
            {
                continue;
            }
            var restoredCount = RestoreReconnectedMonitor(
                id,
                detached,
                isAlive,
                relocate,
                relocateHandles,
                topologyAffected);
            if (restoredCount > 0)
            {
                _topologyNotice = (id, $"モニター再接続: {restoredCount} スペースを復元");
            }
        }

        // 2. 消えたモニターのスペースを残存モニターへ統合する（全モニター消失時は安全策として全復元）
        foreach (var gid in goneIds)
        {
            var gone = _monitors[gid];
            _monitors.Remove(gid);

            if (currentMonitors.Count == 0)
            {
                for (var i = 0; i < gone.Spaces.Count; i++)
                {
                    if (i != gone.Active)
                    {
                        show.AddRange(gone.Spaces[i].Windows);
                    }
                }
                continue;
            }

            if (gone.Spaces.Count == 1 && gone.Spaces[0].Windows.Count == 0)
            {
                continue;
            }

            var targetId = primaryMonitorId is not null && currentMonitorSet.Contains(primaryMonitorId)
                ? primaryMonitorId
                : currentMonitors[0];
            var targetState = _monitors[targetId];

            var ownIndices = new List<int>();
            for (var i = 0; i < gone.Spaces.Count; i++)
            {
                var origin = gone.Spaces[i].OriginMonitorId;
                if (origin is null || string.Equals(origin, gid, StringComparison.Ordinal))
                {
                    ownIndices.Add(i);
                }
            }
            if (ownIndices.Count > 0)
            {
                var ownActive = ownIndices.IndexOf(gone.Active);
                if (ownActive < 0) ownActive = 0;
                var ownActiveSid = gone.Spaces[ownIndices[ownActive]].SpaceId;
                _detachedMonitors[gid] = new DetachedMonitorBackup
                {
                    ActiveIndex = ownActive,
                    ActiveSpaceId = ownActiveSid,
                    Spaces = ownIndices
                        .Select(i => (gone.Spaces[i].SpaceId, gone.Spaces[i].LastFocused, gone.Spaces[i].Windows.ToList()))
                        .ToList(),
                };
            }

            var mergedCount = gone.Spaces.Count;
            foreach (var sp in gone.Spaces)
            {
                sp.OriginMonitorId ??= gid;
                targetState.Spaces.Add(sp);
                foreach (var w in sp.Windows)
                {
                    topologyAffected.Add(w.Handle);
                }
            }
            _topologyNotice ??= (targetId, $"モニター切断: {mergedCount} スペースを統合");
        }

        // 3. 再接続・切断の最終状態と変更前の可視状態を一括比較し、重複のない hide / show を算出する
        if (topologyAffected.Count > 0)
        {
            foreach (var m in _monitors.Values)
            {
                for (var i = 0; i < m.Spaces.Count; i++)
                {
                    var nowVis = i == m.Active;
                    foreach (var w in m.Spaces[i].Windows)
                    {
                        if (!topologyAffected.Contains(w.Handle) || !isAlive(w))
                        {
                            continue;
                        }
                        var wasVis = preVisibility.GetValueOrDefault(w.Handle, false);
                        if (wasVis && !nowVis)
                        {
                            hide.Add(w);
                            protectedHideHandles.Add(w.Handle);
                        }
                        else if (!wasVis && nowVis)
                        {
                            show.Add(w);
                            protectedShowHandles.Add(w.Handle);
                        }
                        else if (nowVis && relocateHandles.Contains(w.Handle))
                        {
                            protectedShowHandles.Add(w.Handle);
                        }
                        else if (!nowVis && relocateHandles.Contains(w.Handle))
                        {
                            protectedHideHandles.Add(w.Handle);
                        }
                    }
                }
            }
        }

        // 4. 表示中・隠蔽中ウィンドウの突き合わせ
        var visibleByHandle = new Dictionary<long, VisibleWindow>();
        foreach (var v in visible)
        {
            if (_monitors.ContainsKey(v.MonitorId))
            {
                visibleByHandle[v.Window.Handle] = v;
            }
        }

        foreach (var (monitorId, m) in _monitors)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                var isActive = i == m.Active;
                var sp = m.Spaces[i];
                var kept = new List<WindowRef>(sp.Windows.Count);

                foreach (var w in sp.Windows)
                {
                    _requests.TryGetValue(w.Handle, out var request);
                    var inGrace = request is not null && _time.GetElapsedTime(request.At) < PendingGrace;
                    _relocateRequests.TryGetValue(w.Handle, out var relocReq);
                    var inRelocGrace = relocReq is not null
                        && string.Equals(relocReq.MonitorId, monitorId, StringComparison.Ordinal)
                        && _time.GetElapsedTime(relocReq.At) < PendingGrace;

                    if (visibleByHandle.TryGetValue(w.Handle, out var vis))
                    {
                        if (vis.Window != w)
                        {
                            _requests.Remove(w.Handle);
                            _relocateRequests.Remove(w.Handle);
                            _recentShowEvents.Remove(w.Handle);
                            continue;
                        }
                        if (isActive)
                        {
                            if (!string.Equals(vis.MonitorId, monitorId, StringComparison.Ordinal))
                            {
                                if (protectedShowHandles.Contains(w.Handle) || inRelocGrace)
                                {
                                    kept.Add(w);
                                    continue;
                                }
                                continue;
                            }
                            if (relocReq is not null && string.Equals(relocReq.MonitorId, monitorId, StringComparison.Ordinal))
                            {
                                _relocateRequests.Remove(w.Handle);
                            }
                            kept.Add(w);
                            continue;
                        }

                        if (protectedHideHandles.Contains(w.Handle))
                        {
                            kept.Add(w);
                            continue;
                        }
                        if (minimizeHiding && (vis.IsMinimized || vis.IsParked))
                        {
                            kept.Add(w);
                            continue;
                        }
                        if (request is { Visible: false } && inGrace)
                        {
                            kept.Add(w);
                            continue;
                        }
                        if (keepHandles.Contains(w.Handle) && string.Equals(vis.MonitorId, monitorId, StringComparison.Ordinal))
                        {
                            kept.Add(w);
                            continue;
                        }
                        if (request is { Visible: false })
                        {
                            show.Add(w);
                            if (!vis.IsMinimized)
                            {
                                noMinimizeEndShowHandles.Add(w.Handle);
                            }
                        }
                        continue;
                    }

                    if (!isAlive(w))
                    {
                        _requests.Remove(w.Handle);
                        _relocateRequests.Remove(w.Handle);
                        _recentShowEvents.Remove(w.Handle);
                        continue;
                    }
                    if (!isActive)
                    {
                        kept.Add(w);
                        continue;
                    }
                    if (protectedShowHandles.Contains(w.Handle))
                    {
                        kept.Add(w);
                        continue;
                    }
                    if (request is { Visible: false })
                    {
                        show.Add(w);
                        kept.Add(w);
                        continue;
                    }
                    if (request is { Visible: true } && inGrace)
                    {
                        kept.Add(w);
                        continue;
                    }
                }

                sp.Windows.Clear();
                sp.Windows.AddRange(kept);

                if (sp.LastFocused is long lf && !sp.Windows.Any(w => w.Handle == lf))
                {
                    sp.LastFocused = null;
                }
            }
        }

        var tracked = new HashSet<long>();
        foreach (var m in _monitors.Values)
        {
            foreach (var sp in m.Spaces)
            {
                foreach (var w in sp.Windows)
                {
                    tracked.Add(w.Handle);
                }
            }
        }

        foreach (var vis in visibleByHandle.Values)
        {
            if (tracked.Add(vis.Window.Handle))
            {
                _monitors[vis.MonitorId].ActiveSpace.Windows.Add(vis.Window);
            }
        }

        foreach (var h in _requests.Keys.Where(h => !tracked.Contains(h)).ToList())
        {
            _requests.Remove(h);
        }
        foreach (var h in _relocateRequests.Keys.Where(h => !tracked.Contains(h)).ToList())
        {
            _relocateRequests.Remove(h);
        }
        foreach (var h in _recentShowEvents.Keys.Where(h => !tracked.Contains(h)).ToList())
        {
            _recentShowEvents.Remove(h);
        }

        PruneStableIds();

        var dedupShow = show.Distinct().ToList();
        var showSet = dedupShow.Select(w => w.Handle).ToHashSet();
        var dedupHide = hide.Where(w => !showSet.Contains(w.Handle)).Distinct().ToList();
        var dedupRelocate = relocate.Distinct().ToList();
        return RecordPlan(
            new WindowPlan(dedupHide, dedupShow, null, dedupRelocate),
            skipShowEventHandles: noMinimizeEndShowHandles);
    }

    /// <summary>
    /// モニター番号（\\.\DISPLAYn）が振り直されても、同じ物理モニターなら統合せずに状態を付け替える。
    /// 同じ番号を別の物理モニターが使い始めた場合は、旧モニターを別名に退避して切断として扱わせる。
    /// </summary>
    private void RemapRenumberedMonitors(IReadOnlyList<string> currentIds, IReadOnlyDictionary<string, string> stableIds)
    {
        foreach (var id in currentIds)
        {
            if (_stableIds.TryGetValue(id, out var known) &&
                stableIds.TryGetValue(id, out var now) &&
                !string.Equals(known, now, StringComparison.OrdinalIgnoreCase) &&
                (_monitors.ContainsKey(id) || _detachedMonitors.ContainsKey(id)))
            {
                RenameMonitor(id, $"{id}#{known}", known);
            }
        }

        var currentSet = new HashSet<string>(currentIds, StringComparer.Ordinal);
        foreach (var (oldId, stable) in _stableIds.ToList())
        {
            if (currentSet.Contains(oldId)) continue;
            var newId = currentIds.FirstOrDefault(id =>
                !_monitors.ContainsKey(id) &&
                !_detachedMonitors.ContainsKey(id) &&
                stableIds.TryGetValue(id, out var s) &&
                string.Equals(s, stable, StringComparison.OrdinalIgnoreCase));
            if (newId is not null)
            {
                RenameMonitor(oldId, newId, stable);
            }
        }

        foreach (var id in currentIds)
        {
            if (stableIds.TryGetValue(id, out var s) && !string.IsNullOrEmpty(s))
            {
                _stableIds[id] = s;
            }
        }
    }

    private void RenameMonitor(string oldId, string newId, string stableId)
    {
        if (_monitors.Remove(oldId, out var state)) _monitors[newId] = state;
        if (_detachedMonitors.Remove(oldId, out var detached)) _detachedMonitors[newId] = detached;
        foreach (var m in _monitors.Values)
        {
            foreach (var sp in m.Spaces)
            {
                if (string.Equals(sp.OriginMonitorId, oldId, StringComparison.Ordinal)) sp.OriginMonitorId = newId;
            }
        }
        foreach (var (h, req) in _relocateRequests.ToList())
        {
            if (string.Equals(req.MonitorId, oldId, StringComparison.Ordinal)) _relocateRequests[h] = req with { MonitorId = newId };
        }
        _stableIds.Remove(oldId);
        _stableIds[newId] = stableId;
    }

    private void PruneStableIds()
    {
        var referenced = new HashSet<string>(_monitors.Keys, StringComparer.Ordinal);
        referenced.UnionWith(_detachedMonitors.Keys);
        foreach (var m in _monitors.Values)
        {
            foreach (var sp in m.Spaces)
            {
                if (sp.OriginMonitorId is not null) referenced.Add(sp.OriginMonitorId);
            }
        }
        foreach (var id in _stableIds.Keys.Where(id => !referenced.Contains(id)).ToList())
        {
            _stableIds.Remove(id);
        }
    }

    /// <summary>
    /// 記憶したモニター構成を現在の状態へ当てはめる（macOS の Spaces に倣った誘導配置）。
    /// 記憶にある窓は記憶どおりのモニター・スペースへ戻し、記憶にない窓は同じスペースにいた仲間と一緒に移す。
    /// 仲間が 1 つも記憶にないスペースはそのまま 1 つのスペースとして末尾に残し、アクティブスペースへは寄せ集めない。
    /// 空になったスペースは消し、アクティブは記憶の位置に合わせる。
    /// </summary>
    public WindowPlan ApplyTopologyLayout(
        IReadOnlyList<RememberedMonitorLayout> layout,
        IReadOnlyList<VisibleWindow> visible,
        Func<WindowRef, bool> isAlive,
        TopologyApplyMode mode)
    {
        var preVisible = new Dictionary<long, bool>();
        var currentMonitorOf = new Dictionary<long, string>();
        var tracked = new Dictionary<long, WindowRef>();
        foreach (var (monId, m) in _monitors)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                foreach (var w in m.Spaces[i].Windows)
                {
                    preVisible[w.Handle] = i == m.Active;
                    currentMonitorOf[w.Handle] = monId;
                    tracked[w.Handle] = w;
                }
            }
        }
        foreach (var v in visible)
        {
            if (tracked.TryGetValue(v.Window.Handle, out var known) && known == v.Window && _monitors.ContainsKey(v.MonitorId))
            {
                currentMonitorOf[v.Window.Handle] = v.MonitorId;
            }
        }

        var applicable = layout
            .Where(l => _monitors.ContainsKey(l.MonitorId) && l.Spaces.Count > 0)
            .GroupBy(l => l.MonitorId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        var layoutByMonitor = applicable.ToDictionary(l => l.MonitorId, StringComparer.Ordinal);
        var destination = new Dictionary<long, (string MonitorId, int SpaceIndex)>();
        var remembered = new Dictionary<string, List<Space>>(StringComparer.Ordinal);
        var rememberedHandles = new HashSet<long>();
        foreach (var l in applicable)
        {
            var list = new List<Space>(l.Spaces.Count);
            for (var si = 0; si < l.Spaces.Count; si++)
            {
                var sp = NewSpace();
                foreach (var w in l.Spaces[si].Windows)
                {
                    if (!tracked.TryGetValue(w.Handle, out var cur) || cur != w || destination.ContainsKey(w.Handle) || !isAlive(w))
                    {
                        continue;
                    }
                    sp.Windows.Add(w);
                    destination[w.Handle] = (l.MonitorId, si);
                    rememberedHandles.Add(w.Handle);
                }
                if (l.Spaces[si].LastFocused is long lf && sp.Windows.Any(w => w.Handle == lf))
                {
                    sp.LastFocused = lf;
                }
                list.Add(sp);
            }
            remembered[l.MonitorId] = list;
        }

        var appended = new Dictionary<string, List<Space>>(StringComparer.Ordinal);
        foreach (var (monId, m) in _monitors)
        {
            foreach (var sp in m.Spaces)
            {
                var followers = sp.Windows.Where(w => !rememberedHandles.Contains(w.Handle) && isAlive(w)).ToList();
                if (followers.Count == 0) continue;
                if (mode == TopologyApplyMode.Startup)
                {
                    if (!layoutByMonitor.TryGetValue(monId, out var own)) continue;
                    var activeIndex = Math.Clamp(own.ActiveIndex, 0, own.Spaces.Count - 1);
                    remembered[monId][activeIndex].Windows.AddRange(followers);
                    foreach (var w in followers) destination[w.Handle] = (monId, activeIndex);
                    continue;
                }
                var mates = sp.Windows.Where(w => rememberedHandles.Contains(w.Handle)).ToList();
                if (mates.Count == 0)
                {
                    if (!layoutByMonitor.ContainsKey(monId)) continue;
                    var focused = sp.LastFocused is long lf && followers.Any(w => w.Handle == lf) ? sp.LastFocused : null;
                    if (!appended.TryGetValue(monId, out var extra)) appended[monId] = extra = [];
                    extra.Add(NewSpace(followers, focused, spaceId: sp.SpaceId));
                    foreach (var w in followers) destination[w.Handle] = (monId, -1);
                    continue;
                }
                var target = ChooseMateDestination(sp, mates, destination, layoutByMonitor);
                var dst = remembered[target.MonitorId][target.SpaceIndex];
                foreach (var w in followers)
                {
                    dst.Windows.Add(w);
                    destination[w.Handle] = target;
                }
            }
        }

        foreach (var (monId, m) in _monitors.ToList())
        {
            var spaces = new List<Space>();
            int? active = null;
            if (layoutByMonitor.TryGetValue(monId, out var l))
            {
                var list = remembered[monId];
                for (var si = 0; si < list.Count; si++)
                {
                    var becameEmpty = list[si].Windows.Count == 0 && l.Spaces[si].Windows.Count > 0;
                    if (becameEmpty) continue;
                    if (si == l.ActiveIndex) active = spaces.Count;
                    spaces.Add(list[si]);
                }
                if (appended.TryGetValue(monId, out var extra)) spaces.AddRange(extra);
                active ??= Math.Clamp(l.ActiveIndex, 0, Math.Max(0, spaces.Count - 1));
            }
            else
            {
                var oldActiveSpace = m.Spaces[Math.Clamp(m.Active, 0, m.Spaces.Count - 1)];
                foreach (var sp in m.Spaces)
                {
                    var hadWindows = sp.Windows.Count > 0;
                    sp.Windows.RemoveAll(w => destination.ContainsKey(w.Handle));
                    if (hadWindows && sp.Windows.Count == 0) continue;
                    if (sp.LastFocused is long lf && !sp.Windows.Any(w => w.Handle == lf)) sp.LastFocused = null;
                    if (ReferenceEquals(sp, oldActiveSpace)) active = spaces.Count;
                    spaces.Add(sp);
                }
                active ??= Math.Clamp(m.Active, 0, Math.Max(0, spaces.Count - 1));
            }
            if (spaces.Count == 0)
            {
                spaces.Add(NewSpace());
                active = 0;
            }
            foreach (var sp in spaces) sp.OriginMonitorId = null;
            m.Spaces = spaces;
            m.Active = Math.Clamp(active ?? 0, 0, spaces.Count - 1);
        }
        _detachedMonitors.Clear();
        _topologyNotice = null;

        var hide = new List<WindowRef>();
        var show = new List<WindowRef>();
        var relocate = new List<WindowRelocation>();
        foreach (var (monId, m) in _monitors)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                var nowVisible = i == m.Active;
                foreach (var w in m.Spaces[i].Windows)
                {
                    if (!isAlive(w)) continue;
                    var wasVisible = preVisible.GetValueOrDefault(w.Handle, false);
                    if (wasVisible && !nowVisible) hide.Add(w);
                    else if (!wasVisible && nowVisible) show.Add(w);

                    var moves = !string.Equals(currentMonitorOf.GetValueOrDefault(w.Handle), monId, StringComparison.Ordinal);
                    if (moves || (mode == TopologyApplyMode.DisplayChange && rememberedHandles.Contains(w.Handle)))
                    {
                        relocate.Add(new WindowRelocation(w, monId));
                    }
                }
            }
        }

        long? focus = null;
        foreach (var l in applicable)
        {
            focus = ChooseFocus(_monitors[l.MonitorId].ActiveSpace);
            if (focus is not null) break;
        }
        return RecordPlan(new WindowPlan(hide, show, focus, relocate));
    }

    private static (string MonitorId, int SpaceIndex) ChooseMateDestination(
        Space space,
        IReadOnlyList<WindowRef> mates,
        IReadOnlyDictionary<long, (string MonitorId, int SpaceIndex)> destination,
        IReadOnlyDictionary<string, RememberedMonitorLayout> layoutByMonitor)
    {
        if (space.LastFocused is long lf && destination.TryGetValue(lf, out var focused) && focused.SpaceIndex >= 0)
        {
            return focused;
        }
        var groups = mates
            .Select(w => destination[w.Handle])
            .GroupBy(d => d)
            .Select(g => (Target: g.Key, Count: g.Count()))
            .ToList();
        var best = groups.Max(g => g.Count);
        var candidates = groups.Where(g => g.Count == best).Select(g => g.Target).ToList();
        foreach (var c in candidates)
        {
            if (layoutByMonitor.TryGetValue(c.MonitorId, out var l) && l.ActiveIndex == c.SpaceIndex) return c;
        }
        return candidates[0];
    }


    private int RestoreReconnectedMonitor(
        string monitorId,
        DetachedMonitorBackup detached,
        Func<WindowRef, bool> isAlive,
        List<WindowRelocation> relocate,
        HashSet<long> relocateHandles,
        HashSet<long> topologyAffected)
    {
        var extracted = new List<Space>();

        foreach (var (otherId, otherState) in _monitors)
        {
            if (string.Equals(otherId, monitorId, StringComparison.Ordinal))
            {
                continue;
            }
            var remaining = new List<Space>();
            var oldActive = otherState.Active;
            int? newActive = null;
            var activeWasExtracted = false;

            for (var idx = 0; idx < otherState.Spaces.Count; idx++)
            {
                var sp = otherState.Spaces[idx];
                if (string.Equals(sp.OriginMonitorId, monitorId, StringComparison.Ordinal))
                {
                    if (idx == oldActive)
                    {
                        activeWasExtracted = true;
                    }
                    sp.OriginMonitorId = null;
                    extracted.Add(sp);
                }
                else
                {
                    if (idx == oldActive)
                    {
                        newActive = remaining.Count;
                    }
                    remaining.Add(sp);
                }
            }

            if (remaining.Count == 0)
            {
                remaining.Add(NewSpace());
                newActive = 0;
            }
            else if (!newActive.HasValue)
            {
                var ownIdx = remaining.FindIndex(sp => sp.OriginMonitorId is null);
                newActive = ownIdx >= 0 ? ownIdx : Math.Min(oldActive, remaining.Count - 1);
            }

            otherState.Spaces = remaining;
            otherState.Active = newActive.Value;
            if (activeWasExtracted)
            {
                foreach (var sp in otherState.Spaces)
                {
                    foreach (var w in sp.Windows)
                    {
                        topologyAffected.Add(w.Handle);
                    }
                }
            }
        }

        if (extracted.Count == 0)
        {
            var aliveDetached = new HashSet<WindowRef>();
            var detachedRefs = detached.Spaces.SelectMany(s => s.Windows).ToHashSet();
            foreach (var (otherId, otherState) in _monitors)
            {
                if (string.Equals(otherId, monitorId, StringComparison.Ordinal))
                {
                    continue;
                }
                foreach (var sp in otherState.Spaces)
                {
                    var keptOther = new List<WindowRef>(sp.Windows.Count);
                    foreach (var w in sp.Windows)
                    {
                        if (detachedRefs.Contains(w) && isAlive(w))
                        {
                            aliveDetached.Add(w);
                            if (sp.LastFocused == w.Handle)
                            {
                                sp.LastFocused = null;
                            }
                        }
                        else
                        {
                            keptOther.Add(w);
                        }
                    }
                    sp.Windows.Clear();
                    sp.Windows.AddRange(keptOther);
                }
            }
            if (aliveDetached.Count == 0)
            {
                return 0;
            }
            foreach (var (sid, lf, wins) in detached.Spaces)
            {
                extracted.Add(NewSpace(wins.Where(aliveDetached.Contains), lf, spaceId: sid));
            }
        }

        var restoredState = _monitors[monitorId];
        restoredState.Spaces = extracted;
        var matchedActive = detached.ActiveSpaceId > 0
            ? extracted.FindIndex(sp => sp.SpaceId == detached.ActiveSpaceId)
            : -1;
        restoredState.Active = matchedActive >= 0
            ? matchedActive
            : Math.Clamp(detached.ActiveIndex, 0, restoredState.Spaces.Count - 1);

        foreach (var sp in restoredState.Spaces)
        {
            foreach (var w in sp.Windows)
            {
                if (!isAlive(w))
                {
                    continue;
                }
                relocate.Add(new WindowRelocation(w, monitorId));
                relocateHandles.Add(w.Handle);
                topologyAffected.Add(w.Handle);
            }
        }
        return restoredState.Spaces.Count;
    }

    public void NoteFocus(string monitorId, long foregroundHandle)
    {
        if (foregroundHandle <= 0 || !_monitors.TryGetValue(monitorId, out var m))
        {
            return;
        }
        if (m.ActiveSpace.Windows.Any(w => w.Handle == foregroundHandle))
        {
            m.ActiveSpace.LastFocused = foregroundHandle;
        }
    }

    public WindowPlan? Switch(string monitorId, int delta)
    {
        if (delta == 0 || !_monitors.TryGetValue(monitorId, out var m))
        {
            return null;
        }
        return SwitchTo(monitorId, m.Active + delta);
    }

    public WindowPlan? SwitchTo(string monitorId, int targetIndex)
    {
        if (!_monitors.TryGetValue(monitorId, out var m))
        {
            return null;
        }
        if (targetIndex < 0 || targetIndex >= m.Spaces.Count || targetIndex == m.Active)
        {
            return null;
        }
        var hide = m.ActiveSpace.Windows.ToList();
        m.Active = targetIndex;
        var show = m.ActiveSpace.Windows.ToList();
        var focus = ChooseFocus(m.ActiveSpace);
        return RecordPlan(new WindowPlan(hide, show, focus));
    }

    public WindowPlan? AddSpace(string monitorId)
    {
        if (!_monitors.TryGetValue(monitorId, out var m))
        {
            m = NewMonitorState();
            _monitors[monitorId] = m;
        }
        var hide = m.ActiveSpace.Windows.ToList();
        m.Spaces.Add(NewSpace());
        m.Active = m.Spaces.Count - 1;
        return RecordPlan(new WindowPlan(hide, []));
    }

    public WindowPlan? RemoveSpace(string monitorId)
    {
        if (!_monitors.TryGetValue(monitorId, out var m))
        {
            return null;
        }
        return RemoveSpaceAt(monitorId, m.Active);
    }

    public WindowPlan? RemoveSpaceAt(string monitorId, int index)
    {
        if (!_monitors.TryGetValue(monitorId, out var m) || m.Spaces.Count <= 1)
        {
            return null;
        }
        if (index < 0 || index >= m.Spaces.Count)
        {
            return null;
        }
        var removed = m.Spaces[index];
        var mergeIdx = index > 0 ? index - 1 : 1;
        var target = m.Spaces[mergeIdx];
        var removingActive = index == m.Active;
        var mergingIntoActive = mergeIdx == m.Active;

        List<WindowRef> show;
        if (removingActive)
        {
            show = target.Windows.ToList();
        }
        else if (mergingIntoActive)
        {
            show = removed.Windows.ToList();
        }
        else
        {
            show = [];
        }

        target.Windows.AddRange(removed.Windows);
        if (removingActive && removed.LastFocused.HasValue && removed.Windows.Any(w => w.Handle == removed.LastFocused.Value))
        {
            target.LastFocused = removed.LastFocused;
        }

        m.Spaces.RemoveAt(index);

        long? focus;
        if (removingActive)
        {
            m.Active = index > 0 ? index - 1 : 0;
            focus = ChooseFocus(target);
        }
        else
        {
            if (index < m.Active)
            {
                m.Active--;
            }
            focus = null;
        }
        return RecordPlan(new WindowPlan([], show, focus));
    }

    public bool ReorderSpace(string monitorId, int fromIndex, int toIndex)
    {
        if (!_monitors.TryGetValue(monitorId, out var m))
        {
            return false;
        }
        if (m.Spaces.Count <= 1 || fromIndex < 0 || fromIndex >= m.Spaces.Count || toIndex < 0 || toIndex >= m.Spaces.Count || fromIndex == toIndex)
        {
            return false;
        }
        var moved = m.Spaces[fromIndex];
        m.Spaces.RemoveAt(fromIndex);
        m.Spaces.Insert(toIndex, moved);
        if (m.Active == fromIndex)
        {
            m.Active = toIndex;
        }
        else if (fromIndex < m.Active && m.Active <= toIndex)
        {
            m.Active--;
        }
        else if (toIndex <= m.Active && m.Active < fromIndex)
        {
            m.Active++;
        }
        return true;
    }

    /// <summary>
    /// スペースを（ウィンドウごと）別モニターの toIndex（省略時は末尾）へ移し、移動先でアクティブにする。
    /// 同じモニターでは ReorderSpace と同等の並べ替えのみ行い空の WindowPlan を返す。
    /// 移動元にスペースが 1 つしかない場合、ウィンドウがあれば空スペースを残して移し、空なら null を返す。
    /// </summary>
    public WindowPlan? MoveSpaceToMonitor(
        string sourceMonitorId,
        int fromIndex,
        string targetMonitorId,
        int? toIndex = null)
    {
        if (!_monitors.TryGetValue(sourceMonitorId, out var source) ||
            !_monitors.TryGetValue(targetMonitorId, out var target) ||
            fromIndex < 0 || fromIndex >= source.Spaces.Count)
        {
            return null;
        }

        if (string.Equals(sourceMonitorId, targetMonitorId, StringComparison.Ordinal))
        {
            var dest = toIndex.HasValue ? Math.Clamp(toIndex.Value, 0, source.Spaces.Count - 1) : source.Spaces.Count - 1;
            return ReorderSpace(sourceMonitorId, fromIndex, dest) ? WindowPlan.Empty : null;
        }

        var moved = source.Spaces[fromIndex];
        var wasActive = fromIndex == source.Active;
        var sourceShow = new List<WindowRef>();

        if (source.Spaces.Count == 1)
        {
            if (moved.Windows.Count == 0)
            {
                return null;
            }
            source.Spaces = [NewSpace()];
            source.Active = 0;
        }
        else
        {
            source.Spaces.RemoveAt(fromIndex);
            if (wasActive)
            {
                source.Active = Math.Min(fromIndex, source.Spaces.Count - 1);
                sourceShow.AddRange(source.ActiveSpace.Windows);
            }
            else if (fromIndex < source.Active)
            {
                source.Active--;
            }
        }

        var targetHide = target.ActiveSpace.Windows.ToList();
        var insertAt = toIndex.HasValue ? Math.Clamp(toIndex.Value, 0, target.Spaces.Count) : target.Spaces.Count;
        target.Spaces.Insert(insertAt, moved);
        target.Active = insertAt;

        var movedWindows = moved.Windows.ToList();
        var show = new List<WindowRef>(sourceShow.Count + (wasActive ? 0 : movedWindows.Count));
        show.AddRange(sourceShow);
        if (!wasActive)
        {
            show.AddRange(movedWindows);
        }
        var relocate = movedWindows.Select(w => new WindowRelocation(w, targetMonitorId)).ToList();
        return RecordPlan(new WindowPlan(targetHide, show, ChooseFocus(moved), relocate));
    }

    public WindowMove? MoveWindow(string monitorId, long handle, int delta)
    {
        if (delta == 0 || !_monitors.TryGetValue(monitorId, out var m))
        {
            return null;
        }
        var targetIndex = m.Active + delta;
        if (targetIndex < 0 || targetIndex >= m.Spaces.Count || targetIndex == m.Active)
        {
            return null;
        }
        var w = m.ActiveSpace.Windows.FirstOrDefault(x => x.Handle == handle);
        if (w.Handle == 0)
        {
            return null;
        }
        return MoveWindowToSpace(w, monitorId, targetIndex);
    }

    public WindowMove? MoveWindowToSpace(WindowRef window, string monitorId, int targetSpaceIndex)
    {
        if (!_monitors.TryGetValue(monitorId, out var m) ||
            targetSpaceIndex < 0 || targetSpaceIndex >= m.Spaces.Count)
        {
            return null;
        }
        var srcIdx = -1;
        WindowRef found = default;
        for (var i = 0; i < m.Spaces.Count; i++)
        {
            var hit = m.Spaces[i].Windows.FirstOrDefault(w => MatchesWindow(w, window));
            if (hit.Handle != 0)
            {
                srcIdx = i;
                found = hit;
                break;
            }
        }
        if (srcIdx < 0 || srcIdx == targetSpaceIndex)
        {
            return null;
        }

        var srcSpace = m.Spaces[srcIdx];
        var dstSpace = m.Spaces[targetSpaceIndex];
        srcSpace.Windows.RemoveAll(w => w.Handle == found.Handle);
        if (srcSpace.LastFocused == found.Handle)
        {
            srcSpace.LastFocused = null;
        }
        dstSpace.Windows.Add(found);
        dstSpace.LastFocused = found.Handle;

        var hide = srcIdx == m.Active ? new List<WindowRef> { found } : [];
        var show = targetSpaceIndex == m.Active ? new List<WindowRef> { found } : [];
        long? focus = targetSpaceIndex == m.Active ? found.Handle : null;
        var plan = RecordPlan(new WindowPlan(hide, show, focus));
        return new WindowMove(plan, targetSpaceIndex, m.Spaces.Count);
    }

    public WindowMove? AddSpaceWithWindow(WindowRef window, string monitorId, int? atIndex = null)
    {
        if (!_monitors.TryGetValue(monitorId, out var m))
        {
            return null;
        }
        var srcIdx = -1;
        WindowRef found = default;
        for (var i = 0; i < m.Spaces.Count; i++)
        {
            var hit = m.Spaces[i].Windows.FirstOrDefault(w => MatchesWindow(w, window));
            if (hit.Handle != 0)
            {
                srcIdx = i;
                found = hit;
                break;
            }
        }
        if (srcIdx < 0)
        {
            return null;
        }

        m.Spaces[srcIdx].Windows.RemoveAll(w => w.Handle == found.Handle);
        if (m.Spaces[srcIdx].LastFocused == found.Handle)
        {
            m.Spaces[srcIdx].LastFocused = null;
        }
        var hide = srcIdx == m.Active ? new List<WindowRef> { found } : [];
        var targetIndex = InsertSpace(m, NewSpace([found], found.Handle), atIndex);
        var plan = RecordPlan(new WindowPlan(hide, []));
        return new WindowMove(plan, targetIndex, m.Spaces.Count);
    }

    /// <summary>表示中のスペースを変えずに差し込む（位置の省略時は末尾）。</summary>
    private static int InsertSpace(MonitorState m, Space space, int? atIndex)
    {
        var at = Math.Clamp(atIndex ?? m.Spaces.Count, 0, m.Spaces.Count);
        m.Spaces.Insert(at, space);
        if (at <= m.Active) m.Active++;
        return at;
    }

    public WindowMove? MoveWindowToMonitorSpace(WindowRef window, string targetMonitorId, int targetSpaceIndex)
    {
        if (!_monitors.TryGetValue(targetMonitorId, out var dstMon) ||
            targetSpaceIndex < 0 || targetSpaceIndex >= dstMon.Spaces.Count)
        {
            return null;
        }

        string? srcMonId = null;
        MonitorState? srcMon = null;
        var srcIdx = -1;
        WindowRef found = default;
        foreach (var (mid, m) in _monitors)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                var hit = m.Spaces[i].Windows.FirstOrDefault(w => MatchesWindow(w, window));
                if (hit.Handle != 0)
                {
                    srcMonId = mid;
                    srcMon = m;
                    srcIdx = i;
                    found = hit;
                    break;
                }
            }
            if (srcMon is not null)
            {
                break;
            }
        }

        if (srcMon is null || srcMonId is null)
        {
            return null;
        }
        if (string.Equals(srcMonId, targetMonitorId, StringComparison.Ordinal))
        {
            return MoveWindowToSpace(found, targetMonitorId, targetSpaceIndex);
        }

        var srcSpace = srcMon.Spaces[srcIdx];
        var dstSpace = dstMon.Spaces[targetSpaceIndex];
        var wasVisible = srcIdx == srcMon.Active;
        var willBeVisible = targetSpaceIndex == dstMon.Active;

        srcSpace.Windows.RemoveAll(w => w.Handle == found.Handle);
        if (srcSpace.LastFocused == found.Handle)
        {
            srcSpace.LastFocused = null;
        }
        dstSpace.Windows.Add(found);
        dstSpace.LastFocused = found.Handle;

        var hide = (wasVisible && !willBeVisible) ? new List<WindowRef> { found } : [];
        var show = (!wasVisible && willBeVisible) ? new List<WindowRef> { found } : [];
        var relocate = new List<WindowRelocation> { new(found, targetMonitorId) };
        long? focus = willBeVisible ? found.Handle : null;

        var plan = RecordPlan(new WindowPlan(hide, show, focus, relocate));
        return new WindowMove(plan, targetSpaceIndex, dstMon.Spaces.Count);
    }

    public WindowMove? AddSpaceWithWindowOnMonitor(WindowRef window, string targetMonitorId, int? atIndex = null)
    {
        if (!_monitors.TryGetValue(targetMonitorId, out var dstMon))
        {
            return null;
        }

        string? srcMonId = null;
        MonitorState? srcMon = null;
        var srcIdx = -1;
        WindowRef found = default;
        foreach (var (mid, m) in _monitors)
        {
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                var hit = m.Spaces[i].Windows.FirstOrDefault(w => MatchesWindow(w, window));
                if (hit.Handle != 0)
                {
                    srcMonId = mid;
                    srcMon = m;
                    srcIdx = i;
                    found = hit;
                    break;
                }
            }
            if (srcMon is not null)
            {
                break;
            }
        }

        if (srcMon is null || srcMonId is null)
        {
            return null;
        }
        if (string.Equals(srcMonId, targetMonitorId, StringComparison.Ordinal))
        {
            return AddSpaceWithWindow(found, targetMonitorId, atIndex);
        }

        var srcSpace = srcMon.Spaces[srcIdx];
        srcSpace.Windows.RemoveAll(w => w.Handle == found.Handle);
        if (srcSpace.LastFocused == found.Handle)
        {
            srcSpace.LastFocused = null;
        }
        var targetIndex = InsertSpace(dstMon, NewSpace([found], found.Handle), atIndex);
        var hide = srcIdx == srcMon.Active ? new List<WindowRef> { found } : [];
        var relocate = new List<WindowRelocation> { new(found, targetMonitorId) };
        var plan = RecordPlan(new WindowPlan(hide, [], null, relocate));
        return new WindowMove(plan, targetIndex, dstMon.Spaces.Count);
    }

    public WindowPlan RestoreAll()
    {
        var show = new List<WindowRef>();
        foreach (var m in _monitors.Values)
        {
            var all = new List<WindowRef>();
            var activeId = m.ActiveSpace.SpaceId;
            var focus = m.ActiveSpace.LastFocused;
            for (var i = 0; i < m.Spaces.Count; i++)
            {
                if (i != m.Active)
                {
                    show.AddRange(m.Spaces[i].Windows);
                }
                all.AddRange(m.Spaces[i].Windows);
            }
            var merged = NewSpace(all.Distinct(), focus, spaceId: activeId);
            m.Spaces = [merged];
            m.Active = 0;
        }
        _detachedMonitors.Clear();
        _topologyNotice = null;
        return RecordPlan(new WindowPlan([], show.Distinct().ToList()));
    }

    private static bool MatchesWindow(WindowRef existing, WindowRef target)
    {
        if (target.ProcessId > 0 || !string.IsNullOrEmpty(target.ClassName))
        {
            return existing == target;
        }
        return existing.Handle == target.Handle;
    }

    private static long? ChooseFocus(Space space)
    {
        if (space.LastFocused.HasValue && space.Windows.Any(w => w.Handle == space.LastFocused.Value))
        {
            return space.LastFocused;
        }
        return space.Windows.Count > 0 ? space.Windows[0].Handle : null;
    }

    private WindowPlan RecordPlan(WindowPlan plan, IReadOnlySet<long>? skipShowEventHandles = null)
    {
        var now = _time.GetTimestamp();
        foreach (var w in plan.Hide)
        {
            _requests[w.Handle] = new Request(false, now);
        }
        foreach (var w in plan.Show)
        {
            _requests[w.Handle] = new Request(true, now);
            if (skipShowEventHandles is not null && skipShowEventHandles.Contains(w.Handle))
            {
                continue;
            }
            if (_recentShowEvents.TryGetValue(w.Handle, out var prev) && _time.GetElapsedTime(prev.LastAt) < PendingGrace)
            {
                _recentShowEvents[w.Handle] = (prev.Count + 1, now);
            }
            else
            {
                _recentShowEvents[w.Handle] = (1, now);
            }
        }
        foreach (var reloc in plan.EffectiveRelocate)
        {
            _relocateRequests[reloc.Window.Handle] = new RelocateRequest(reloc.TargetMonitorId, now);
        }
        return plan;
    }
}
