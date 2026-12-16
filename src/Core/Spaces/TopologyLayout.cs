namespace LiltSpace.Core.Spaces;

/// <summary>作業領域の左上を原点とした通常時のウィンドウ矩形。</summary>
public readonly record struct SavedRect(int X, int Y, int Width, int Height);

public sealed record TopologyWindow(WindowRef Window, SavedRect? Rect, bool Maximized);

public sealed record TopologySpace(long? LastFocused, IReadOnlyList<TopologyWindow> Windows);

public sealed record TopologyMonitor(
    string StableId,
    string DeviceName,
    bool IsPrimary,
    int Left,
    int Top,
    int Width,
    int Height,
    int ActiveIndex,
    IReadOnlyList<TopologySpace> Spaces);

/// <summary>あるモニター接続構成（トポロジ）で最後に確認したスペース構成とウィンドウ配置。</summary>
public sealed record TopologySnapshot(string Key, IReadOnlyList<TopologyMonitor> Monitors)
{
    public const int RectTolerancePx = 4;

    public bool IsEquivalentTo(TopologySnapshot? other)
    {
        if (other is null || !string.Equals(Key, other.Key, StringComparison.Ordinal) || Monitors.Count != other.Monitors.Count)
        {
            return false;
        }
        for (var m = 0; m < Monitors.Count; m++)
        {
            var a = Monitors[m];
            var b = other.Monitors[m];
            if (!string.Equals(a.StableId, b.StableId, StringComparison.Ordinal) ||
                a.ActiveIndex != b.ActiveIndex ||
                a.Spaces.Count != b.Spaces.Count)
            {
                return false;
            }
            for (var s = 0; s < a.Spaces.Count; s++)
            {
                var sa = a.Spaces[s];
                var sb = b.Spaces[s];
                if (sa.LastFocused != sb.LastFocused || sa.Windows.Count != sb.Windows.Count) return false;
                for (var w = 0; w < sa.Windows.Count; w++)
                {
                    var wa = sa.Windows[w];
                    var wb = sb.Windows[w];
                    if (wa.Window != wb.Window || wa.Maximized != wb.Maximized || !RectsClose(wa.Rect, wb.Rect)) return false;
                }
            }
        }
        return true;
    }

    private static bool RectsClose(SavedRect? a, SavedRect? b)
    {
        if (a is null || b is null) return a is null && b is null;
        var x = a.Value;
        var y = b.Value;
        return Math.Abs(x.X - y.X) <= RectTolerancePx &&
               Math.Abs(x.Y - y.Y) <= RectTolerancePx &&
               Math.Abs(x.Width - y.Width) <= RectTolerancePx &&
               Math.Abs(x.Height - y.Height) <= RectTolerancePx;
    }
}

public static class TopologyKey
{
    /// <summary>接続中モニターの安定 ID を順序・大小文字に依存しない 1 本のキーにする。モニターが 0 枚なら null。</summary>
    public static string? From(IEnumerable<string?> stableIds)
    {
        var ids = stableIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!.Trim().ToLowerInvariant())
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        return ids.Count == 0 ? null : string.Join("|", ids);
    }
}

/// <summary>いま接続されているモニター 1 枚分の、記憶との対応付けに使う情報。</summary>
public sealed record TopologyMonitorDescriptor(string Id, string StableId, bool IsPrimary, int Left, int Top);

public static class TopologyMatcher
{
    /// <summary>
    /// 記憶したモニター（添字）を現在のモニター ID へ対応付ける。
    /// 安定 ID の一致 → デバイス名の一致 → 残りが同数ならプライマリ同士、その後は左上からの位置順。
    /// </summary>
    public static Dictionary<int, string> Match(IReadOnlyList<TopologyMonitor> saved, IReadOnlyList<TopologyMonitorDescriptor> current)
    {
        var result = new Dictionary<int, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < saved.Count; i++)
        {
            var hit = current.FirstOrDefault(c => !used.Contains(c.Id) &&
                string.Equals(c.StableId, saved[i].StableId, StringComparison.OrdinalIgnoreCase));
            if (hit is null) continue;
            result[i] = hit.Id;
            used.Add(hit.Id);
        }
        for (var i = 0; i < saved.Count; i++)
        {
            if (result.ContainsKey(i)) continue;
            var hit = current.FirstOrDefault(c => !used.Contains(c.Id) &&
                string.Equals(c.Id, saved[i].DeviceName, StringComparison.OrdinalIgnoreCase));
            if (hit is null) continue;
            result[i] = hit.Id;
            used.Add(hit.Id);
        }

