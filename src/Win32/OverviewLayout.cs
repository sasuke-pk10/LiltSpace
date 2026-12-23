namespace LiltSpace.Win32;

public readonly record struct LayoutRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;

    public bool Contains(int px, int py) =>
        px >= X && px < X + Width && py >= Y && py < Y + Height;
}

public sealed record WindowCardInfo(
    long Hwnd,
    string Title,
    string ProcessName,
    int Width,
    int Height,
    PixelRect? ScreenRect = null,
    bool IsFocused = false,
    bool IsMinimized = false,
    bool IsMaximized = false);

public sealed record SpaceCardInfo(
    int SpaceId,
    int Index,
    int WindowCount,
    bool IsActive,
    long FrontWindowHwnd = 0,
    IReadOnlyList<long>? WindowHandles = null,
    IReadOnlyList<(long Hwnd, PixelRect Rect)>? WindowRects = null);

public sealed record OverviewState(
    MonitorInfo Monitor,
    IReadOnlyList<SpaceCardInfo> Spaces,
    IReadOnlyList<WindowCardInfo> Windows,
    bool CanAddSpace = true,
    bool CanRemoveActiveSpace = false,
    bool HasLeftMonitor = false,
    bool HasRightMonitor = false,
    int MonitorNumber = 1,
    int TotalMonitors = 1,
    string? WarningMessage = null,
    string OverviewShortcut = "Ctrl+Alt+↑");

public sealed record SpaceCardLayout(
    int SpaceId,
    int Index,
    int WindowCount,
    bool IsActive,
    LayoutRect Rect,
    LayoutRect PreviewRect,
    LayoutRect? CloseRect,
    long FrontWindowHwnd = 0,
    IReadOnlyList<long>? WindowHandles = null,
    IReadOnlyList<(long Hwnd, PixelRect Rect)>? WindowRects = null);

public sealed record WindowCardLayout(
    long Hwnd,
    string Title,
    string ProcessName,
    LayoutRect CardRect,
    LayoutRect HeaderRect,
    LayoutRect ThumbRect,
    LayoutRect TitleRect,
    LayoutRect? MoveLeftRect,
    LayoutRect? MoveRightRect,
    int MoveLeftSpaceNumber = 0,
    int MoveRightSpaceNumber = 0,
    bool IsFocused = false,
    bool IsMinimized = false);

public sealed record OverviewLayout(
    int Width,
    int Height,
    double DpiScale,
    LayoutRect TopBarRect,
    LayoutRect CloseOverlayRect,
    LayoutRect? PrevPageRect,
    LayoutRect? NextPageRect,
    int HiddenLeftCount,
    int HiddenRightCount,
    int FirstVisibleSpaceIndex,
    int SpaceCardGap,
    IReadOnlyList<SpaceCardLayout> SpaceCards,
    LayoutRect? AddSpaceRect,
    LayoutRect StageRect,
    LayoutRect? WarningRect,
    LayoutRect? StageHeaderRect,
    LayoutRect? OverflowBannerRect,
    int OverflowCount,
    IReadOnlyList<WindowCardLayout> WindowCards,
    LayoutRect HintRect);

public readonly record struct HitTarget(string Kind, long Value = 0);

public readonly record struct WindowDropTarget(
    string Kind, // "none", "space", "add_space"
    int SpaceId = 0,
    int SpaceIndex = -1,
    bool IsStageDrop = false);

/// <summary>
/// スペース一覧（Spaces Overview / Mission Control）の純粋レイアウト計算・ヒットテスト・
/// スペースカードスライド補間目標計算（Python v1.4.1 mission_control_layout.py 完全準拠）。
/// </summary>
public static class OverviewLayoutCalculator
{
    public const int MaxRenderedWindows = 12;

    private static int S(double px, double scale) => (int)Math.Round(px * scale);

