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
    // 続けて開いた窓が少しずつずれて並ぶ幅。同じ大きさでこの範囲に連なる窓は、ほぼ同じ場所にあるとみなす
    private const double CascadeStep = 0.05;
    // 隣とのずれがカードの寸法のこの割合に満たなければ、まっすぐ並んで見える
    private const double StaggerRatio = 0.1;
    private const double StraightPenalty = 0.1;
    // 余白がなくてずらせないとき、この割合まで縮めて余白を作る
    private const double LoosenedScale = 0.92;
    // 元の位置が分かる窓の組を互い違いにするときの、元の位置からのずれ幅
    private const double PileSpread = 0.4;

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
        // 押し離しは処理する順に左右されるので、位置の順にそろえて、渡された順で並びが変わらないようにする
        var order = Enumerable.Range(0, items.Count)
            .OrderBy(i => items[i].CenterX).ThenBy(i => items[i].CenterY)
            .ThenByDescending(i => sizeAt(i, maxScale)).ThenBy(i => i)
            .ToArray();
        var placed = ArrangeInOrder(
            order.Select(i => items[i]).ToList(), (i, k) => sizeAt(order[i], k), new Stage(stageW, stageH, gapX, gapY), maxScale);
        if (placed is null) return null;

        var result = new LayoutRect[order.Length];
        for (var i = 0; i < order.Length; i++) result[order[i]] = placed[i];
        return result;
    }

    private static LayoutRect[]? ArrangeInOrder(
        List<ScatterItem> items, Func<int, double, (int Width, int Height)> sizeAt, Stage stage, double maxScale)
    {
        if (items.Count == 0) return [];
        var piles = FindPiles(items, i => sizeAt(i, maxScale));
        var targets = SeparatePiles(items, piles);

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
        void Consider(double scale, Box[] boxes)
        {
            if (IsStraight(boxes)) StaggerRows(boxes, stage);
            if (IsStraight(boxes)) StaggerColumns(boxes, stage);
            SortPilesInReadingOrder(boxes, piles);
            var cost = Cost(boxes, items, piles, stage) - scale / bestScale;
            if (cost >= bestCost) return;
            bestCost = cost;
            best = boxes;
        }

        foreach (var (scale, boxes) in candidates)
        {
            if (scale < bestScale * ScaleSlack) continue;
            Settle(boxes, SpotsFor(boxes, items, piles, stage), stage);
            Consider(scale, boxes);
            if (!IsStraight(boxes)) continue;
            var loosened = Shrink(boxes, i => sizeAt(i, scale * LoosenedScale));
            PushRowsToAlternateSides(loosened, stage);
            Consider(scale * LoosenedScale, loosened);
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

    /// <summary>
    /// 最大化した窓どうしや、続けて開いて少しずつずれた窓のように、ほぼ同じ場所に重なった窓の組。番号が同じなら同じ組、-1 はどの組でもない。
    /// </summary>
    private static int[] FindPiles(List<ScatterItem> items, Func<int, (int Width, int Height)> size)
    {
        bool IsPiledOn(int i, int j)
        {
            var apart = Math.Max(Math.Abs(items[i].CenterX - items[j].CenterX), Math.Abs(items[i].CenterY - items[j].CenterY));
            return apart < SamePlace || (apart < CascadeStep && size(i) == size(j));
        }

        var piles = Enumerable.Repeat(-1, items.Count).ToArray();
        for (var i = 0; i < items.Count; i++)
        {
            if (piles[i] >= 0) continue;
            var members = new List<int> { i };
            for (var k = 0; k < members.Count; k++)
            {
                members.AddRange(Enumerable.Range(0, items.Count).Where(j => piles[j] < 0 && !members.Contains(j) && IsPiledOn(members[k], j)));
            }
            if (members.Count < 2) continue;
            foreach (var j in members) piles[j] = i;
        }
        return piles;
    }

    /// <summary>重なった窓は元の位置から並びを決められないので、順に左上から右下へ割り振る。</summary>
    private static ScatterItem[] SeparatePiles(List<ScatterItem> items, int[] piles)
    {
        var targets = items.ToArray();
        foreach (var pile in Members(piles))
        {
            for (var k = 0; k < pile.Count; k++)
            {
                var item = items[pile[k]];
                var shift = k / (double)(pile.Count - 1) - 0.5;
                targets[pile[k]] = new ScatterItem(
                    item.CenterX + shift * 0.02,
                    item.CenterY + shift * 0.02,
                    Math.Clamp((item.SpotX ?? 0.5) + shift, 0, 1),
                    Math.Clamp((item.SpotY ?? 0.5) + shift, 0, 1));
            }
        }
        return targets;
    }

    private static List<List<int>> Members(int[] piles) =>
        Enumerable.Range(0, piles.Length).Where(i => piles[i] >= 0).GroupBy(i => piles[i]).Select(g => g.ToList()).ToList();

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

    /// <summary>各カードを寄せる先（0〜1）。重なっていた窓は、段ごとに左詰め・両端まで広げる・右詰めと変え、列ごとに上下へずらす。</summary>
    private static (double X, double Y)[] SpotsFor(Box[] boxes, List<ScatterItem> items, int[] piles, Stage stage)
    {
        var columns = Depths(boxes, b => b.X, (a, b) => a.Right <= b.X && a.SharesRowWith(b));
        var columnsAfter = Depths(boxes, b => -b.X, (a, b) => b.Right <= a.X && a.SharesRowWith(b));
        var rows = Depths(boxes, b => b.Y, (a, b) => a.Bottom <= b.Y && a.SharesColumnWith(b));
        var spots = new (double X, double Y)[boxes.Length];
        for (var i = 0; i < boxes.Length; i++)
        {
            var box = boxes[i];
            if (piles[i] < 0)
            {
                spots[i] = (
                    items[i].SpotX ?? box.X / Math.Max(1, stage.W - box.W),
                    items[i].SpotY ?? box.Y / Math.Max(1, stage.H - box.H));
                continue;
            }
            var spread = columns[i] / (double)Math.Max(1, columns[i] + columnsAfter[i]);
            var isLowest = !boxes.Any(b => b.Y >= box.Bottom && b.SharesColumnWith(box));
            spots[i] = (
                Around(items[i].SpotX, (rows[i] % 4) switch { 0 => 0, 2 => 1, _ => spread }),
                Around(items[i].SpotY, columns[i] % 2 == 1 ? 1 : rows[i] > 0 && isLowest ? 0.5 : 0));
        }
        return spots;
    }

    /// <summary>互い違いの位置を、元の位置が分かる窓ではその周りに、分からない窓（作業領域いっぱい）では余白全体に取る。</summary>
    private static double Around(double? spot, double pattern) =>
        spot is { } s ? Math.Clamp(s + (pattern - 0.5) * PileSpread, 0, 1) : pattern;

    private static Box[] Shrink(Box[] boxes, Func<int, (int Width, int Height)> size) =>
        boxes.Select((b, i) =>
        {
            var (w, h) = size(i);
            return new Box(b.CenterX - w / 2.0, b.CenterY - h / 2.0, w, h);
        }).ToArray();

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

    /// <summary>隣り合うカードの上下左右の端がどれもほぼそろい、格子や一列に見えるか。</summary>
    private static bool IsStraight(Box[] boxes) => boxes.Length > 1 && !boxes.Any(a => boxes.Any(b =>
        (a.SharesRowWith(b) && Math.Abs(a.Y - b.Y) >= a.H * StaggerRatio) ||
        (a.SharesColumnWith(b) && Math.Abs(a.X - b.X) >= a.W * StaggerRatio)));

    /// <summary>1 段おきに、右の余白の半分だけ右へずらす。</summary>
    private static void StaggerRows(Box[] boxes, Stage stage)
    {
        var rows = Depths(boxes, b => b.Y, (a, b) => a.Bottom <= b.Y && a.SharesColumnWith(b));
        foreach (var i in Enumerable.Range(0, boxes.Length).Where(i => rows[i] % 2 == 1).OrderByDescending(i => boxes[i].X))
        {
            var room = FreeMoveX(boxes, i, stage.W - boxes[i].Right, stage);
            boxes[i] = boxes[i] with { X = boxes[i].X + room / 2 };
        }
    }

    /// <summary>1 段おきに、左端と右端へ寄せる。</summary>
    private static void PushRowsToAlternateSides(Box[] boxes, Stage stage)
    {
        var rows = Depths(boxes, b => b.Y, (a, b) => a.Bottom <= b.Y && a.SharesColumnWith(b));
        foreach (var i in Enumerable.Range(0, boxes.Length).Where(i => rows[i] % 2 == 0).OrderBy(i => boxes[i].X))
        {
            boxes[i] = boxes[i] with { X = boxes[i].X + FreeMoveX(boxes, i, -boxes[i].X, stage) };
        }
        foreach (var i in Enumerable.Range(0, boxes.Length).Where(i => rows[i] % 2 == 1).OrderByDescending(i => boxes[i].X))
        {
            boxes[i] = boxes[i] with { X = boxes[i].X + FreeMoveX(boxes, i, stage.W - boxes[i].Right, stage) };
        }
    }

    /// <summary>1 列おきに、上下の余白の半分だけ上と下へずらす。</summary>
    private static void StaggerColumns(Box[] boxes, Stage stage)
    {
        var columns = Depths(boxes, b => b.X, (a, b) => a.Right <= b.X && a.SharesRowWith(b));
        foreach (var i in Enumerable.Range(0, boxes.Length).Where(i => columns[i] % 2 == 0).OrderBy(i => boxes[i].Y))
        {
            boxes[i] = boxes[i] with { Y = boxes[i].Y + FreeMoveY(boxes, i, -boxes[i].Y, stage) / 2 };
        }
        foreach (var i in Enumerable.Range(0, boxes.Length).Where(i => columns[i] % 2 == 1).OrderByDescending(i => boxes[i].Y))
        {
            boxes[i] = boxes[i] with { Y = boxes[i].Y + FreeMoveY(boxes, i, stage.H - boxes[i].Bottom, stage) / 2 };
        }
    }

    /// <summary>重なっていた同じ大きさの窓が左上から順に読めないとき、枠を交換して順にそろえる。</summary>
    private static void SortPilesInReadingOrder(Box[] boxes, int[] piles)
    {
        foreach (var pile in Members(piles))
        {
            foreach (var same in pile.GroupBy(i => (boxes[i].W, boxes[i].H)).Select(g => g.ToList()))
            {
                if (!same.Any(a => same.Any(b => a < b && ReadsBackwards(boxes[a], boxes[b])))) continue;
                var slots = InReadingOrder(same.Select(i => boxes[i]));
                for (var k = 0; k < same.Count; k++) boxes[same[k]] = slots[k];
            }
        }
    }

    private static bool ReadsBackwards(Box first, Box second) =>
        second.Bottom <= first.Y || (second.Right <= first.X && Math.Abs(second.Y - first.Y) < first.H / 4);

    /// <summary>後から読むべき枠を飛ばしながら、上にある枠から順に取り出す。</summary>
    private static List<Box> InReadingOrder(IEnumerable<Box> boxes)
    {
        var rest = boxes.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();
        var sorted = new List<Box>();
        while (rest.Count > 0)
        {
            var next = Math.Max(0, rest.FindIndex(b => !rest.Any(other => ReadsBackwards(b, other))));
            sorted.Add(rest[next]);
            rest.RemoveAt(next);
        }
        return sorted;
    }

    private static double Cost(Box[] boxes, List<ScatterItem> items, int[] piles, Stage stage)
    {
        double distance = 0;
        var aligned = 0;
        for (var i = 0; i < boxes.Length; i++)
        {
            var a = boxes[i];
            if (piles[i] < 0 || items[i].SpotX is not null || items[i].SpotY is not null)
            {
                var dx = (a.X - (items[i].SpotX ?? 0.5) * (stage.W - a.W)) / stage.W;
                var dy = (a.Y - (items[i].SpotY ?? 0.5) * (stage.H - a.H)) / stage.H;
                distance += dx * dx + dy * dy;
            }
            for (var j = i + 1; j < boxes.Length; j++)
            {
                var b = boxes[j];
                if (Math.Abs(a.CenterX - b.CenterX) < stage.W * SamePlace || Math.Abs(a.CenterY - b.CenterY) < stage.H * SamePlace) aligned++;
            }
        }
        var pairs = Math.Max(1, boxes.Length * (boxes.Length - 1) / 2);
        return Math.Sqrt(distance / boxes.Length) + 0.06 * aligned / pairs + (IsStraight(boxes) ? StraightPenalty : 0);
    }
}
