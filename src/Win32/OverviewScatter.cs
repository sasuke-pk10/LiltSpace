namespace LiltSpace.Win32;

public readonly record struct ScatterItem(double CenterX, double CenterY, double? SpotX, double? SpotY);

/// <summary>
/// スペース一覧のウィンドウカード配置。macOS の Mission Control を実測して得た次の性質に合わせる。
/// 全カード共通の縮尺を重ならずに収まる最大にし、余った場所の中で元の位置に近いほうへ散らす。行や列にはそろえない。
/// </summary>
public static class OverviewScatter
{
    private const int MaxLines = 4;
    private const int RelaxIterations = 120;
    private const int ScaleSearchSteps = 9;
    private const int SettleIterations = 12;
    private const double MinScale = 0.02;
    private const double OverlapTolerance = 0.3;
    // 最大の縮尺だけで選ぶと、わずかな大きさの差のために窓が元と反対側へ飛ぶ。この割合までは元の位置への近さも見て選ぶ
    private const double ScaleSlack = 0.95;
    private const double SamePlace = 0.01;

    /// <summary>作業領域に対する窓の位置を 0〜1 で表す。Spot は「動ける範囲のどこにいたか」（端に付いていれば 0 か 1、作業領域いっぱいで動けなければ null）。</summary>
    public static ScatterItem Describe(PixelRect window, PixelRect workArea)
    {
        static double? Spot(double pos, double length, double room) =>
            room - length < 1 ? null : Math.Clamp(pos / (room - length), 0, 1);

        double w = Math.Max(1, workArea.Width), h = Math.Max(1, workArea.Height);
        double x = window.Left - workArea.Left, y = window.Top - workArea.Top;
        return new ScatterItem(
            Math.Clamp((x + window.Width / 2.0) / w, 0, 1),
            Math.Clamp((y + window.Height / 2.0) / h, 0, 1),
            Spot(x, window.Width, w),
            Spot(y, window.Height, h));
    }

    /// <summary>
    /// 幅 stageW × 高さ stageH の中での左上座標とサイズを items の順で返す。最小の縮尺でも収まらなければ null。
    /// </summary>
    public static LayoutRect[]? Arrange(
        IReadOnlyList<ScatterItem> items,
        Func<int, double, (int Width, int Height)> sizeAt,
        int stageW,
        int stageH,
        int gapX,
        int gapY,
        double maxScale)
    {
        var n = items.Count;
        if (n == 0) return [];
        var stage = new Stage(stageW, stageH, gapX, gapY);
        var (targets, piled) = SeparatePiledItems(items);

        var candidates = new List<(double Scale, Box[] Boxes)>();
        foreach (var start in StartingPoints(targets, i => sizeAt(i, maxScale)))
        {
            foreach (var bias in (ReadOnlySpan<double>)[1.0, 1.6, 0.6])
            {
                if (FindLargest(start, sizeAt, stage, bias, maxScale) is { } found) candidates.Add(found);
            }
        }
        if (candidates.Count == 0) return null;

        var bestScale = candidates.Max(c => c.Scale);
        Box[]? best = null;
        var bestCost = double.PositiveInfinity;
        foreach (var (scale, boxes) in candidates)
        {
            if (scale < bestScale * ScaleSlack) continue;
            Settle(boxes, SpotsFor(boxes, targets, piled, stage), stage);
            var cost = Cost(boxes, targets, piled, stage) - scale / bestScale;
            if (cost < bestCost)
            {
                bestCost = cost;
                best = boxes;
            }
        }
        return best!.Select(b => new LayoutRect((int)b.X, (int)b.Y, (int)b.W, (int)b.H)).ToArray();
    }

    private readonly record struct Stage(double W, double H, double GapX, double GapY);

    private readonly record struct Box(double X, double Y, double W, double H)
    {
        public double Right => X + W;
        public double Bottom => Y + H;
        public double CenterX => X + W / 2;
        public double CenterY => Y + H / 2;
        public bool SharesRowWith(Box o) => Y < o.Bottom && o.Y < Bottom;
        public bool SharesColumnWith(Box o) => X < o.Right && o.X < Right;
    }