    public static OverviewLayout Compute(OverviewState state)
    {
        var wa = state.Monitor.WorkArea;
        var w = Math.Max(640, wa.Width);
        var h = Math.Max(480, wa.Height);
        var rawScale = Math.Clamp(state.Monitor.DpiScale, 0.75, 4.0);
        var scale = Math.Min(rawScale, Math.Min(w / 640.0, h / 480.0));

        // 1. 上部スペースバー
        var barH = (int)Math.Round(Math.Min(h * 0.24, Math.Max(118 * scale, Math.Min(152 * scale, h * 0.16))));
        var topBar = new LayoutRect(0, 0, w, barH);

        // 右上 × 閉じるボタン
        var closeBtnSz = Math.Max(24, S(34, scale));
        var closeRightMargin = Math.Max(12, S(20, scale));
        var closeOverlayRect = new LayoutRect(
            w - closeRightMargin - closeBtnSz,
            (barH - closeBtnSz) / 2,
            closeBtnSz,
            closeBtnSz);

        // 2. スペースカード列＋ページ送り＋「+」追加ボタン
        var spaces = state.Spaces;
        var totalSpaces = spaces.Count;
        var activeIdx = 0;
        for (var i = 0; i < totalSpaces; i++)
        {
            if (spaces[i].IsActive) { activeIdx = i; break; }
        }

        var leftBound = Math.Max(20, S(28, scale));
        var rightBound = closeOverlayRect.X - Math.Max(12, S(16, scale));
        var availW = Math.Max(180, rightBound - leftBound);

        var cardH = Math.Max(S(78, scale), barH - S(30, scale));
        var cardY = Math.Max(6, (barH - cardH) / 2);
        var maxCardW = Math.Max(100, S(176, scale));
        var minCardW = Math.Max(64, S(122, scale));
        var gap = Math.Max(8, S(14, scale));
        var addW = Math.Max(44, S(62, scale));
        var pageW = Math.Max(36, S(50, scale));
        var pageH = Math.Min(cardH, Math.Max(30, S(44, scale)));
        var pageGap = Math.Max(6, S(10, scale));

        int firstVisible = 0;
        int visibleCount = totalSpaces;
        int hiddenLeft = 0;
        int hiddenRight = 0;
        int cardW;

        var fullMinNeeded = totalSpaces * minCardW + Math.Max(0, totalSpaces - 1) * gap + gap + addW;
        if (fullMinNeeded <= availW || totalSpaces <= 1)
        {
            // 1 ページに全収容可能
            var maxUsable = Math.Max(40, availW - addW - gap - Math.Max(0, totalSpaces - 1) * gap);
            cardW = Math.Clamp(totalSpaces > 0 ? maxUsable / totalSpaces : maxCardW, Math.Min(40, minCardW), maxCardW);
            if (totalSpaces > 1 && totalSpaces * cardW + (totalSpaces - 1) * gap + gap + addW > availW)
            {
                gap = Math.Max(6, S(8, scale));
                addW = Math.Max(38, S(44, scale));
                cardW = Math.Max(40, (availW - addW - gap - (totalSpaces - 1) * gap) / totalSpaces);
            }
        }
        else
        {
            // ページ送り有効（アクティブ中心に表示ウィンドウを切る）
            gap = Math.Max(8, S(10, scale));
            var reservePages = (pageW + pageGap) * 2;
            var cardArea = Math.Max(minCardW, availW - addW - gap - reservePages);
            visibleCount = Math.Max(1, Math.Min(totalSpaces, (cardArea + gap) / (minCardW + gap)));
            firstVisible = Math.Clamp(activeIdx - visibleCount / 2, 0, Math.Max(0, totalSpaces - visibleCount));
            hiddenLeft = firstVisible;
            hiddenRight = Math.Max(0, totalSpaces - (firstVisible + visibleCount));

            var actualPagesW = (hiddenLeft > 0 ? pageW + pageGap : 0) + (hiddenRight > 0 ? pageW + pageGap : 0);
            var usable = Math.Max(minCardW, availW - addW - gap - actualPagesW - Math.Max(0, visibleCount - 1) * gap);
            cardW = Math.Clamp(usable / Math.Max(1, visibleCount), 40, maxCardW);
        }

        var rowCardsW = visibleCount * cardW + Math.Max(0, visibleCount - 1) * gap;
        var rowTotalW = rowCardsW
                        + (hiddenLeft > 0 ? pageW + pageGap : 0)
                        + (hiddenRight > 0 ? pageW + pageGap : 0)
                        + (state.CanAddSpace ? gap + addW : 0);
        var startX = Math.Clamp((w - rowTotalW) / 2, leftBound, Math.Max(leftBound, rightBound - rowTotalW));

        var cursorX = startX;
        LayoutRect? prevPageRect = null;
        if (hiddenLeft > 0)
        {
            prevPageRect = new LayoutRect(cursorX, cardY + (cardH - pageH) / 2, pageW, pageH);
            cursorX += pageW + pageGap;
        }

        var rmSize = Math.Min(S(18, scale), Math.Max(15, cardH / 4));
        var rmInset = Math.Max(4, S(5, scale));
        var spaceLayouts = new List<SpaceCardLayout>(visibleCount);
        for (var i = 0; i < visibleCount; i++)
        {
            var sp = spaces[firstVisible + i];
            var rect = new LayoutRect(cursorX, cardY, cardW, cardH);
            var labelH = Math.Max(18, S(22, scale));
            var previewRect = new LayoutRect(
                rect.X + Math.Max(4, S(5, scale)),
                rect.Y + Math.Max(4, S(5, scale)),
                Math.Max(8, rect.Width - Math.Max(8, S(10, scale))),
                Math.Max(8, rect.Height - labelH - Math.Max(6, S(8, scale))));
            LayoutRect? closeRect = totalSpaces > 1
                ? new LayoutRect(rect.Right - rmSize - rmInset, rect.Y + rmInset, rmSize, rmSize)
                : null;
            spaceLayouts.Add(new SpaceCardLayout(
                sp.SpaceId,
                sp.Index,
                sp.WindowCount,
                sp.IsActive,
                rect,
                previewRect,
                closeRect,
                sp.FrontWindowHwnd,
                sp.WindowHandles,
                sp.WindowRects));
            cursorX += cardW + gap;
        }

        LayoutRect? nextPageRect = null;
        if (hiddenRight > 0)
        {
            cursorX = cursorX - gap + pageGap;
            nextPageRect = new LayoutRect(cursorX, cardY + (cardH - pageH) / 2, pageW, pageH);
            cursorX += pageW + gap;
        }

        LayoutRect? addSpaceRect = state.CanAddSpace
            ? new LayoutRect(cursorX, cardY, addW, cardH)
            : null;

        // 3. 下部ヒント帯とステージ領域
        var hintH = (int)Math.Round(Math.Min(h * 0.12, 44 * scale));
        var hintRect = new LayoutRect(0, h - hintH, w, hintH);

        var padX = Math.Max(S(28, scale), (int)Math.Round(w * 0.045));
        var padY = Math.Clamp((int)Math.Round(h * 0.03), S(14, scale), S(26, scale));
        var stageTop = topBar.Bottom + padY;
        var stageH = Math.Max(100, hintRect.Y - padY - stageTop);
        var stageRect = new LayoutRect(padX, stageTop, Math.Max(160, w - padX * 2), stageH);

        var curTop = stageRect.Y;
        LayoutRect? warningRect = null;
        if (!string.IsNullOrWhiteSpace(state.WarningMessage))
        {
            var warnH = Math.Min(S(34, scale), Math.Max(24, stageRect.Height / 6));
            warningRect = new LayoutRect(stageRect.X, curTop, stageRect.Width, warnH);
            curTop += warnH + Math.Max(8, S(10, scale));
        }

        var renderedWindows = state.Windows.Take(MaxRenderedWindows).ToList();
        var overflowCount = Math.Max(0, state.Windows.Count - renderedWindows.Count);

        var overflowH = overflowCount > 0 ? Math.Max(24, S(28, scale)) : 0;
        var overflowGap = overflowCount > 0 ? Math.Max(8, S(10, scale)) : 0;
        var gridBottom = stageRect.Bottom - overflowH - overflowGap;

        var headerH = S(28, scale);
        var headerGap = S(14, scale);
        LayoutRect? stageHeaderRect = null;
        if (gridBottom - curTop >= headerH + headerGap + S(120, scale))
        {
            stageHeaderRect = new LayoutRect(stageRect.X, curTop, stageRect.Width, headerH);
            curTop += headerH + headerGap;
        }

        var gridAvailH = Math.Max(24, gridBottom - curTop);

        // 4. ウィンドウカード配置（枚数と各ウィンドウの実サイズ・最大化／全画面状態に比例する行パッキング）
        var windowLayouts = new List<WindowCardLayout>(renderedWindows.Count);
        var hasPrevSpace = activeIdx > 0;
        var hasNextSpace = activeIdx >= 0 && activeIdx < totalSpaces - 1;
        var prevSpaceNum = activeIdx;     // 1-based: (activeIdx - 1) + 1
        var nextSpaceNum = activeIdx + 2; // 1-based: (activeIdx + 1) + 1

        if (renderedWindows.Count > 0)
        {
            var n = renderedWindows.Count;
            var wGap = Math.Clamp(S(n <= 2 ? 22 : (n <= 6 ? 18 : 14), scale), 6, Math.Max(6, stageRect.Width / 24));
            var hGap = Math.Clamp(S(n <= 4 ? 18 : 14, scale), 6, Math.Max(6, gridAvailH / 18));
            var thumbPadX = Math.Max(4, S(8, scale));
            var thumbPadTop = Math.Max(3, S(6, scale));
            var thumbPadBot = Math.Max(4, S(8, scale));
            var cardHeaderH = Math.Clamp(S(30, scale), 22, Math.Max(22, Math.Min(S(44, scale), Math.Max(22, gridAvailH / 5))));
            var chromeW = thumbPadX * 2;
            var chromeH = cardHeaderH + thumbPadTop + thumbPadBot;

            // 各ウィンドウの実サイズ・最大化／全画面状態から論理サイズを算出
            var baseW = new double[n];
            var baseH = new double[n];
            double maxBaseW = 1.0;
            for (var i = 0; i < n; i++)
            {
                (baseW[i], baseH[i]) = ComputeLogicalWindowSize(renderedWindows[i], w, h);
                if (baseW[i] > maxBaseW) maxBaseW = baseW[i];
            }
            // 小窓が 1 行へ過密に集まるのを防ぐため、カード枠・余白分を加味した緩和重みも候補に含める
            var softWeights = new double[n];
            var cardOverheadWeight = (wGap + chromeW) * 2.0;
            for (var i = 0; i < n; i++)
            {
                softWeights[i] = Math.Max(baseW[i], maxBaseW * 0.35) + cardOverheadWeight;
            }

            // 1〜4 行の候補から、重なり・はみ出しなしで最大共通スケール（最大充填）になる行分割を選択
            var maxRows = Math.Min(4, n);
            var maxCommonScale = n == 1 ? 0.72 : 0.68;
            List<int[]> bestRows = [];
            double bestScale = 0;
            double bestScore = -1;
            int bestMinCardW = 1, bestMinCardH = 1;
            int bestChromeW = chromeW, bestChromeH = chromeH;

            var desiredMinW = Math.Min(S(150, scale), Math.Max(chromeW + 24, stageRect.Width / 7));
            var desiredMinH = Math.Min(S(110, scale), Math.Max(chromeH + 24, gridAvailH / 5));

            void EvaluatePartition(List<int[]> partition)
            {
                var rowCount = partition.Count;
                var maxColsInRow = partition.Max(r => r.Length);
                var maxSlotW = Math.Max(1, (stageRect.Width - Math.Max(0, maxColsInRow - 1) * wGap) / Math.Max(1, maxColsInRow));
                var maxSlotH = Math.Max(1, (gridAvailH - Math.Max(0, rowCount - 1) * hGap) / Math.Max(1, rowCount));
                var effChromeW = Math.Min(chromeW, Math.Max(0, maxSlotW - 12));
                var effChromeH = Math.Min(chromeH, Math.Max(0, maxSlotH - 12));
                var minWinCardW = Math.Min(desiredMinW, maxSlotW);
                var minWinCardH = Math.Min(desiredMinH, maxSlotH);

                var k = SolveMaxScale(partition, baseW, baseH, stageRect.Width, gridAvailH, wGap, hGap, effChromeW, effChromeH, minWinCardW, minWinCardH, maxCommonScale);
                if (k <= 0) return;

                double totalArea = 0;
                foreach (var row in partition)
                {
                    foreach (var idx in row)
                    {
                        var cw = Math.Max(minWinCardW, (int)Math.Round(baseW[idx] * k) + effChromeW);
                        var ch = Math.Max(minWinCardH, (int)Math.Round(baseH[idx] * k) + effChromeH);
                        totalArea += (double)cw * ch;
                    }
                }
                var score = k * 1_000_000.0 + totalArea * 0.001;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestRows = partition;
                    bestScale = k;
                    bestMinCardW = minWinCardW;
                    bestMinCardH = minWinCardH;
                    bestChromeW = effChromeW;
                    bestChromeH = effChromeH;
                }
            }

            for (var rowCount = 1; rowCount <= maxRows; rowCount++)
            {
                EvaluatePartition(PartitionRowsBalanced(baseW, rowCount));
                if (rowCount > 1 && n > rowCount)
                {
                    EvaluatePartition(PartitionRowsBalanced(softWeights, rowCount));
                }
            }

            var cardWidths = new int[n];
            var cardHeights = new int[n];
            int[] rowWidths;
            int[] rowHeights;

            if (bestRows.Count == 0)
            {
                // 極小解像度でも StageRect からはみ出さない厳密均等グリッドへフォールバック
                var cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n)));
                var rowsCnt = Math.Max(1, (int)Math.Ceiling((double)n / cols));
                bestRows = new List<int[]>(rowsCnt);
                for (var r = 0; r < rowsCnt; r++)
                {
                    var start = r * cols;
                    var len = Math.Min(cols, n - start);
                    var slice = new int[len];
                    for (var c = 0; c < len; c++) slice[c] = start + c;
                    bestRows.Add(slice);
                }
                var cellW = Math.Max(1, (stageRect.Width - Math.Max(0, cols - 1) * wGap) / cols);
                var cellH = Math.Max(1, (gridAvailH - Math.Max(0, rowsCnt - 1) * hGap) / rowsCnt);
                rowWidths = new int[bestRows.Count];
                rowHeights = new int[bestRows.Count];
                for (var r = 0; r < bestRows.Count; r++)
                {
                    var row = bestRows[r];
                    foreach (var idx in row)
                    {
                        cardWidths[idx] = cellW;
                        cardHeights[idx] = cellH;
                    }
                    rowWidths[r] = row.Length * cellW + Math.Max(0, row.Length - 1) * wGap;
                    rowHeights[r] = cellH;
                }
            }
            else
            {
                rowWidths = new int[bestRows.Count];
                rowHeights = new int[bestRows.Count];
                for (var r = 0; r < bestRows.Count; r++)
                {
                    var row = bestRows[r];
                    var rw = Math.Max(0, row.Length - 1) * wGap;
                    var rh = 0;
                    foreach (var idx in row)
                    {
                        var cw = Math.Max(bestMinCardW, (int)Math.Round(baseW[idx] * bestScale) + bestChromeW);
                        var ch = Math.Max(bestMinCardH, (int)Math.Round(baseH[idx] * bestScale) + bestChromeH);
                        cardWidths[idx] = cw;
                        cardHeights[idx] = ch;
                        rw += cw;
                        if (ch > rh) rh = ch;
                    }
                    rowWidths[r] = rw;
                    rowHeights[r] = rh;
                }
            }

            var totalGridH = rowHeights.Sum() + Math.Max(0, bestRows.Count - 1) * hGap;
            var gridTop = curTop + Math.Max(0, (gridAvailH - totalGridH) / 2);

            var minCardLeft = int.MaxValue;
            var maxCardRight = int.MinValue;
            var curRowY = gridTop;
            var cardPlacements = new (int X, int Y, int W, int H)[n];
            for (var r = 0; r < bestRows.Count; r++)
            {
                var row = bestRows[r];
                var rowLeft = stageRect.X + Math.Max(0, (stageRect.Width - rowWidths[r]) / 2);
                var cx = rowLeft;
                foreach (var idx in row)
                {
                    var cw = cardWidths[idx];
                    var ch = cardHeights[idx];
                    var cy = curRowY + (rowHeights[r] - ch) / 2;
                    cardPlacements[idx] = (cx, cy, cw, ch);
                    if (cx < minCardLeft) minCardLeft = cx;
                    if (cx + cw > maxCardRight) maxCardRight = cx + cw;
                    cx += cw + wGap;
                }
                curRowY += rowHeights[r] + hGap;
            }

            // ステージ見出しを配置されたカード群の左端に揃えつつ、単一小窓でも見出し文字が途切れないよう右端まで幅を確保する
            if (stageHeaderRect is { } sh && minCardLeft < maxCardRight)
            {
                stageHeaderRect = new LayoutRect(minCardLeft, sh.Y, Math.Max(0, stageRect.Right - minCardLeft), sh.Height);
            }

            for (var i = 0; i < n; i++)
            {
                var (cx, cy, wcW, wcH) = cardPlacements[i];
                var cardPadX = Math.Min(thumbPadX, Math.Max(2, wcW / 12));
                var effHeaderH = wcH >= 64
                    ? Math.Min(cardHeaderH, Math.Max(16, wcH / 4))
                    : Math.Min(cardHeaderH, Math.Max(14, wcH / 3));
                var remH = Math.Max(0, wcH - effHeaderH);
                var cardPadTop = Math.Min(thumbPadTop, Math.Max(1, remH / 10));
                var cardPadBot = Math.Min(thumbPadBot, Math.Max(2, remH / 8));
                var pillH = Math.Min(S(24, scale), Math.Max(14, effHeaderH - 6));
                var pillGap = Math.Max(4, S(5, scale));

                var cardRect = new LayoutRect(cx, cy, wcW, wcH);
                var cardHeaderRect = new LayoutRect(cx, cy, wcW, effHeaderH);

                var innerW = Math.Max(0, wcW - cardPadX * 2);
                var pillCount = (hasPrevSpace ? 1 : 0) + (hasNextSpace ? 1 : 0);
                var minTitleW = Math.Min(S(48, scale), innerW / 2);
                var availForPills = Math.Max(0, innerW - minTitleW);
                var minPillW = Math.Max(16, S(18, scale));

                var btnRightX = cx + wcW - cardPadX;
                var btnY = cy + Math.Max(0, (effHeaderH - pillH) / 2);
                LayoutRect? moveRightRect = null;
                LayoutRect? moveLeftRect = null;
                if (pillCount > 0 && availForPills >= pillCount * (minPillW + pillGap))
                {
                    var desiredPillW = wcW >= S(240, scale) ? Math.Max(34, S(44, scale)) : Math.Max(22, S(26, scale));
                    var effPillW = Math.Min(desiredPillW, (availForPills - pillCount * pillGap) / pillCount);
                    if (hasNextSpace)
                    {
                        moveRightRect = new LayoutRect(btnRightX - effPillW, btnY, effPillW, pillH);
                        btnRightX = moveRightRect.Value.X - pillGap;
                    }
                    if (hasPrevSpace)
                    {
                        moveLeftRect = new LayoutRect(btnRightX - effPillW, btnY, effPillW, pillH);
                        btnRightX = moveLeftRect.Value.X - pillGap;
                    }
                }

                var titleRect = new LayoutRect(
                    cx + cardPadX,
                    cy,
                    Math.Max(0, btnRightX - (cx + cardPadX)),
                    effHeaderH);

                var thumbRect = new LayoutRect(
                    cx + cardPadX,
                    cy + effHeaderH + cardPadTop,
                    Math.Max(1, wcW - cardPadX * 2),
                    Math.Max(1, wcH - effHeaderH - cardPadTop - cardPadBot));

                var win = renderedWindows[i];
                windowLayouts.Add(new WindowCardLayout(
                    win.Hwnd,
                    win.Title,
                    win.ProcessName,
                    cardRect,
                    cardHeaderRect,
                    thumbRect,
                    titleRect,
                    moveLeftRect,
                    moveRightRect,
                    hasPrevSpace ? prevSpaceNum : 0,
                    hasNextSpace ? nextSpaceNum : 0,
                    win.IsFocused,
                    win.IsMinimized));
            }
        }

        LayoutRect? overflowBannerRect = overflowCount > 0
            ? new LayoutRect(stageRect.X, stageRect.Bottom - overflowH, stageRect.Width, overflowH)
            : null;

        return new OverviewLayout(
            w,
            h,
            scale,
            topBar,
            closeOverlayRect,
            prevPageRect,
            nextPageRect,
            hiddenLeft,
            hiddenRight,
            firstVisible,
            gap,
            spaceLayouts,
            addSpaceRect,
            stageRect,
            warningRect,
            stageHeaderRect,
            overflowBannerRect,
            overflowCount,
            windowLayouts,
            hintRect);
    }

    private static (double W, double H) ComputeLogicalWindowSize(WindowCardInfo win, int waW, int waH)
    {
        var isMax = win.IsMaximized || (!win.IsMinimized && win.Width >= waW - 8 && win.Height >= waH - 8);
        if (isMax)
        {
            return (waW, waH);
        }

        var minW = Math.Min(waW * 0.24, waH * 0.38);
        var minH = Math.Min(waH * 0.24, waW * 0.38);
        var rw = win.Width > 0 ? Math.Clamp(win.Width, minW, waW) : waW * 0.55;
        var rh = win.Height > 0 ? Math.Clamp(win.Height, minH, waH) : waH * 0.55;

        // 極端な細長・縦長窓はアスペクト比を穏やかに丸めて行配置の崩れを防ぐ
        var aspect = rw / Math.Max(1.0, rh);
        if (aspect > 2.35)
        {
            var area = Math.Sqrt(rw * rh);
            rw = Math.Min(waW, area * Math.Sqrt(2.35));
            rh = Math.Clamp(area / Math.Sqrt(2.35), minH, waH);
        }
        else if (aspect < 0.48)
        {
            var area = Math.Sqrt(rw * rh);
            rw = Math.Clamp(area * Math.Sqrt(0.48), minW, waW);
            rh = Math.Min(waH, area / Math.Sqrt(0.48));
        }

        if (win.IsMinimized)
        {
            rw = Math.Max(minW * 0.85, rw * 0.72);
            rh = Math.Max(minH * 0.85, rh * 0.72);
        }
        return (rw, rh);
    }

    /// <summary>表示順を保ったまま、各行の幅合計の最大値が最小になるよう n 枚のウィンドウを rowCount 行へ最適分割する。</summary>
    private static List<int[]> PartitionRowsBalanced(double[] weights, int rowCount)
    {
        var n = weights.Length;
        rowCount = Math.Clamp(rowCount, 1, n);
        if (rowCount == 1)
        {
            return [Enumerable.Range(0, n).ToArray()];
        }

        var prefix = new double[n + 1];
        for (var i = 0; i < n; i++) prefix[i + 1] = prefix[i] + weights[i];

        var dp = new double[n + 1, rowCount + 1];
        var split = new int[n + 1, rowCount + 1];
        for (var i = 0; i <= n; i++)
        {
            for (var r = 0; r <= rowCount; r++) dp[i, r] = double.PositiveInfinity;
        }
        for (var i = 1; i <= n; i++) dp[i, 1] = prefix[i];

        for (var r = 2; r <= rowCount; r++)
        {
            for (var i = r; i <= n; i++)
            {
                for (var cut = r - 1; cut < i; cut++)
                {
                    var cost = Math.Max(dp[cut, r - 1], prefix[i] - prefix[cut]);
                    if (cost < dp[i, r])
                    {
                        dp[i, r] = cost;
                        split[i, r] = cut;
                    }
                }
            }
        }

        var rows = new List<int[]>(rowCount);
        var cur = n;
        for (var r = rowCount; r >= 2; r--)
        {
            var cut = split[cur, r];
            var slice = new int[cur - cut];
            for (var k = 0; k < slice.Length; k++) slice[k] = cut + k;
            rows.Add(slice);
            cur = cut;
        }
        var first = new int[cur];
        for (var k = 0; k < cur; k++) first[k] = k;
        rows.Add(first);
        rows.Reverse();
        return rows;
    }

    private static double SolveMaxScale(
        List<int[]> rows,
        double[] baseW,
        double[] baseH,
        int availW,
        int availH,
        int wGap,
        int hGap,
        int chromeW,
        int chromeH,
        int minCardW,
        int minCardH,
        double maxScale)
    {
        bool Fits(double k)
        {
            var totalH = Math.Max(0, rows.Count - 1) * hGap;
            foreach (var row in rows)
            {
                var rowW = Math.Max(0, row.Length - 1) * wGap;
                var rowH = 0;
                foreach (var idx in row)
                {
                    var cw = Math.Max(minCardW, (int)Math.Round(baseW[idx] * k) + chromeW);
                    var ch = Math.Max(minCardH, (int)Math.Round(baseH[idx] * k) + chromeH);
                    rowW += cw;
                    if (ch > rowH) rowH = ch;
                }
                if (rowW > availW) return false;
                totalH += rowH;
                if (totalH > availH) return false;
            }
            return true;
        }

        const double minScale = 0.02;
        if (!Fits(minScale)) return 0.0;
        if (Fits(maxScale)) return maxScale;

        var lo = minScale;
        var hi = maxScale;
        for (var iter = 0; iter < 20; iter++)
        {
            var mid = (lo + hi) * 0.5;
            if (Fits(mid)) lo = mid;
            else hi = mid;
        }
        return lo;
    }

    public static LayoutRect FitThumbnailRect(LayoutRect box, int srcW, int srcH)
    {
        if (box.Width <= 0 || box.Height <= 0 || srcW <= 0 || srcH <= 0) return box;
        var scale = Math.Min((double)box.Width / srcW, (double)box.Height / srcH);
        var w = Math.Max(1, Math.Min(box.Width, (int)Math.Round(srcW * scale)));
        var h = Math.Max(1, Math.Min(box.Height, (int)Math.Round(srcH * scale)));
        var x = box.X + (box.Width - w) / 2;
        var y = box.Y + (box.Height - h) / 2;
        return new LayoutRect(x, y, w, h);
    }

    /// <summary>モニター作業領域上のウィンドウ矩形をスペース小窓プレビュー枠内へ投影する。</summary>
    public static LayoutRect ProjectWindowToSpacePreview(PixelRect winRect, PixelRect monitorWorkArea, LayoutRect previewRect)
    {
        if (monitorWorkArea.Width <= 0 || monitorWorkArea.Height <= 0 || previewRect.Width <= 0 || previewRect.Height <= 0)
        {
            return previewRect;
        }
        var rx0 = Math.Clamp((winRect.Left - monitorWorkArea.Left) / (double)monitorWorkArea.Width, 0.0, 1.0);
        var ry0 = Math.Clamp((winRect.Top - monitorWorkArea.Top) / (double)monitorWorkArea.Height, 0.0, 1.0);
        var rx1 = Math.Clamp((winRect.Right - monitorWorkArea.Left) / (double)monitorWorkArea.Width, 0.0, 1.0);
        var ry1 = Math.Clamp((winRect.Bottom - monitorWorkArea.Top) / (double)monitorWorkArea.Height, 0.0, 1.0);

        var x0 = previewRect.X + (int)Math.Round(rx0 * previewRect.Width);
        var y0 = previewRect.Y + (int)Math.Round(ry0 * previewRect.Height);
        var x1 = previewRect.X + (int)Math.Round(rx1 * previewRect.Width);
        var y1 = previewRect.Y + (int)Math.Round(ry1 * previewRect.Height);
        var w = Math.Max(6, Math.Min(previewRect.Right - x0, x1 - x0));
        var h = Math.Max(5, Math.Min(previewRect.Bottom - y0, y1 - y0));
        return new LayoutRect(Math.Clamp(x0, previewRect.X, Math.Max(previewRect.X, previewRect.Right - w)),
                              Math.Clamp(y0, previewRect.Y, Math.Max(previewRect.Y, previewRect.Bottom - h)),
                              w, h);
    }

    /// <summary>
    /// 通常ヒットテスト。visibleCloseSpaceId が一致したスペースカードの × のみ close_space として受付（誤削除防止）。
    /// </summary>
    public static HitTarget HitTest(OverviewLayout layout, int px, int py, int visibleCloseSpaceId = 0)
    {
        if (layout.CloseOverlayRect.Contains(px, py))
        {
            return new HitTarget("close_overlay", 0);
        }
        if (layout.PrevPageRect is { } prev && prev.Contains(px, py))
        {
            return new HitTarget("prev_page", 0);
        }
        if (layout.NextPageRect is { } next && next.Contains(px, py))
        {
            return new HitTarget("next_page", 0);
        }

        foreach (var sp in layout.SpaceCards)
        {
            if (visibleCloseSpaceId != 0 && sp.SpaceId == visibleCloseSpaceId &&
                sp.CloseRect is { } cr && cr.Contains(px, py))
            {
                return new HitTarget("close_space", sp.SpaceId);
            }
            if (sp.Rect.Contains(px, py))
            {
                return new HitTarget("space", sp.SpaceId);
            }
        }

        if (layout.AddSpaceRect is { } addR && addR.Contains(px, py))
        {
            return new HitTarget("add_space", 0);
        }

        foreach (var wc in layout.WindowCards)
        {
            if (wc.MoveLeftRect is { } ml && ml.Contains(px, py))
            {
                return new HitTarget("move_left", wc.Hwnd);
            }
            if (wc.MoveRightRect is { } mr && mr.Contains(px, py))
            {
                return new HitTarget("move_right", wc.Hwnd);
            }
            if (wc.CardRect.Contains(px, py))
            {
                return new HitTarget("window", wc.Hwnd);
            }
        }

        return new HitTarget("background", 0);
    }

    /// <summary>上部バー内のウィンドウドロップ先判定。同モニターではアクティブスペース不可 (allowActive=false)。</summary>
    public static WindowDropTarget HitTestDropTarget(OverviewLayout layout, int px, int py, bool allowActive)
    {
        if (layout.CloseOverlayRect.Contains(px, py))
        {
            return new WindowDropTarget("none");
        }
        foreach (var sp in layout.SpaceCards)
        {
            if (sp.Rect.Contains(px, py))
            {
                if (!allowActive && sp.IsActive) return new WindowDropTarget("none");
                return new WindowDropTarget("space", sp.SpaceId, sp.Index, IsStageDrop: false);
            }
        }
        if (layout.AddSpaceRect is { } addR && addR.Contains(px, py))
        {
            return new WindowDropTarget("add_space");
        }
        return new WindowDropTarget("none");
    }

    /// <summary>
    /// 別モニター領域へのウィンドウドロップ判定（Mac 準拠・v1.3.4）。
    /// ① 閉じるボタン上はキャンセル ② バー上の特定スペース/`+` ③ それ以外の任意領域は表示中スペース（IsStageDrop=true）。
    /// </summary>
    public static WindowDropTarget HitTestCrossMonitorWindowDrop(OverviewLayout layout, int px, int py)
    {
        if (px < 0 || py < 0 || px >= layout.Width || py >= layout.Height)
        {
            return new WindowDropTarget("none");
        }
        if (layout.CloseOverlayRect.Contains(px, py))
        {
            return new WindowDropTarget("none");
        }
        var barHit = HitTestDropTarget(layout, px, py, allowActive: true);
        if (barHit.Kind != "none")
        {
            return barHit;
        }
        var active = layout.SpaceCards.FirstOrDefault(s => s.IsActive);
        if (active is null) return new WindowDropTarget("none");
        return new WindowDropTarget("space", active.SpaceId, active.Index, IsStageDrop: true);
    }

    /// <summary>スペースカードドラッグ時にバー内（ドロップ有効範囲）に収まっているか。</summary>
    public static bool IsInSpaceDragBar(OverviewLayout layout, int px, int py, bool includeAddButton = false)
    {
        if (layout.SpaceCards.Count == 0) return false;
        var padY = Math.Max(20, S(28, layout.DpiScale));
        var padX = Math.Max(18, S(24, layout.DpiScale));
        if (py < layout.TopBarRect.Y - padY || py > layout.TopBarRect.Bottom + padY)
        {
            return false;
        }
        var minX = layout.SpaceCards[0].Rect.X - padX;
        var maxX = (includeAddButton ? (layout.AddSpaceRect?.Right ?? layout.SpaceCards[^1].Rect.Right) : layout.SpaceCards[^1].Rect.Right) + padX;
        return px >= minX && px <= maxX;
    }

    /// <summary>基準（ずらす前）スペースカード列から同モニター内並べ替え先の 0 始まりインデックスを返す（最近接中心・振動防止）。</summary>
    public static int HitTestSpaceReorderTarget(OverviewLayout layout, int px, int py, int fromIndex)
    {
        if (!IsInSpaceDragBar(layout, px, py, includeAddButton: false) || layout.SpaceCards.Count == 0) return -1;
        var cards = layout.SpaceCards;
        var bestIndex = cards[0].Index;
        var bestDist = Math.Abs(px - cards[0].Rect.CenterX);
        for (var i = 1; i < cards.Count; i++)
        {
            var d = Math.Abs(px - cards[i].Rect.CenterX);
            if (d < bestDist)
            {
                bestDist = d;
                bestIndex = cards[i].Index;
            }
        }
        return bestIndex;
    }

    /// <summary>別モニターへのスペース挿入スロット（0..totalSpaces、ページ送りの FirstVisibleSpaceIndex 補正込み）を返す。</summary>
    public static int HitTestSpaceInsertSlot(OverviewLayout layout, int px, int py)
    {
        if (!IsInSpaceDragBar(layout, px, py, includeAddButton: true) || layout.SpaceCards.Count == 0) return -1;
        var cards = layout.SpaceCards;
        for (var i = 0; i < cards.Count; i++)
        {
            if (px < cards[i].Rect.CenterX)
            {
                return cards[i].Index;
            }
        }
        return cards[^1].Index + 1;
    }

    public static int ComputeSpaceInsertSlot(IReadOnlyList<SpaceCardLayout> cards, int cursorX)
    {
        if (cards.Count == 0) return 0;
        for (var i = 0; i < cards.Count; i++)
        {
            if (cursorX < cards[i].Rect.CenterX) return i;
        }
        return cards.Count;
    }

    public static int SlotToReorderTargetIndex(int fromIndex, int slot, int count)
    {
        if (count <= 1) return fromIndex;
        var clampedSlot = Math.Clamp(slot, 0, count);
        var target = clampedSlot > fromIndex ? clampedSlot - 1 : clampedSlot;
        return Math.Clamp(target, 0, count - 1);
    }

    /// <summary>
    /// スペースカードドラッグ中の周囲カードおよび「+」ボタンの目標水平オフセット（px）を計算する。
    /// ページ送りボタン・閉じるボタン・バー端に絶対重ならないようクランプする。
    /// </summary>
    public static (Dictionary<int, double> CardOffsets, double AddOffset, LayoutRect? PocketRect)
        ComputeSpaceDragTargets(
            OverviewLayout layout,
            int draggedFromIndex = -1,
            int reorderTargetIndex = -1,
            bool draggedToOtherMonitor = false,
            int incomingInsertSlot = -1)
    {
        var offsets = new Dictionary<int, double>();
        double addOffset = 0;
        LayoutRect? pocket = null;
        if (layout.SpaceCards.Count == 0) return (offsets, addOffset, pocket);

        var cards = layout.SpaceCards;
        var pitch = cards[0].Rect.Width + layout.SpaceCardGap;
        var minBoundX = layout.PrevPageRect is { } prev ? prev.Right + layout.SpaceCardGap : Math.Max(12, S(16, layout.DpiScale));
        var maxBoundX = layout.NextPageRect is { } next ? next.X - layout.SpaceCardGap : layout.CloseOverlayRect.X - Math.Max(10, S(12, layout.DpiScale));

        // 1. 同一モニター内ドラッグ中
        if (draggedFromIndex >= 0)
        {
            if (draggedToOtherMonitor)
            {
                // 移動元バー: 抜けた隙間を後ろのカードと + で -1 pitch 詰める
                foreach (var c in cards)
                {
                    if (c.Index > draggedFromIndex)
                    {
                        offsets[c.SpaceId] = -pitch;
                    }
                }
                if (layout.HiddenRightCount == 0)
                {
                    addOffset = -pitch;
                }
            }
            else if (reorderTargetIndex >= 0)
            {
                foreach (var c in cards)
                {
                    if (c.Index == draggedFromIndex) continue;
                    if (draggedFromIndex < reorderTargetIndex && c.Index > draggedFromIndex && c.Index <= reorderTargetIndex)
                    {
                        offsets[c.SpaceId] = -pitch;
                    }
                    else if (draggedFromIndex > reorderTargetIndex && c.Index >= reorderTargetIndex && c.Index < draggedFromIndex)
                    {
                        offsets[c.SpaceId] = pitch;
                    }
                }
                var pocketCard = cards.FirstOrDefault(c => c.Index == reorderTargetIndex)
                                 ?? cards.FirstOrDefault(c => c.Index == draggedFromIndex);
                if (pocketCard is not null) pocket = pocketCard.Rect;
            }
            else
            {
                // バー外キャンセル中: 元の位置にポケットを残す
                var orig = cards.FirstOrDefault(c => c.Index == draggedFromIndex);
                if (orig is not null) pocket = orig.Rect;
            }
            return (offsets, addOffset, pocket);
        }

        // 2. 別モニターからの受け入れスロット
        if (incomingInsertSlot >= 0)
        {
            var half = pitch * 0.5;
            var leftSpace = Math.Max(0, cards[0].Rect.X - minBoundX);
            var rightEdge = layout.AddSpaceRect?.Right ?? cards[^1].Rect.Right;
            var rightSpace = Math.Max(0, maxBoundX - rightEdge);

            var shiftLeft = Math.Min(half, leftSpace);
            var shiftRight = Math.Min(half, rightSpace);

            foreach (var c in cards)
            {
                offsets[c.SpaceId] = c.Index < incomingInsertSlot ? -shiftLeft : shiftRight;
            }
            if (layout.HiddenRightCount == 0)
            {
                addOffset = shiftRight;
            }

            // ポケット矩形は左右の開いた隙間に合わせる
            var cardH = cards[0].Rect.Height;
            var cardY = cards[0].Rect.Y;
            var firstAfter = cards.FirstOrDefault(c => c.Index >= incomingInsertSlot);
            var lastBefore = cards.LastOrDefault(c => c.Index < incomingInsertSlot);
            int px0, px1;
            if (lastBefore is not null && firstAfter is not null)
            {
                px0 = (int)Math.Round(lastBefore.Rect.Right - shiftLeft) + layout.SpaceCardGap / 2;
                px1 = (int)Math.Round(firstAfter.Rect.X + shiftRight) - layout.SpaceCardGap / 2;
            }
            else if (firstAfter is not null)
            {
                px1 = (int)Math.Round(firstAfter.Rect.X + shiftRight) - layout.SpaceCardGap / 2;
                px0 = Math.Max(minBoundX, px1 - Math.Max(32, (int)Math.Round(shiftLeft + shiftRight)));
            }
            else
            {
                px0 = (int)Math.Round(cards[^1].Rect.Right - shiftLeft) + layout.SpaceCardGap / 2;
                px1 = Math.Min(maxBoundX, px0 + Math.Max(32, (int)Math.Round(shiftLeft + shiftRight)));
            }
            var pw = Math.Max(20, px1 - px0);
            pocket = new LayoutRect(px0, cardY, pw, cardH);
        }

        return (offsets, addOffset, pocket);
    }

    /// <summary>スペースドラッグゴースト下部のバッジ文言をカード幅に応じて短縮決定する。</summary>
    public static string FitSpaceGhostBadge(int cardWidth, int targetMonitorNumber, bool isCancel, double dpiScale)
    {
        var s = Math.Clamp(dpiScale, 0.75, 4.0);
        if (isCancel)
        {
            if (cardWidth >= S(100, s)) return "キャンセル";
            if (cardWidth >= S(64, s)) return "取消";
            return "";
        }
        if (targetMonitorNumber > 0)
        {
            if (cardWidth >= S(124, s)) return $"→ モニター {targetMonitorNumber}";
            if (cardWidth >= S(74, s)) return $"→ {targetMonitorNumber}";
            if (cardWidth >= S(48, s)) return "→";
        }
        return "";
    }
}

