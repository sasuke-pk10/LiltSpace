using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class OverviewScatterLayoutTests
{
    private const int W = 1920;
    private const int H = 1040;

    private static OverviewLayout Compute(IReadOnlyList<PixelRect> rects, int offsetX = 0) =>
        OverviewLayoutCalculator.Compute(new OverviewState(
            new MonitorInfo("M1", new PixelRect(offsetX, 0, offsetX + W, 1080), new PixelRect(offsetX, 0, offsetX + W, H), IsPrimary: true, DpiScale: 1.0),
            [new(10, 0, rects.Count, IsActive: true), new(11, 1, 0, IsActive: false)],
            rects.Select((r, i) => new WindowCardInfo(
                i + 1, $"W{i}", "App", r.Width, r.Height,
                new PixelRect(r.Left + offsetX, r.Top, r.Right + offsetX, r.Bottom),
                IsMaximized: r.Width == W && r.Height == H)).ToList()));

    private static PixelRect At(int x, int y, int w, int h) => new(x, y, x + w, y + h);
    private static PixelRect Full => At(0, 0, W, H);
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

        var tops = cards.Select(c => c.Y).Distinct().Count();
        var lefts = cards.Select(c => c.X).Distinct().Count();
        var step = cards[0].Height / 10;
        var staggered = cards.Any(a => cards.Any(b =>
            (Math.Abs(a.Y - b.Y) >= step && a.Y < b.Bottom && b.Y < a.Bottom) ||
            (Math.Abs(a.X - b.X) >= step && a.X < b.Right && b.X < a.Right)));
        Assert.True(staggered, $"count={count} tops={tops} lefts={lefts}: {string.Join(" ", cards)}");
        Assert.Single(cards.Select(c => (c.Width, c.Height)).Distinct());
    }

    [Fact]
    public void Four_Maximized_Windows_Read_From_Top_Left_In_Order()
    {
        var layout = Compute([Full, Full, Full, Full]);

        Assert.True(Card(layout, 1).Right <= Card(layout, 2).X);
        Assert.True(Card(layout, 3).Right <= Card(layout, 4).X);
        Assert.True(Card(layout, 1).Bottom <= Card(layout, 3).Y);
        Assert.True(Card(layout, 2).Bottom <= Card(layout, 4).Y);
    }

    [Fact]
    public void Placement_Does_Not_Depend_On_Monitor_Origin_Or_Previous_Calls()
    {
        var rects = new[] { Full, At(300, 220, 980, 620), At(1380, 60, 520, 860), At(820, 380, 330, 520), At(160, 560, 700, 440) };

        var first = Compute(rects).WindowCards.Select(c => c.CardRect).ToList();
        Assert.Equal(first, Compute(rects).WindowCards.Select(c => c.CardRect));
        Assert.Equal(first, Compute(rects, offsetX: -1920).WindowCards.Select(c => c.CardRect));
    }

    [Fact]
    public void Cards_Are_Never_Larger_Than_The_Real_Window()
    {
        var layout = Compute([At(100, 100, 700, 500)]);

        var thumb = layout.WindowCards[0].ThumbRect;
        Assert.True(thumb.Width <= 700 && thumb.Height <= 500, $"{thumb}");
        Assert.True(thumb.Width >= 690, $"{thumb}");
    }

    [Fact]
    public void Random_Arrangements_Never_Overlap_Or_Leave_The_Stage()
    {
        var rnd = new Random(20261224);
        for (var round = 0; round < 150; round++)
        {
            var rects = Enumerable.Range(0, 1 + round % 12).Select(_ =>
            {
                var (w, h) = (rnd.Next(200, W + 1), rnd.Next(150, H + 1));
                return At(rnd.Next(-200, W - w + 200), rnd.Next(-100, H - h + 100), w, h);
            }).ToList();
            var layout = Compute(rects);
            var cards = layout.WindowCards.Select(c => c.CardRect).ToList();
            var top = layout.StageHeaderRect!.Value.Bottom;
            for (var i = 0; i < cards.Count; i++)
            {
                var a = cards[i];
                Assert.True(a.X >= layout.StageRect.X && a.Right <= layout.StageRect.Right && a.Y >= top && a.Bottom <= layout.StageRect.Bottom,
                    $"round={round} i={i} {a} stage={layout.StageRect}");
                for (var j = i + 1; j < cards.Count; j++)
                {
                    var b = cards[j];
                    Assert.False(a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom, $"round={round} {i}:{a} {j}:{b}");
                }
            }
        }
    }
}