    /// <summary>最大化した窓どうしなど同じ場所に重なった窓は、元の位置から並びを決められないので、渡された順に左上から右下へ割り振る。</summary>
    private static (ScatterItem[] Targets, bool[] Piled) SeparatePiledItems(IReadOnlyList<ScatterItem> items)
    {
        var targets = items.ToArray();
        var piled = new bool[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            int count = 0, order = 0;
            for (var j = 0; j < items.Count; j++)
            {
                if (Math.Abs(items[j].CenterX - items[i].CenterX) >= SamePlace || Math.Abs(items[j].CenterY - items[i].CenterY) >= SamePlace) continue;
                if (j < i) order++;
                count++;
            }
            if (count < 2) continue;
            piled[i] = true;
            var shift = order / (double)(count - 1) - 0.5;
            targets[i] = items[i] with
            {
                CenterX = items[i].CenterX + shift * 0.02,
                CenterY = items[i].CenterY + shift * 0.02,
                SpotX = Math.Clamp((items[i].SpotX ?? 0.5) + shift, 0, 1),
                SpotY = Math.Clamp((items[i].SpotY ?? 0.5) + shift, 0, 1),
            };
        }
        return (targets, piled);
    }

    /// <summary>押し離しの結果は出発点で変わるため、元の位置そのままのものと、位置順に行・列へ割ったものを試す。</summary>
    private static List<(double X, double Y)[]> StartingPoints(ScatterItem[] items, Func<int, (int Width, int Height)> size)
    {
        var starts = new List<(double X, double Y)[]>();
        foreach (var t in (ReadOnlySpan<double>)[0.0, 0.35, 0.7, 1.0])
        {
            starts.Add(items.Select(p => (p.CenterX + ((p.SpotX ?? 0.5) - p.CenterX) * t, p.CenterY + ((p.SpotY ?? 0.5) - p.CenterY) * t)).ToArray());
        }
        for (var lines = 1; lines <= Math.Min(MaxLines, items.Length); lines++)
        {
            starts.Add(SplitIntoLines(items.Length, lines, i => items[i].CenterY, i => items[i].CenterX, i => size(i).Width));
            starts.Add(SplitIntoLines(items.Length, lines, i => items[i].CenterX, i => items[i].CenterY, i => size(i).Height)
                .Select(p => (p.Y, p.X)).ToArray());
        }
        return starts;
    }

    private static (double X, double Y)[] SplitIntoLines(
        int count, int lines, Func<int, double> across, Func<int, double> along, Func<int, double> length)
    {
        var groups = Enumerable.Range(0, lines).Select(_ => new List<int>()).ToArray();
        var total = Enumerable.Range(0, count).Sum(length);
        double used = 0;
        foreach (var i in Enumerable.Range(0, count).OrderBy(across).ThenBy(i => i))
        {
            groups[Math.Min(lines - 1, (int)((used + length(i) / 2) / total * lines))].Add(i);
            used += length(i);
        }

        var points = new (double X, double Y)[count];
        for (var line = 0; line < lines; line++)
        {
            var lineLength = groups[line].Sum(length);
            double pos = 0;
            foreach (var i in groups[line].OrderBy(along).ThenBy(i => i))
            {
                points[i] = ((pos + length(i) / 2) / lineLength, (line + 0.5) / lines);
                pos += length(i);
            }
        }
        return points;
    }

