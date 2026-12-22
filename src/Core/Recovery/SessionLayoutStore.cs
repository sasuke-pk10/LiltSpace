using System.Text.Json;
using LiltSpace.Core.Serialization;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Core.Recovery;

/// <summary>
/// モニター接続構成（トポロジ）ごとのスペース構成とウィンドウ配置を保存し、
/// 同一 Windows ログオンセッション内での再起動時に復元するためのストア。
/// </summary>
public sealed class SessionLayoutStore(string path)
{
    public string FilePath => path;

    public bool SaveTopologies(
        IReadOnlyList<TopologySnapshot> topologies,
        int sessionId,
        string? logonLuid = null,
        string? appVersion = null,
        bool cleanExit = false) =>
        Save(new SessionLayoutDto
        {
            Version = SessionLayoutDto.CurrentVersion,
            SessionId = sessionId,
            LogonLuid = logonLuid,
            SavedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            AppVersion = appVersion,
            CleanExit = cleanExit,
            WatchdogRecovered = false,
            Topologies = topologies.Select(ToDto).ToList(),
        });

    private bool Save(SessionLayoutDto layout)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, layout, CoreJsonContext.Default.SessionLayoutDto);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch { }
            return false;
        }
    }

    public SessionLayoutDto? Load(int expectedSessionId, string? expectedLogonLuid = null) =>
        LoadDetailed(expectedSessionId, expectedLogonLuid).Dto;

    public (SessionLayoutDto? Dto, string Reason) LoadDetailed(int expectedSessionId, string? expectedLogonLuid = null)
    {
        if (!File.Exists(path))
        {
            return (null, "not_found");
        }
        try
        {
            var raw = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize(raw, CoreJsonContext.Default.SessionLayoutDto);
            if (dto is null)
            {
                return (null, "null_dto");
            }
            if (dto.SessionId != expectedSessionId)
            {
                return (null, $"session_mismatch(saved={dto.SessionId}, current={expectedSessionId})");
            }
            if ((dto.Topologies?.Count ?? 0) == 0 && (dto.Monitors?.Count ?? 0) == 0)
            {
                return (null, "empty");
            }
            if (!string.IsNullOrEmpty(expectedLogonLuid))
            {
                if (string.IsNullOrEmpty(dto.LogonLuid) || !string.Equals(dto.LogonLuid, expectedLogonLuid, StringComparison.OrdinalIgnoreCase))
                {
                    return (null, "luid_mismatch");
                }
            }
            return (dto, "ok");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, $"error({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// 起動時リカバリ（ジャーナル復元）が動いた際に、保存済みレイアウト記憶を残すべきかを判定する。
    /// 正常終了・更新終了マーク付き、または別バージョンからのアップデート起動であれば、
    /// Store の強制終了や一部ウィンドウの復元残留で記憶を消さずに引き継ぐ。
    /// </summary>
    public bool HasCleanExitMarker(int expectedSessionId, string? expectedLogonLuid = null)
    {
        var (dto, _) = LoadDetailed(expectedSessionId, expectedLogonLuid);
        return dto is { CleanExit: true };
    }

    public bool HasWatchdogRecoveredMarker(int expectedSessionId, string? expectedLogonLuid = null)
    {
        var (dto, _) = LoadDetailed(expectedSessionId, expectedLogonLuid);
        return dto is { WatchdogRecovered: true };
    }

    /// <summary>
    /// 監視プロセス（--watchdog）が親の異常終了を検知した際に、ファイルを即削除せず
    /// 「監視プロセス復旧済み」フラグだけを立てる。更新起動か同一バージョン異常終了かの最終判定は次回本体起動時に行う。
    /// </summary>
    public bool MarkWatchdogRecovered(int expectedSessionId, string? expectedLogonLuid = null)
    {
        var (dto, _) = LoadDetailed(expectedSessionId, expectedLogonLuid);
        if (dto is null || dto.CleanExit) return false;
        if (dto.WatchdogRecovered) return true;
        dto.WatchdogRecovered = true;
        return Save(dto);
    }

    public bool ShouldPreserveAcrossRecovery(
        int expectedSessionId,
        string? expectedLogonLuid,
        string? currentAppVersion,
        bool isPackaged)
    {
        var (dto, _) = LoadDetailed(expectedSessionId, expectedLogonLuid);
        if (dto is null) return false;
        if (dto.CleanExit) return true;
        if (!string.IsNullOrWhiteSpace(currentAppVersion))
        {
            var hasSavedVersion = !string.IsNullOrWhiteSpace(dto.AppVersion);
            if ((hasSavedVersion || isPackaged) &&
                !string.Equals(dto.AppVersion?.Trim(), currentAppVersion.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static IReadOnlyList<TopologySnapshot> ReadTopologies(SessionLayoutDto dto) =>
        (dto.Topologies ?? [])
            .Where(t => !string.IsNullOrEmpty(t.Key) && t.Monitors.Count > 0)
            .Select(FromDto)
            .ToList();

    /// <summary>
    /// v1 ファイル（終了直前の 1 構成）を現在のモニターに当てはめた記憶へ変換する。
    /// v1 のモニター ID は \\.\DISPLAYn なのでまず名前で照合し、残りが同数なら現在のプライマリ・位置順に割り当てる。
    /// </summary>
    public static TopologySnapshot? ConvertLegacy(SessionLayoutDto dto, IReadOnlyList<TopologyMonitorDescriptor> current)
    {
        var legacy = dto.Monitors ?? [];
        if (legacy.Count == 0 || current.Count == 0) return null;

        var mapping = new Dictionary<int, TopologyMonitorDescriptor>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < legacy.Count; i++)
        {
            var hit = current.FirstOrDefault(c => !used.Contains(c.Id) && string.Equals(c.Id, legacy[i].MonitorId, StringComparison.OrdinalIgnoreCase));
            if (hit is null) continue;
            mapping[i] = hit;
            used.Add(hit.Id);
        }
        var restLegacy = Enumerable.Range(0, legacy.Count).Where(i => !mapping.ContainsKey(i)).ToList();
        var restCurrent = current.Where(c => !used.Contains(c.Id))
            .OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Left).ThenBy(c => c.Top).ToList();
        if (restLegacy.Count > 0 && restLegacy.Count == restCurrent.Count)
        {
            for (var k = 0; k < restLegacy.Count; k++) mapping[restLegacy[k]] = restCurrent[k];
        }
        if (mapping.Count == 0) return null;

        var monitors = mapping.OrderBy(kv => kv.Key).Select(kv =>
        {
            var src = legacy[kv.Key];
            var mon = kv.Value;
            return new TopologyMonitor(
                mon.StableId,
                src.MonitorId,
                mon.IsPrimary,
                mon.Left,
                mon.Top,
                0,
                0,
                src.ActiveIndex,
                src.Spaces.Select(sp => new TopologySpace(
                    sp.LastFocusedHandle,
                    sp.Windows.Select(w => new TopologyWindow(w.ToRef(), null, false)).ToList())).ToList());
        }).ToList();
        var key = TopologyKey.From(current.Select(c => c.StableId));
        return key is null ? null : new TopologySnapshot(key, monitors);
    }

    private static TopologyLayoutDto ToDto(TopologySnapshot s) => new()
    {
        Key = s.Key,
        Monitors = s.Monitors.Select(m => new TopologyMonitorDto
        {
            StableId = m.StableId,
            DeviceName = m.DeviceName,
            IsPrimary = m.IsPrimary,
            Left = m.Left,
            Top = m.Top,
            Width = m.Width,
            Height = m.Height,
            ActiveIndex = m.ActiveIndex,
            Spaces = m.Spaces.Select(sp => new TopologySpaceDto
            {
                LastFocusedHandle = sp.LastFocused,
                Windows = sp.Windows.Select(w => new TopologyWindowDto
                {
                    Handle = w.Window.Handle,
                    ProcessId = w.Window.ProcessId,
                    ClassName = w.Window.ClassName,
                    Rect = w.Rect is { } r ? new SavedRectDto { X = r.X, Y = r.Y, Width = r.Width, Height = r.Height } : null,
                    Maximized = w.Maximized,
                }).ToList(),
            }).ToList(),
        }).ToList(),
    };

    private static TopologySnapshot FromDto(TopologyLayoutDto t) => new(
        t.Key,
        t.Monitors.Select(m => new TopologyMonitor(
            m.StableId ?? "",
            m.DeviceName ?? "",
            m.IsPrimary,
            m.Left,
            m.Top,
            m.Width,
            m.Height,
            m.ActiveIndex,
            (m.Spaces ?? []).Select(sp => new TopologySpace(
                sp.LastFocusedHandle,
                (sp.Windows ?? []).Select(w => new TopologyWindow(
                    new WindowRef(w.Handle, w.ProcessId, w.ClassName ?? ""),
                    w.Rect is { Width: > 0, Height: > 0 } r ? new SavedRect(r.X, r.Y, r.Width, r.Height) : null,
                    w.Maximized)).ToList())).ToList())).ToList());
}