public readonly record struct MiniThumbPlacement(int SpaceId, long Hwnd, PixelRect WindowRect, LayoutRect PreviewRect);

/// <summary>
/// スペース小窓プレビューの前面ウィンドウ優先順序・座標正規化・ミニ DWM サムネイル対象選定の純粋ロジック。
/// </summary>
public static class OverviewPreviewPlanner
{
    public const int DefaultMaxActiveMiniThumbs = 6;
    public const int DefaultMaxInactiveMiniThumbs = 3;
    public const int DefaultMaxTotalMiniThumbs = 18;

    /// <summary>
    /// スペース小窓に投影するウィンドウ矩形リストを整形する。
    /// - FrontWindowHwnd を先頭（描画時は Reverse で最前面）へ必ず配置する。
    /// - 別モニター移動直後などで monitorWorkArea と交差しない矩形は、サイズを保って作業領域中央へ正規化する。
    /// </summary>
    public static List<(long Hwnd, PixelRect Rect)> OrderSpaceWindowRects(
        IReadOnlyList<(long Hwnd, PixelRect Rect)> rawRects,
        long frontHwnd,
        PixelRect monitorWorkArea,
        int maxCount = DefaultMaxActiveMiniThumbs)
    {
        if (rawRects.Count == 0 || maxCount <= 0) return [];
        var ordered = new List<(long Hwnd, PixelRect Rect)>(Math.Min(rawRects.Count, maxCount));

        if (frontHwnd > 0)
        {
            for (var i = 0; i < rawRects.Count; i++)
            {
                if (rawRects[i].Hwnd == frontHwnd)
                {
                    ordered.Add((rawRects[i].Hwnd, NormalizeRectForMonitor(rawRects[i].Rect, monitorWorkArea)));
                    break;
                }
            }
        }

        for (var i = 0; i < rawRects.Count && ordered.Count < maxCount; i++)
        {
            var item = rawRects[i];
            if (item.Hwnd == frontHwnd && ordered.Count > 0 && ordered[0].Hwnd == frontHwnd) continue;
            ordered.Add((item.Hwnd, NormalizeRectForMonitor(item.Rect, monitorWorkArea)));
        }
        return ordered;
    }

