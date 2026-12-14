namespace LiltSpace.Win32;

/// <summary>
/// 他スペースのウィンドウを「画面の外」へ退避して隠すための純粋なジオメトリ計算（v1.4.0/v1.4.1 準拠）。
/// 退避先はどのモニターとも重ならず、かつ MonitorFromRect(MONITOR_DEFAULTTONEAREST) で元のモニターが
/// 一番近くなる位置を選ぶことで、タスクバーのボタン所属や DPI を保つ。
/// </summary>
public static class ParkingGeometry
{
    /// <summary>退避先と画面端の物理ピクセル間隔（影や不可視枠のはみ出し防止）。</summary>
    public const int ParkGap = 200;

    private static long IntersectionArea(PixelRect a, PixelRect b)
    {
        var w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        var h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w > 0 && h > 0 ? (long)w * h : 0L;
    }

    private static long DistanceSq(PixelRect a, PixelRect b)
    {
        long dx = Math.Max(0, Math.Max(b.Left - a.Right, a.Left - b.Right));
        long dy = Math.Max(0, Math.Max(b.Top - a.Bottom, a.Top - b.Bottom));
        return dx * dx + dy * dy;
    }

    /// <summary>矩形がいずれかのモニターと面積を持って重なっているか。</summary>
    public static bool IsOnAnyMonitor(PixelRect rect, IReadOnlyList<PixelRect> monitors)
    {
        for (var i = 0; i < monitors.Count; i++)
        {
            if (IntersectionArea(rect, monitors[i]) > 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// MonitorFromRect(MONITOR_DEFAULTTONEAREST) と同一ロジックで最も近いモニターのインデックスを返す。
    /// 重なりがあれば最大面積、なければ最小距離のモニターを選ぶ。
    /// </summary>
    public static int? NearestMonitorIndex(PixelRect rect, IReadOnlyList<PixelRect> monitors)
    {
        if (monitors.Count == 0)
        {
            return null;
        }
        var bestIdx = 0;
        long bestArea = 0;
        for (var i = 0; i < monitors.Count; i++)
        {
            var area = IntersectionArea(rect, monitors[i]);
            if (area > bestArea)
            {
                bestArea = area;
                bestIdx = i;
            }
        }
        if (bestArea > 0)
        {
            return bestIdx;
        }

        var minDist = long.MaxValue;
        bestIdx = 0;
        for (var i = 0; i < monitors.Count; i++)
        {
            var d = DistanceSq(rect, monitors[i]);
            if (d < minDist)
            {
                minDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static PixelRect Shifted(PixelRect rect, int x, int y) =>
        new(x, y, x + rect.Width, y + rect.Height);

    /// <summary>
    /// ウィンドウ（rect）を退避させる左上の座標。真下 → 真右 → 真左 → 真上の順に試し、
    /// どのモニターとも重ならず最も近いモニターが home になる位置を返す。
    /// </summary>
    public static (int X, int Y)? ParkPosition(PixelRect rect, IReadOnlyList<PixelRect> monitors, int home)
    {
        if (monitors.Count == 0 || rect.Width <= 0 || rect.Height <= 0)
        {
            return null;
        }

        var vLeft = monitors[0].Left;
        var vTop = monitors[0].Top;
        var vRight = monitors[0].Right;
        var vBottom = monitors[0].Bottom;
        for (var i = 1; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (m.Left < vLeft) vLeft = m.Left;
            if (m.Top < vTop) vTop = m.Top;
            if (m.Right > vRight) vRight = m.Right;
            if (m.Bottom > vBottom) vBottom = m.Bottom;
        }

        ReadOnlySpan<(int X, int Y)> candidates =
        [
            (rect.Left, vBottom + ParkGap),
            (vRight + ParkGap, rect.Top),
            (vLeft - ParkGap - rect.Width, rect.Top),
            (rect.Left, vTop - ParkGap - rect.Height),
        ];

        (int X, int Y)? firstClear = null;
        foreach (var (x, y) in candidates)
        {
            var moved = Shifted(rect, x, y);
            if (IsOnAnyMonitor(moved, monitors))
            {
                continue;
            }
            firstClear ??= (x, y);
            if (NearestMonitorIndex(moved, monitors) == home)
            {
                return (x, y);
            }
        }
        return firstClear;
    }

    /// <summary>
    /// 記憶なしで復元するとき、画面外にあるウィンドウを大きさ維持（超過時縮小）のまま作業領域へ収める。
    /// </summary>
    public static PixelRect BringBackRect(PixelRect rect, PixelRect workArea)
    {
        var w = Math.Max(1, Math.Min(rect.Width, workArea.Width));
        var h = Math.Max(1, Math.Min(rect.Height, workArea.Height));
        var x = Math.Min(Math.Max(rect.Left, workArea.Left), workArea.Right - w);
        var y = Math.Min(Math.Max(rect.Top, workArea.Top), workArea.Bottom - h);
        return new PixelRect(x, y, x + w, y + h);
    }
}