        var restSaved = Enumerable.Range(0, saved.Count).Where(i => !result.ContainsKey(i)).ToList();
        var restCurrent = current.Where(c => !used.Contains(c.Id)).ToList();
        if (restSaved.Count == 0 || restSaved.Count != restCurrent.Count) return result;

        var savedPrimary = restSaved.Where(i => saved[i].IsPrimary).ToList();
        var currentPrimary = restCurrent.Where(c => c.IsPrimary).ToList();
        if (savedPrimary.Count == 1 && currentPrimary.Count == 1)
        {
            result[savedPrimary[0]] = currentPrimary[0].Id;
            restSaved.Remove(savedPrimary[0]);
            restCurrent.Remove(currentPrimary[0]);
        }
        var orderedSaved = restSaved.OrderBy(i => saved[i].Left).ThenBy(i => saved[i].Top).ToList();
        var orderedCurrent = restCurrent.OrderBy(c => c.Left).ThenBy(c => c.Top).ToList();
        for (var k = 0; k < orderedSaved.Count; k++)
        {
            result[orderedSaved[k]] = orderedCurrent[k].Id;
        }
        return result;
    }
}

/// <summary>トポロジごとの配置記憶。最近使った順に最大 <see cref="Capacity"/> 構成まで保持する。</summary>
public sealed class TopologyLayoutMemory
{
    public const int Capacity = 16;

    private readonly List<TopologySnapshot> _items = [];

    /// <summary>最近使った順（先頭が最新）。</summary>
    public IReadOnlyList<TopologySnapshot> All => _items;

    public TopologySnapshot? Get(string key)
    {
        var idx = _items.FindIndex(s => string.Equals(s.Key, key, StringComparison.Ordinal));
        if (idx < 0) return null;
        var hit = _items[idx];
        _items.RemoveAt(idx);
        _items.Insert(0, hit);
        return hit;
    }

    /// <summary>記憶を更新する。前回と（数 px の誤差を除いて）同じ内容なら false。</summary>
    public bool Put(TopologySnapshot snapshot)
    {
        var idx = _items.FindIndex(s => string.Equals(s.Key, snapshot.Key, StringComparison.Ordinal));
        var changed = idx < 0 || !_items[idx].IsEquivalentTo(snapshot);
        if (idx >= 0) _items.RemoveAt(idx);
        _items.Insert(0, snapshot);
        if (_items.Count > Capacity) _items.RemoveRange(Capacity, _items.Count - Capacity);
        return changed;
    }

    public void Load(IEnumerable<TopologySnapshot> snapshots)
    {
        _items.Clear();
        foreach (var s in snapshots)
        {
            if (_items.Count >= Capacity) break;
            if (_items.Any(x => string.Equals(x.Key, s.Key, StringComparison.Ordinal))) continue;
            _items.Add(s);
        }
    }

    public void Clear() => _items.Clear();
}

/// <summary>記憶したトポロジを当てはめる場面。</summary>
public enum TopologyApplyMode
{
    /// <summary>
    /// アプリ起動時。スペースの区切りがまだないため、停止中に開かれた窓は今いるモニターの記憶上のアクティブスペースへ入れる。
    /// 停止中にユーザーが動かした可能性があるため、同じモニターに残る窓の位置は変えない。
    /// </summary>
    Startup,

    /// <summary>稼働中のモニター構成の変化。記憶外の窓はスペースの仲間と一緒に移し、記憶済みの窓は同じモニター上でも記憶の位置へ戻す。</summary>
    DisplayChange,
}

public sealed record RememberedSpace(long? LastFocused, IReadOnlyList<WindowRef> Windows);

/// <summary>記憶を現在のモニター ID に当てはめたもの。<see cref="SpaceManager.ApplyTopologyLayout"/> の入力。</summary>
public sealed record RememberedMonitorLayout(string MonitorId, int ActiveIndex, IReadOnlyList<RememberedSpace> Spaces);