    private static (double Scale, Box[] Boxes)? FindLargest(
        (double X, double Y)[] start, Func<int, double, (int Width, int Height)> sizeAt, Stage stage, double bias, double maxScale)
    {
        if (PushApart(start, sizeAt, maxScale, stage, bias) is { } atMax) return (maxScale, atMax);
        (double Scale, Box[] Boxes)? best = null;
        double lo = MinScale, hi = maxScale;
        for (var step = 0; step < ScaleSearchSteps; step++)
        {
            var mid = (lo + hi) / 2;
            if (PushApart(start, sizeAt, mid, stage, bias) is { } boxes)
            {
                best = (mid, boxes);
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return best;
    }

    /// <summary>重なった組を、重なりの浅い向きへ半分ずつ押し離す。収束しなければ、その縮尺では置けないものとして null。</summary>
    private static Box[]? PushApart(
        (double X, double Y)[] start, Func<int, double, (int Width, int Height)> sizeAt, double scale, Stage stage, double bias)
    {
        var n = start.Length;
        var size = new (double W, double H)[n];
        var x = new double[n];
        var y = new double[n];
        void KeepInside(int i)
        {
            x[i] = Math.Clamp(x[i], size[i].W / 2, stage.W - size[i].W / 2);
            y[i] = Math.Clamp(y[i], size[i].H / 2, stage.H - size[i].H / 2);
        }
        for (var i = 0; i < n; i++)
        {
            size[i] = sizeAt(i, scale);
            if (size[i].W > stage.W || size[i].H > stage.H) return null;
            x[i] = start[i].X * stage.W;
            y[i] = start[i].Y * stage.H;
            KeepInside(i);
        }

        for (var iter = 0; iter < RelaxIterations; iter++)
        {
            double worst = 0;
            for (var i = 0; i < n; i++)
            {
                for (var j = i + 1; j < n; j++)
                {
                    var dx = x[j] - x[i];
                    var dy = y[j] - y[i];
                    var overlapX = (size[i].W + size[j].W) / 2 + stage.GapX - Math.Abs(dx);
                    var overlapY = (size[i].H + size[j].H) / 2 + stage.GapY - Math.Abs(dy);
                    if (overlapX <= 0 || overlapY <= 0) continue;
                    worst = Math.Max(worst, Math.Min(overlapX, overlapY));
                    if (overlapX / stage.W * bias <= overlapY / stage.H)
                    {
                        var push = (dx >= 0 ? 1 : -1) * (overlapX / 2 + 0.02);
                        x[i] -= push;
                        x[j] += push;
                    }
                    else
                    {
                        var push = (dy >= 0 ? 1 : -1) * (overlapY / 2 + 0.02);
                        y[i] -= push;
                        y[j] += push;
                    }
                    KeepInside(i);
                    KeepInside(j);
                }
            }
            if (worst < OverlapTolerance)
            {
                return Enumerable.Range(0, n).Select(i => new Box(x[i] - size[i].W / 2, y[i] - size[i].H / 2, size[i].W, size[i].H)).ToArray();
            }
        }
        return null;
    }

    /// <summary>各カードを寄せる先（0〜1）。重なっていた窓には元の位置がないので、段ごとに左詰め・両端まで広げる・右詰めと変え、列ごとに上下へずらす。</summary>
    private static (double X, double Y)[] SpotsFor(Box[] boxes, ScatterItem[] targets, bool[] piled, Stage stage)
    {
        var columns = Depths(boxes, b => b.X, (a, b) => a.Right <= b.X && a.SharesRowWith(b));
        var columnsAfter = Depths(boxes, b => -b.X, (a, b) => b.Right <= a.X && a.SharesRowWith(b));
        var rows = Depths(boxes, b => b.Y, (a, b) => a.Bottom <= b.Y && a.SharesColumnWith(b));
        var spots = new (double X, double Y)[boxes.Length];
        for (var i = 0; i < boxes.Length; i++)
        {
            var box = boxes[i];
            if (!piled[i])
            {
                spots[i] = (
                    targets[i].SpotX ?? box.X / Math.Max(1, stage.W - box.W),
                    targets[i].SpotY ?? box.Y / Math.Max(1, stage.H - box.H));
                continue;
            }
            var spread = columns[i] / (double)Math.Max(1, columns[i] + columnsAfter[i]);
            var isLowest = !boxes.Any(b => b.Y >= box.Bottom && b.SharesColumnWith(box));
            spots[i] = (
                (rows[i] % 4) switch { 0 => 0, 2 => 1, _ => spread },
                columns[i] % 2 == 1 ? 1 : rows[i] > 0 && isLowest ? 0.5 : 0);
        }
        return spots;
    }

    private static int[] Depths(Box[] boxes, Func<Box, double> position, Func<Box, Box, bool> isBefore)
    {
        var depth = new int[boxes.Length];
        foreach (var i in Enumerable.Range(0, boxes.Length).OrderBy(i => position(boxes[i])))
        {
            for (var j = 0; j < boxes.Length; j++)
            {
                if (isBefore(boxes[j], boxes[i])) depth[i] = Math.Max(depth[i], depth[j] + 1);
            }
        }
        return depth;
    }

    /// <summary>重ならない範囲で 1 枚ずつ寄せ先へ動かす。カードどうしの左右・上下の関係は変えない。</summary>
    private static void Settle(Box[] boxes, (double X, double Y)[] spots, Stage stage)
    {
        for (var iter = 0; iter < SettleIterations; iter++)
        {
            double moved = 0;
            for (var i = 0; i < boxes.Length; i++)
            {
                var dx = FreeMoveX(boxes, i, spots[i].X * (stage.W - boxes[i].W) - boxes[i].X, stage);
                boxes[i] = boxes[i] with { X = boxes[i].X + dx };
                var dy = FreeMoveY(boxes, i, spots[i].Y * (stage.H - boxes[i].H) - boxes[i].Y, stage);
                boxes[i] = boxes[i] with { Y = boxes[i].Y + dy };
                moved = Math.Max(moved, Math.Abs(dx) + Math.Abs(dy));
            }
            if (moved < 0.5) return;
        }
    }

    private static double FreeMoveX(Box[] boxes, int index, double wanted, Stage stage)
    {
        var a = boxes[index];
        for (var j = 0; j < boxes.Length; j++)
        {
            var b = boxes[j];
            if (j == index || a.Y >= b.Bottom + stage.GapY - 0.5 || b.Y >= a.Bottom + stage.GapY - 0.5) continue;
            if (wanted > 0 && b.CenterX > a.CenterX) wanted = Math.Min(wanted, Math.Max(0, b.X - stage.GapX - a.Right));
            else if (wanted < 0 && b.CenterX < a.CenterX) wanted = Math.Max(wanted, Math.Min(0, b.Right + stage.GapX - a.X));
        }
        return wanted;
    }

    private static double FreeMoveY(Box[] boxes, int index, double wanted, Stage stage)
    {
        var a = boxes[index];
        for (var j = 0; j < boxes.Length; j++)
        {
            var b = boxes[j];
            if (j == index || a.X >= b.Right + stage.GapX - 0.5 || b.X >= a.Right + stage.GapX - 0.5) continue;
            if (wanted > 0 && b.CenterY > a.CenterY) wanted = Math.Min(wanted, Math.Max(0, b.Y - stage.GapY - a.Bottom));
            else if (wanted < 0 && b.CenterY < a.CenterY) wanted = Math.Max(wanted, Math.Min(0, b.Bottom + stage.GapY - a.Y));
        }
        return wanted;
    }

    private static double Cost(Box[] boxes, ScatterItem[] targets, bool[] piled, Stage stage)
    {
        double distance = 0;
        int aligned = 0, outOfOrder = 0;
        for (var i = 0; i < boxes.Length; i++)
        {
            var a = boxes[i];
            if (!piled[i])
            {
                var dx = (a.X - (targets[i].SpotX ?? 0.5) * (stage.W - a.W)) / stage.W;
                var dy = (a.Y - (targets[i].SpotY ?? 0.5) * (stage.H - a.H)) / stage.H;
                distance += dx * dx + dy * dy;
            }
            for (var j = i + 1; j < boxes.Length; j++)
            {
                var b = boxes[j];
                if (Math.Abs(a.CenterX - b.CenterX) < stage.W * SamePlace || Math.Abs(a.CenterY - b.CenterY) < stage.H * SamePlace)
                {
                    aligned++;
                }
                if (piled[i] && piled[j] && !ReadsInOrder(a, b)) outOfOrder++;
            }
        }
        var pairs = Math.Max(1, boxes.Length * (boxes.Length - 1) / 2);
        return Math.Sqrt(distance / boxes.Length) + (0.06 * aligned + 0.5 * outOfOrder) / pairs;
    }

    private static bool ReadsInOrder(Box first, Box second)
    {
        var below = second.CenterY - first.CenterY;
        var sameRow = Math.Abs(below) <= Math.Min(first.H, second.H) / 2;
        return sameRow ? second.CenterX >= first.CenterX : below > 0;
    }
}
