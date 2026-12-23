using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class OverviewProportionalLayoutTests
{
    private static MonitorInfo Monitor1080p() =>
        new("M1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), IsPrimary: true, DpiScale: 1.0);

    private static List<SpaceCardInfo> TwoSpaces(int winCount) =>
    [
        new(10, 0, winCount, IsActive: true),
        new(11, 1, 0, IsActive: false),
    ];

    private static bool RectsOverlap(LayoutRect a, LayoutRect b) =>
        a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;

    [Fact]
    public void Window_Card_Size_Scales_Down_Smoothly_As_Window_Count_Increases()
    {
        var mon = Monitor1080p();
        WindowCardInfo MaxWin(long id) =>
            new(id, $"App {id}", "App", 1920, 1040, new PixelRect(0, 0, 1920, 1040), IsMaximized: true);

        var l1 = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(1), [MaxWin(1)]));
        var l2 = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(2), [MaxWin(1), MaxWin(2)]));
        var l4 = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(4), [MaxWin(1), MaxWin(2), MaxWin(3), MaxWin(4)]));
        var l9 = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(9), Enumerable.Range(1, 9).Select(i => MaxWin(i)).ToList()));

        var c1 = l1.WindowCards[0].CardRect;
        var c2 = l2.WindowCards[0].CardRect;
        var c4 = l4.WindowCards[0].CardRect;
        var c9 = l9.WindowCards[0].CardRect;

        // 1 枚時は従来の固定上限 (460x300) より大幅に大きく、2 枚も十分大きく、枚数増加に応じて単調に縮小する
        Assert.True(c1.Width >= 900 && c1.Height >= 500, $"Expected large single maximized card, got {c1.Width}x{c1.Height}");
        Assert.True(c2.Width >= 650, $"Expected wide 2-window cards, got {c2.Width}x{c2.Height}");
        Assert.True(c1.Width > c2.Width && c1.Height > c2.Height, $"1-win {c1} should be larger than 2-win {c2}");
        Assert.True(c2.Width > c4.Width && c2.Height > c4.Height, $"2-win {c2} should be larger than 4-win {c4}");
        Assert.True(c4.Width > c9.Width && c4.Height > c9.Height, $"4-win {c4} should be larger than 9-win {c9}");
    }

    [Fact]
    public void Maximized_Window_Card_Is_Clearly_Larger_Than_Small_Window_In_Same_Space()
    {
        var mon = Monitor1080p();
        var windows = new List<WindowCardInfo>
        {
            new(1, "Browser", "Chrome", 1920, 1040, new PixelRect(0, 0, 1920, 1040), IsFocused: true, IsMaximized: true),
            new(2, "Notes", "Notepad", 680, 480, new PixelRect(100, 100, 780, 580), IsFocused: false, IsMaximized: false),
        };

        var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(2), windows));
        Assert.Equal(2, layout.WindowCards.Count);

        var big = layout.WindowCards[0].CardRect;
        var small = layout.WindowCards[1].CardRect;
        var bigArea = (long)big.Width * big.Height;
        var smallArea = (long)small.Width * small.Height;

        Assert.True(big.Width > small.Width * 1.4, $"Big width {big.Width} should clearly exceed small {small.Width}");
        Assert.True(big.Height > small.Height * 1.2, $"Big height {big.Height} should clearly exceed small {small.Height}");
        Assert.True(bigArea >= smallArea * 1.8, $"Big area {bigArea} should clearly exceed small area {smallArea}");
        // 小窓もクリック・タイトル視認可能な下限以上を保つ
        Assert.True(small.Width >= 200 && small.Height >= 140, $"Small card too tiny: {small.Width}x{small.Height}");
        Assert.False(RectsOverlap(big, small));
    }

    [Fact]
    public void Single_Small_Window_Is_Not_Blown_Up_To_Same_Size_As_Single_Maximized_Window()
    {
        var mon = Monitor1080p();
        var maxLayout = OverviewLayoutCalculator.Compute(new OverviewState(
            mon, TwoSpaces(1), [new WindowCardInfo(1, "Max", "App", 1920, 1040, new PixelRect(0, 0, 1920, 1040), IsMaximized: true)]));
        var smallLayout = OverviewLayoutCalculator.Compute(new OverviewState(
            mon, TwoSpaces(1), [new WindowCardInfo(2, "Small", "App", 640, 460, new PixelRect(200, 200, 840, 660), IsMaximized: false)]));

        var maxCard = maxLayout.WindowCards[0].CardRect;
        var smallCard = smallLayout.WindowCards[0].CardRect;
        Assert.True(maxCard.Width > smallCard.Width * 1.3, $"Single maximized {maxCard} should look clearly larger than single small {smallCard}");
        Assert.True(smallCard.Width >= 420, $"Single small window should still be comfortably visible: {smallCard}");
    }

    [Theory]
    [InlineData(1366, 728, 1.0)]
    [InlineData(1920, 1040, 1.0)]
    [InlineData(2560, 1400, 1.25)]
    public void Mixed_Window_Counts_1_To_12_Fit_Inside_Stage_Without_Overlap(int w, int h, double dpi)
    {
        var mon = new MonitorInfo("M1", new PixelRect(0, 0, w, h + 40), new PixelRect(0, 0, w, h), IsPrimary: true, DpiScale: dpi);
        var templates = new (int W, int H, bool Max, bool Min)[]
        {
            (w, h, true, false),
            (700, 500, false, false),
            (500, 900, false, false),
            (1400, 750, false, false),
            (320, 220, false, false),
            (1000, 700, false, true),
        };

        for (var count = 1; count <= 12; count++)
        {
            var wins = Enumerable.Range(0, count).Select(i =>
            {
                var t = templates[i % templates.Length];
                return new WindowCardInfo(100 + i, $"Win {i}", "App", t.W, t.H,
                    new PixelRect(0, 0, t.W, t.H), IsFocused: i == 0, IsMinimized: t.Min, IsMaximized: t.Max);
            }).ToList();

            var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(count), wins));
            Assert.Equal(count, layout.WindowCards.Count);

            for (var i = 0; i < layout.WindowCards.Count; i++)
            {
                var c = layout.WindowCards[i];
                Assert.True(c.CardRect.X >= layout.StageRect.X, $"count={count} i={i} left overflow: {c.CardRect} vs {layout.StageRect}");
                Assert.True(c.CardRect.Right <= layout.StageRect.Right, $"count={count} i={i} right overflow: {c.CardRect} vs {layout.StageRect}");
                Assert.True(c.CardRect.Y >= layout.StageRect.Y, $"count={count} i={i} top overflow: {c.CardRect} vs {layout.StageRect}");
                Assert.True(c.CardRect.Bottom <= layout.StageRect.Bottom, $"count={count} i={i} bottom overflow: {c.CardRect} vs {layout.StageRect}");
                Assert.True(c.ThumbRect.Width >= 24 && c.ThumbRect.Height >= 24, $"count={count} i={i} tiny thumb: {c.ThumbRect}");
                Assert.True(c.TitleRect.Width >= 16 && c.TitleRect.Height >= 16, $"count={count} i={i} tiny title: {c.TitleRect}");

                for (var j = i + 1; j < layout.WindowCards.Count; j++)
                {
                    Assert.False(RectsOverlap(c.CardRect, layout.WindowCards[j].CardRect),
                        $"count={count} overlap between {i} ({c.CardRect}) and {j} ({layout.WindowCards[j].CardRect})");
                }
            }
        }
    }

    [Theory]
    [InlineData(640, 480, 1.0)]
    [InlineData(1366, 728, 1.0)]
    [InlineData(1920, 1000, 1.5)]
    [InlineData(1920, 1000, 2.0)]
    public void HighDpi_And_TinyViewport_With_Warning_Overflow_And_ThreeSpaces_Never_Overflow_Or_Overlap(int w, int h, double dpi)
    {
        var mon = new MonitorInfo("M1", new PixelRect(0, 0, w, h + 40), new PixelRect(0, 0, w, h), IsPrimary: true, DpiScale: dpi);
        var threeSpaces = new List<SpaceCardInfo>
        {
            new(10, 0, 1, IsActive: false),
            new(11, 1, 14, IsActive: true),
            new(12, 2, 1, IsActive: false),
        };
        var wins = Enumerable.Range(0, 14).Select(i =>
            new WindowCardInfo(200 + i, $"Window Title {i}", "App",
                i % 3 == 0 ? w : 560, i % 3 == 0 ? h : 420,
                new PixelRect(0, 0, i % 3 == 0 ? w : 560, i % 3 == 0 ? h : 420),
                IsFocused: i == 0, IsMinimized: i % 4 == 3, IsMaximized: i % 3 == 0)).ToList();

        var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon, threeSpaces, wins, WarningMessage: "警告メッセージ"));
        Assert.Equal(OverviewLayoutCalculator.MaxRenderedWindows, layout.WindowCards.Count);
        Assert.Equal(2, layout.OverflowCount);
        Assert.NotNull(layout.OverflowBannerRect);
        Assert.NotNull(layout.WarningRect);

        var maxBottom = layout.OverflowBannerRect!.Value.Y;
        var minTop = layout.StageHeaderRect?.Bottom ?? layout.WarningRect!.Value.Bottom;

        for (var i = 0; i < layout.WindowCards.Count; i++)
        {
            var c = layout.WindowCards[i];
            Assert.True(c.CardRect.X >= layout.StageRect.X, $"({w}x{h}@{dpi}) i={i} left overflow: {c.CardRect} vs {layout.StageRect}");
            Assert.True(c.CardRect.Right <= layout.StageRect.Right, $"({w}x{h}@{dpi}) i={i} right overflow: {c.CardRect} vs {layout.StageRect}");
            Assert.True(c.CardRect.Y >= minTop, $"({w}x{h}@{dpi}) i={i} top collision: {c.CardRect.Y} < {minTop}");
            Assert.True(c.CardRect.Bottom <= maxBottom, $"({w}x{h}@{dpi}) i={i} bottom overflow: {c.CardRect.Bottom} > {maxBottom}");
            Assert.True(c.ThumbRect.Right <= c.CardRect.Right && c.ThumbRect.Bottom <= c.CardRect.Bottom,
                $"({w}x{h}@{dpi}) i={i} thumb exceeds card: {c.ThumbRect} vs {c.CardRect}");

            if (c.MoveLeftRect is { } ml)
            {
                Assert.True(c.TitleRect.Right <= ml.X, $"({w}x{h}@{dpi}) i={i} TitleRect overlaps MoveLeftRect: {c.TitleRect} vs {ml}");
                Assert.True(ml.X >= c.CardRect.X && ml.Right <= c.CardRect.Right);
            }
            if (c.MoveRightRect is { } mr)
            {
                Assert.True(c.TitleRect.Right <= mr.X, $"({w}x{h}@{dpi}) i={i} TitleRect overlaps MoveRightRect: {c.TitleRect} vs {mr}");
                Assert.True(mr.X >= c.CardRect.X && mr.Right <= c.CardRect.Right);
            }
            if (c.MoveLeftRect is { } ml2 && c.MoveRightRect is { } mr2)
            {
                Assert.True(ml2.Right <= mr2.X, $"({w}x{h}@{dpi}) i={i} MoveLeftRect overlaps MoveRightRect: {ml2} vs {mr2}");
            }

            for (var j = i + 1; j < layout.WindowCards.Count; j++)
            {
                Assert.False(RectsOverlap(c.CardRect, layout.WindowCards[j].CardRect),
                    $"({w}x{h}@{dpi}) overlap between {i} ({c.CardRect}) and {j} ({layout.WindowCards[j].CardRect})");
            }
        }
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void HighDpi_Preserves_Maximized_Vs_Small_Ratio_And_NonTruncated_StageHeader(double dpi)
    {
        var mon = new MonitorInfo("M1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1000), IsPrimary: true, DpiScale: dpi);
        var windows = new List<WindowCardInfo>
        {
            new(1, "Browser", "Chrome", 1920, 1000, new PixelRect(0, 0, 1920, 1000), IsFocused: true, IsMaximized: true),
            new(2, "Notes", "Notepad", 680, 480, new PixelRect(100, 100, 780, 580), IsFocused: false, IsMaximized: false),
        };
        var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(2), windows));
        var big = layout.WindowCards[0].CardRect;
        var small = layout.WindowCards[1].CardRect;
        Assert.True(big.Width > small.Width * 1.4, $"dpi={dpi}: big {big} should clearly exceed small {small}");
        Assert.True((long)big.Width * big.Height >= (long)small.Width * small.Height * 1.8, $"dpi={dpi}: big area should clearly exceed small area");

        // 単一小窓でも StageHeaderRect は右端まで幅を持ち、見出しが途切れない
        var singleSmall = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(1), [windows[1]]));
        Assert.NotNull(singleSmall.StageHeaderRect);
        Assert.Equal(singleSmall.StageRect.Right, singleSmall.StageHeaderRect!.Value.Right);
        Assert.True(singleSmall.StageHeaderRect.Value.Width >= 500, $"StageHeaderRect too narrow: {singleSmall.StageHeaderRect}");
    }

    [Theory]
    [InlineData(3440, 1400)]
    [InlineData(5120, 1400)]
    public void Ultrawide_Preserves_Portrait_Aspect_For_Tall_Window(int w, int h)
    {
        var mon = new MonitorInfo("M1", new PixelRect(0, 0, w, h + 40), new PixelRect(0, 0, w, h), IsPrimary: true, DpiScale: 1.0);
        var windows = new List<WindowCardInfo>
        {
            new(1, "Wide", "Browser", w, h, new PixelRect(0, 0, w, h), IsFocused: true, IsMaximized: true),
            new(2, "Chat", "App", 500, 900, new PixelRect(100, 100, 600, 1000), IsFocused: false, IsMaximized: false),
        };
        var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon, TwoSpaces(2), windows));
        var portrait = layout.WindowCards[1].ThumbRect;
        Assert.True(portrait.Height > portrait.Width, $"Ultrawide {w}x{h} should keep portrait thumb taller than wide, got {portrait}");
    }
}
