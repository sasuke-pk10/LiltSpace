using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class OverviewPreviewTests
{
    [Fact]
    public void IsUniformlyBlack32Bpp_Detects_AllBlack_Frames_And_Accepts_Rendered_Frames()
    {
        var black = new byte[64 * 64 * 4];
        Assert.True(SpaceSnapshotCache.IsUniformlyBlack32Bpp(black, 64, 64));

        // Alpha だけ 255 で RGB=0 も PrintWindow の黒画面として検出する
        for (var i = 3; i < black.Length; i += 4) black[i] = 255;
        Assert.True(SpaceSnapshotCache.IsUniformlyBlack32Bpp(black, 64, 64));

        // 描画ピクセルが含まれれば有効フレームと判定する
        var painted = new byte[64 * 64 * 4];
        var center = (32 * 64 + 32) * 4;
        painted[center] = 40;
        painted[center + 1] = 80;
        painted[center + 2] = 120;
        painted[center + 3] = 255;
        Assert.False(SpaceSnapshotCache.IsUniformlyBlack32Bpp(painted, 64, 64));

        // 本番の > 4096 ピクセル経路（24x24 サンプリング）も検証する
        var largeBlack = new byte[200 * 100 * 4];
        Assert.True(SpaceSnapshotCache.IsUniformlyBlack32Bpp(largeBlack, 200, 100));
        var largePainted = new byte[200 * 100 * 4];
        for (var y = 40; y < 60; y++)
        {
            for (var x = 80; x < 120; x++)
            {
                var idx = (y * 200 + x) * 4;
                largePainted[idx] = 200;
                largePainted[idx + 3] = 255;
            }
        }
        Assert.False(SpaceSnapshotCache.IsUniformlyBlack32Bpp(largePainted, 200, 100));
    }

    [Fact]
    public void NormalizeRectForMonitor_Normalizes_Maximized_Overhang_And_Handles_Tiny_WorkArea()
    {
        // 左モニター (0..1920) の最大化ウィンドウが持つ 8px 不可視枠オーバーハング (-8,-8,1928,1048) は
        // 右モニター (1920..3840) に移動した直後に 8px だけ重なっても「別モニター座標」とみなして正規化する
        var rightWa = new PixelRect(1920, 0, 3840, 1040);
        var overhang = new PixelRect(-8, -8, 1928, 1048);
        var norm = OverviewPreviewPlanner.NormalizeRectForMonitor(overhang, rightWa);
        Assert.True(norm.Left >= rightWa.Left && norm.Right <= rightWa.Right);
        Assert.True(norm.Width > 1000);

        // 極小 WorkArea でも ArgumentException を投げない
        var tinyWa = new PixelRect(0, 0, 40, 30);
        var tinyNorm = OverviewPreviewPlanner.NormalizeRectForMonitor(new PixelRect(500, 500, 900, 800), tinyWa);
        Assert.Equal(tinyWa, tinyNorm);
    }

    [Fact]
    public void OrderSpaceWindowRects_Puts_FrontWindow_First_And_Normalizes_OffMonitor_Rects()
    {
        var wa = new PixelRect(1920, 0, 3840, 1040);
        var raw = new List<(long Hwnd, PixelRect Rect)>
        {
            (1, new PixelRect(2000, 100, 2800, 700)),
            (2, new PixelRect(2050, 120, 2850, 720)),
            (3, new PixelRect(2100, 140, 2900, 740)),
            (4, new PixelRect(2150, 160, 2950, 760)),
            (5, new PixelRect(2200, 180, 3000, 780)),
            (6, new PixelRect(2250, 200, 3050, 800)),
            // 7 番目にいる前面ウィンドウが別モニター座標 (0..900) のまま残っているケース
            (7, new PixelRect(100, 100, 1000, 700)),
        };

        var ordered = OverviewPreviewPlanner.OrderSpaceWindowRects(raw, frontHwnd: 7, wa, maxCount: 6);
        Assert.Equal(6, ordered.Count);
        Assert.Equal(7, ordered[0].Hwnd);
        // 別モニター座標はターゲットモニターの作業領域内へ正規化される
        var normalized = ordered[0].Rect;
        Assert.True(normalized.Left >= wa.Left && normalized.Right <= wa.Right);
        Assert.True(normalized.Top >= wa.Top && normalized.Bottom <= wa.Bottom);
        Assert.Equal(900, normalized.Width);
        Assert.Equal(600, normalized.Height);
    }

    [Fact]
    public void SelectMiniThumbCandidates_Includes_Unvisited_Inactive_Spaces_With_Front_Last_And_Respects_Guards()
    {
        var mon = new MonitorInfo("M1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), IsPrimary: true);
        var spaces = new List<SpaceCardInfo>
        {
            // アクティブスペース (10): 鮮度一致キャッシュあり → ミニ DWM 不要
            new(10, 0, 1, IsActive: true, FrontWindowHwnd: 100, WindowHandles: [100],
                WindowRects: [(100, new PixelRect(100, 100, 900, 700))]),
            // 未訪問の非アクティブスペース (11): キャッシュなし → ミニ DWM 対象。前面(202)が最後（最前面）
            new(11, 1, 2, IsActive: false, FrontWindowHwnd: 202, WindowHandles: [201, 202],
                WindowRects: [(202, new PixelRect(120, 120, 1000, 720)), (201, new PixelRect(50, 50, 800, 600))]),
            // 新規作成スペース (12): キャッシュなし・ドロップ強調中 → 退避
            new(12, 2, 1, IsActive: false, FrontWindowHwnd: 301, WindowHandles: [301],
                WindowRects: [(301, new PixelRect(200, 200, 1100, 800))]),
            // 非アクティブスペース (13): ホバー × 表示中 → 退避
            new(13, 3, 1, IsActive: false, FrontWindowHwnd: 401, WindowHandles: [401],
                WindowRects: [(401, new PixelRect(200, 200, 1100, 800))]),
        };
        var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon, spaces, []));
        var live = new HashSet<long> { 100, 201, 202, 301, 401 };

        var chosen = OverviewPreviewPlanner.SelectMiniThumbCandidates(
            layout,
            live,
            hasFreshDesktopThumb: sp => sp.SpaceId == 10,
            visibleCloseSpaceId: 13,
            externalDrop: new WindowDropTarget("space", SpaceId: 12),
            suppressAll: false);

        Assert.Equal(2, chosen.Count);
        Assert.All(chosen, p => Assert.Equal(11, p.SpaceId));
        // 背面 201 → 前面 202 の順で登録されること
        Assert.Equal([201L, 202L], chosen.Select(p => p.Hwnd).ToArray());

        // ドラッグ・出現アニメ中は全面退避
        Assert.Empty(OverviewPreviewPlanner.SelectMiniThumbCandidates(
            layout, live, _ => false, 0, new WindowDropTarget("none"), suppressAll: true));

        // 前面ウィンドウ (202) が最小化等で liveVisible に居ない場合は、背面ウィンドウ (201) だけで DWM 占有せずフォールバックへ委ねる
        var withoutFront = new HashSet<long> { 100, 201, 301, 401 };
        var skippedSpace = OverviewPreviewPlanner.SelectMiniThumbCandidates(
            layout, withoutFront, sp => sp.SpaceId == 10, 13, new WindowDropTarget("space", SpaceId: 12), suppressAll: false);
        Assert.Empty(skippedSpace);

        // 非アクティブスペースの上限（maxPerInactiveSpace=2, maxTotal=2）を守る
        var manyRects = Enumerable.Range(1, 5).Select(i => ((long)(500 + i), new PixelRect(100, 100, 800, 600))).ToList();
        var cappedSpaces = new List<SpaceCardInfo>
        {
            new(10, 0, 0, IsActive: true),
            new(11, 1, 5, IsActive: false, FrontWindowHwnd: 501, WindowHandles: manyRects.Select(r => r.Item1).ToList(), WindowRects: manyRects),
        };
        var cappedLayout = OverviewLayoutCalculator.Compute(new OverviewState(mon, cappedSpaces, []));
        var capped = OverviewPreviewPlanner.SelectMiniThumbCandidates(
            cappedLayout, manyRects.Select(r => r.Item1).ToHashSet(), _ => false, 0, new WindowDropTarget("none"), false,
            maxPerInactiveSpace: 2, maxTotal: 2);
        Assert.Equal(2, capped.Count);
        Assert.Equal(501L, capped[^1].Hwnd); // 前面が最後（最前面）
    }
}