    public static PixelRect NormalizeRectForMonitor(PixelRect rect, PixelRect workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return rect;
        // 隣接モニターの最大化ウィンドウが持つ不可視リサイズ枠（約 8px オーバーハング）を交差と誤認しないよう、
        // 一定幅・高さ以上の重なり、またはウィンドウ中心点が作業領域内にある場合だけ同一モニター内とみなす
        var ix = Math.Min(rect.Right, workArea.Right) - Math.Max(rect.Left, workArea.Left);
        var iy = Math.Min(rect.Bottom, workArea.Bottom) - Math.Max(rect.Top, workArea.Top);
        var cx = rect.Left + rect.Width / 2;
        var cy = rect.Top + rect.Height / 2;
        var centerInside = cx >= workArea.Left && cx < workArea.Right && cy >= workArea.Top && cy < workArea.Bottom;
        var minOverlap = Math.Min(24, Math.Min(workArea.Width, workArea.Height));
        if (centerInside || (ix >= minOverlap && iy >= minOverlap))
        {
            return rect;
        }

        var minW = Math.Min(80, workArea.Width);
        var minH = Math.Min(60, workArea.Height);
        var w = Math.Clamp(rect.Width > 0 ? rect.Width : workArea.Width * 3 / 4, minW, workArea.Width);
        var h = Math.Clamp(rect.Height > 0 ? rect.Height : workArea.Height * 3 / 4, minH, workArea.Height);
        var left = workArea.Left + (workArea.Width - w) / 2;
        var top = workArea.Top + (workArea.Height - h) / 2;
        return new PixelRect(left, top, left + w, top + h);
    }

