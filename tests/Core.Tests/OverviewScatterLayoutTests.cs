using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class OverviewScatterLayoutTests
{
    private const int W = 1920;
    private const int H = 1040;

    // 解像度と拡大率のよくある組み合わせ（作業領域はタスクバー 48 DIP を除いた高さ）
    public static TheoryData<int, int, double> Screens => new()
    {
        { 1920, 1032, 1.0 }, { 1920, 1020, 1.25 }, { 1920, 1008, 1.5 }, { 1366, 720, 1.0 },
        { 2560, 1392, 1.0 }, { 2560, 1368, 1.5 }, { 3840, 2088, 1.5 }, { 3840, 2064, 2.0 }, { 3440, 1392, 1.0 },
    };

    private static OverviewLayout Compute(IReadOnlyList<PixelRect> rects, int offsetX = 0, int width = W, int height = H, double dpi = 1.0) =>
        OverviewLayoutCalculator.Compute(new OverviewState(
            new MonitorInfo("M1", new PixelRect(offsetX, 0, offsetX + width, height + 40), new PixelRect(offsetX, 0, offsetX + width, height), IsPrimary: true, DpiScale: dpi),
            [new(10, 0, rects.Count, IsActive: true), new(11, 1, 0, IsActive: false)],
            rects.Select((r, i) => new WindowCardInfo(
                i + 1, $"W{i}", "App", r.Width, r.Height,
                new PixelRect(r.Left + offsetX, r.Top, r.Right + offsetX, r.Bottom),
                IsMaximized: r.Width == width && r.Height == height)).ToList()));

    private static PixelRect At(int x, int y, int w, int h) => new(x, y, x + w, y + h);
    private static PixelRect Full => At(0, 0, W, H);

    private static bool IsStaggered(IReadOnlyList<LayoutRect> cards) => cards.Any(a => cards.Any(b =>
        (Math.Abs(a.Y - b.Y) >= a.Height / 10 && a.Y < b.Bottom && b.Y < a.Bottom) ||
        (Math.Abs(a.X - b.X) >= a.Width / 10 && a.X < b.Right && b.X < a.Right)));

    private static LayoutRect Card(OverviewLayout layout, long hwnd) => layout.WindowCards.Single(c => c.Hwnd == hwnd).CardRect;

    [Fact]
    public void Cards_Keep_The_Left_Right_And_Top_Bottom_Relation_Of_Their_Windows()
    {
        var layout = Compute([At(1300, 560, 560, 420), At(40, 40, 560, 420), At(1300, 40, 560, 420), At(40, 560, 560, 420)]);

        var (bottomRight, topLeft, topRight, bottomLeft) = (Card(layout, 1), Card(layout, 2), Card(layout, 3), Card(layout, 4));
        Assert.True(topLeft.Right <= topRight.X && bottomLeft.Right <= bottomRight.X);
        Assert.True(topLeft.Bottom <= bottomLeft.Y && topRight.Bottom <= bottomRight.Y);
    }

    [Fact]
    public void Big_Window_Stays_Left_While_Two_Smaller_Ones_Stack_On_The_Right_Like_Mission_Control()
    {
        // macOS 15 / 26 の実機で同じ比率の窓を並べたときの Mission Control の並び
        var layout = Compute([Full, At(508, 484, 1230, 520), At(508, 122, 962, 742)]);

        var (big, lower, upper) = (Card(layout, 1), Card(layout, 2), Card(layout, 3));
        Assert.True(big.Right <= lower.X && big.Right <= upper.X, $"{big} {lower} {upper}");
        Assert.True(upper.Bottom <= lower.Y, $"{upper} {lower}");
        Assert.NotEqual(upper.CenterX, lower.CenterX);
    }

    [Fact]
    public void Crowded_Windows_Do_Not_Jump_To_The_Opposite_Side()
    {
        PixelRect[] rects =
        [
            Full, At(58, 42, 1402, 905), At(1075, 520, 826, 499), At(1382, 62, 518, 863), At(307, 218, 979, 624),
            At(826, 385, 326, 520), At(154, 562, 691, 437), At(499, 104, 902, 697), At(192, 83, 1210, 822), At(902, 302, 845, 624),
        ];
        var layout = Compute(rects);

        for (var i = 0; i < rects.Length; i++)
        {
            for (var j = 0; j < rects.Length; j++)
            {
                var (a, b) = (Card(layout, i + 1), Card(layout, j + 1));
                if (rects[j].Left + rects[j].Width / 2 - rects[i].Left - rects[i].Width / 2 > W / 4)
                    Assert.True(a.CenterX < b.CenterX, $"{i + 1}:{a} should stay left of {j + 1}:{b}");
                if (rects[j].Top + rects[j].Height / 2 - rects[i].Top - rects[i].Height / 2 > H / 4)
                    Assert.True(a.CenterY < b.CenterY, $"{i + 1}:{a} should stay above {j + 1}:{b}");
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(9)]
    public void All_Maximized_Windows_Are_Staggered_Instead_Of_Forming_A_Grid(int count)
    {
        var cards = Compute(Enumerable.Repeat(Full, count).ToList()).WindowCards.Select(c => c.CardRect).ToList();

        Assert.True(IsStaggered(cards), $"count={count}: {string.Join(" ", cards)}");
        Assert.Single(cards.Select(c => (c.Width, c.Height)).Distinct());
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public void Same_Sized_Windows_Do_Not_Line_Up_Straight_On_Common_Screens(int w, int h, double dpi)
    {
        void AssertStaggered(string name, IEnumerable<PixelRect> rects)
        {
            var cards = Compute(rects.ToList(), 0, w, h, dpi).WindowCards.Select(c => c.CardRect).ToList();
            Assert.True(IsStaggered(cards), $"{name}: {string.Join(" ", cards)}");
        }

        foreach (var n in new[] { 2, 3, 4, 5, 6, 7 }) AssertStaggered($"maximized x{n}", Enumerable.Repeat(At(0, 0, w, h), n));
        // 同じアプリを続けて開くと、同じ大きさの窓が少しずつ右下へずれる
        var step = (int)(26 * dpi);
        foreach (var n in new[] { 2, 3, 4, 5 })
            AssertStaggered($"cascaded x{n}", Enumerable.Range(1, n).Select(i => At(i * step, i * step, w * 6 / 10, h * 6 / 10)));
        AssertStaggered("snapped quarters", [At(0, 0, w / 2, h / 2), At(w / 2, 0, w / 2, h / 2), At(0, h / 2, w / 2, h / 2), At(w / 2, h / 2, w / 2, h / 2)]);
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public void Maximized_Windows_Read_From_Top_Left_In_Order(int w, int h, double dpi)
    {
        for (var n = 2; n <= 12; n++)
        {
            var cards = Compute(Enumerable.Repeat(At(0, 0, w, h), n).ToList(), 0, w, h, dpi).WindowCards.Select(c => c.CardRect).ToList();
            for (var i = 0; i < n; i++)
            {
                for (var j = i + 1; j < n; j++)
                {
                    var (first, second) = (cards[i], cards[j]);
                    var backwards = second.Bottom <= first.Y || (second.Right <= first.X && Math.Abs(second.Y - first.Y) < first.Height / 4);
                    Assert.False(backwards, $"n={n} {i + 1}:{first} {j + 1}:{second}");
                }
            }
        }
    }

    [Fact]
    public void Cascaded_Windows_Stay_On_Their_Side_Of_The_Screen()
    {
        var pair = Compute([At(1300, 560, 480, 360), At(1338, 582, 480, 360)]);
        Assert.True(pair.WindowCards.Average(c => c.CardRect.CenterX) > pair.StageRect.CenterX, string.Join(" ", pair.WindowCards.Select(c => c.CardRect)));

        var layout = Compute([At(200, 40, 1500, 420), At(1000, 540, 700, 440), At(1038, 562, 700, 440)]);
        Assert.True(Card(layout, 1).CenterY < Card(layout, 2).CenterY && Card(layout, 1).CenterY < Card(layout, 3).CenterY,
            string.Join(" ", layout.WindowCards.Select(c => c.CardRect)));
    }

    [Fact]
    public void Placement_Depends_On_Window_Positions_Not_On_Their_Order()
    {
        var rnd = new Random(8);
        for (var round = 0; round < 60; round++)
        {
            var rects = Enumerable.Range(0, 3 + round % 6).Select(_ =>
            {
                var (w, h) = (rnd.Next(300, W), rnd.Next(250, H));
                return At(rnd.Next(0, W - w), rnd.Next(0, H - h), w, h);
            }).ToList();
            var expected = Compute(rects).WindowCards.Select(c => c.CardRect).ToList();

            var moved = Compute([.. rects.Skip(1), rects[0]]).WindowCards.Select(c => c.CardRect).ToList();

            Assert.Equal(expected, [moved[^1], .. moved.SkipLast(1)]);
        }
    }

    [Fact]
    public void Placement_Does_Not_Depend_On_Monitor_Origin_Or_Previous_Calls()
    {
        var rects = new[] { Full, At(300, 220, 980, 620), At(1380, 60, 520, 860), At(820, 380, 330, 520), At(160, 560, 700, 440) };

        var first = Compute(rects).WindowCards.Select(c => c.CardRect).ToList();
        Assert.Equal(first, Compute(rects).WindowCards.Select(c => c.CardRect));
        Assert.Equal(first, Compute(rects, offsetX: -1920).WindowCards.Select(c => c.CardRect));
    }

    [Theory]
    [InlineData(1920, 1040, 1.0, 700, 500)]
    [InlineData(1920, 1040, 1.0, 320, 220)]
    [InlineData(3840, 2120, 1.5, 400, 300)]
    public void Windows_Are_Never_Shown_Larger_Than_They_Are(int w, int h, double dpi, int winW, int winH)
    {
        var layout = Compute([At(100, 100, winW, winH)], 0, w, h, dpi);

        var shown = OverviewLayoutCalculator.FitThumbnailRect(layout.WindowCards[0].ThumbRect, winW, winH);
        Assert.True(shown.Width <= winW && shown.Height <= winH, $"{shown}");
        Assert.True(shown.Width >= winW * 0.95, $"{shown}");
    }

    [Fact]
    public void Cards_Are_As_Large_As_The_Stage_Allows()
    {
        static double UsedShare(OverviewLayout layout) =>
            layout.WindowCards.Sum(c => (double)c.CardRect.Width * c.CardRect.Height) /
            (layout.StageRect.Width * (double)(layout.StageRect.Bottom - layout.StageHeaderRect!.Value.Bottom));

        Assert.True(UsedShare(Compute([Full, Full, Full, Full])) >= 0.6);
        Assert.True(UsedShare(Compute([Full, At(508, 484, 1230, 520), At(508, 122, 962, 742)])) >= 0.65);
    }

    [Theory]
    [InlineData(1920, 1040, 1, 150)]
    [InlineData(640, 480, 9, 200)]
    public void Random_Arrangements_Never_Overlap_Or_Leave_The_Stage(int width, int height, int minCount, int rounds)
    {
        var rnd = new Random(20261224);
        for (var round = 0; round < rounds; round++)
        {
            var rects = Enumerable.Range(0, minCount + round % (13 - minCount)).Select(_ =>
            {
                var (w, h) = (rnd.Next(200, width + 1), rnd.Next(150, height + 1));
                return At(rnd.Next(-200, width - w + 200), rnd.Next(-100, height - h + 100), w, h);
            }).ToList();
            AssertSeparateAndInsideStage(Compute(rects, 0, width, height), $"round={round}");
        }
    }

    [Fact]
    public void Tiny_Screen_That_Cannot_Fit_Every_Card_Still_Keeps_Them_Separate()
    {
        // 最小サイズのカードを置き切れず、均等グリッドへ切り替わる配置
        PixelRect[] rects =
        [
            At(-60, 67, 548, 207), At(-49, -96, 265, 243), At(407, -43, 243, 313), At(134, 215, 494, 297), At(79, 257, 616, 269),
            At(389, -79, 381, 186), At(238, 212, 358, 170), At(127, 237, 477, 153), At(42, 83, 487, 217), At(197, 0, 330, 260),
            At(-54, 127, 365, 208), At(175, 24, 523, 199), At(220, 256, 517, 201),
        ];

        AssertSeparateAndInsideStage(Compute(rects, 0, 640, 480), "tiny");
    }

    private static void AssertSeparateAndInsideStage(OverviewLayout layout, string name)
    {
        var cards = layout.WindowCards.Select(c => c.CardRect).ToList();
        var top = layout.StageHeaderRect?.Bottom ?? layout.StageRect.Y;
        for (var i = 0; i < cards.Count; i++)
        {
            var a = cards[i];
            Assert.True(a.X >= layout.StageRect.X && a.Right <= layout.StageRect.Right && a.Y >= top && a.Bottom <= layout.StageRect.Bottom,
                $"{name} i={i} {a} stage={layout.StageRect}");
            for (var j = i + 1; j < cards.Count; j++)
            {
                var b = cards[j];
                Assert.False(a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom, $"{name} {i}:{a} {j}:{b}");
            }
        }
    }
}