    /// <summary>
    /// アクティブスペースだけでなく、新鮮なデスクトップキャッシュがない非アクティブスペース（未訪問・新規作成直後など）にも
    /// 可視＆非最小化（画面外パーク中含む）のミニ DWM サムネイル対象を背面→前面順で選定する。
    /// </summary>
    public static List<MiniThumbPlacement> SelectMiniThumbCandidates(
        OverviewLayout layout,
        IReadOnlySet<long> liveVisibleNonMinimizedHwnds,
        Func<SpaceCardLayout, bool> hasFreshDesktopThumb,
        int visibleCloseSpaceId,
        WindowDropTarget externalDrop,
        bool suppressAll,
        int maxPerActiveSpace = DefaultMaxActiveMiniThumbs,
        int maxPerInactiveSpace = DefaultMaxInactiveMiniThumbs,
        int maxTotal = DefaultMaxTotalMiniThumbs)
    {
        if (suppressAll || maxTotal <= 0 || liveVisibleNonMinimizedHwnds.Count == 0) return [];

        var result = new List<MiniThumbPlacement>();
        // アクティブスペースを優先し、残り枠を非アクティブスペースへ割り当てる
        var orderedCards = layout.SpaceCards.OrderByDescending(c => c.IsActive).ThenBy(c => c.Index);
        foreach (var sp in orderedCards)
        {
            if (result.Count >= maxTotal) break;
            if (sp.WindowCount == 0 || sp.WindowRects is not { Count: > 0 }) continue;
            if (visibleCloseSpaceId == sp.SpaceId) continue;
            if (externalDrop.Kind == "space" && externalDrop.SpaceId == sp.SpaceId) continue;
            if (hasFreshDesktopThumb(sp)) continue;
            // 前面ウィンドウが最小化・非表示でミニ DWM 対象外の場合は、背面ウィンドウだけで DWM 占有して
            // 前面ウィンドウのキャッシュ描画を消さないよう、個別サムネイル合成フォールバックへ委ねる
            if (sp.FrontWindowHwnd > 0 && !liveVisibleNonMinimizedHwnds.Contains(sp.FrontWindowHwnd)) continue;

            var budget = Math.Min(sp.IsActive ? maxPerActiveSpace : maxPerInactiveSpace, maxTotal - result.Count);
            if (budget <= 0) break;

            var eligible = new List<(long Hwnd, PixelRect Rect)>(budget);
            // FrontWindowHwnd を最優先で選び、結果リストへは背面→前面（FrontWindowHwnd が最後）で追加する
            if (sp.FrontWindowHwnd > 0 && liveVisibleNonMinimizedHwnds.Contains(sp.FrontWindowHwnd))
            {
                var frontEntry = sp.WindowRects.FirstOrDefault(r => r.Hwnd == sp.FrontWindowHwnd);
                if (frontEntry.Hwnd != 0) eligible.Add(frontEntry);
            }
            foreach (var entry in sp.WindowRects)
            {
                if (eligible.Count >= budget) break;
                if (eligible.Any(e => e.Hwnd == entry.Hwnd)) continue;
                if (!liveVisibleNonMinimizedHwnds.Contains(entry.Hwnd)) continue;
                eligible.Add(entry);
            }
            for (var i = eligible.Count - 1; i >= 0; i--)
            {
                result.Add(new MiniThumbPlacement(sp.SpaceId, eligible[i].Hwnd, eligible[i].Rect, sp.PreviewRect));
            }
        }
        return result;
    }
}
