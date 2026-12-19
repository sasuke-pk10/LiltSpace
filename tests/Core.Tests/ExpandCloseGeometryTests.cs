using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class ExpandCloseGeometryTests
{
    private static readonly PixelRect Wa = new(0, 0, 1920, 1032);
    private static readonly LayoutRect Card = new(612, 18, 160, 86);

    [Fact]
    public void Face_Starts_On_The_Clicked_Card_And_Ends_On_The_Whole_Work_Area()
    {
        Assert.Equal(Card, ExpandCloseGeometry.FaceRect(Card, Wa.Width, Wa.Height, 0.0));
        Assert.Equal(new LayoutRect(0, 0, 1920, 1032), ExpandCloseGeometry.FaceRect(Card, Wa.Width, Wa.Height, 1.0));
    }

    [Fact]
    public void Face_Grows_Monotonically_Toward_Every_Edge()
    {
        var prev = Card;
        for (var i = 1; i <= 20; i++)
        {
            var e = ExpandCloseGeometry.Ease(i / 20.0);
            var r = ExpandCloseGeometry.FaceRect(Card, Wa.Width, Wa.Height, e);
            Assert.True(r.X <= prev.X && r.Y <= prev.Y && r.Right >= prev.Right && r.Bottom >= prev.Bottom);
            prev = r;
        }
    }

    [Fact]
    public void Window_Lands_Exactly_On_Its_Real_Rect_Even_When_It_Overhangs_The_Work_Area()
    {
        // 最大化ウィンドウは見えない枠の分だけ作業領域の外へはみ出している
        var maximized = new PixelRect(-8, -8, 1928, 1040);
        var full = ExpandCloseGeometry.FaceRect(Card, Wa.Width, Wa.Height, 1.0);

        Assert.Equal(new LayoutRect(-8, -8, 1936, 1048), ExpandCloseGeometry.ProjectWindow(maximized, Wa, full));
    }

    [Fact]
    public void Window_Is_Placed_In_The_Card_At_The_Same_Relative_Position_As_On_Screen()
    {
        var rightHalf = new PixelRect(960, 0, 1920, 1032);

        var r = ExpandCloseGeometry.ProjectWindow(rightHalf, Wa, Card);

        Assert.Equal(new LayoutRect(Card.X + 80, Card.Y, 80, 86), r);
    }

    [Fact]
    public void Monitor_Offset_Of_The_Work_Area_Is_Removed()
    {
        var wa = new PixelRect(1920, 40, 3840, 1080);
        var win = new PixelRect(2020, 140, 2420, 440);

        var r = ExpandCloseGeometry.ProjectWindow(win, wa, new LayoutRect(0, 0, 1920, 1040));

        Assert.Equal(new LayoutRect(100, 100, 400, 300), r);
    }

    [Fact]
    public void Corners_Straighten_And_The_Overview_Fades_Out_By_The_End()
    {
        Assert.Equal(9f, ExpandCloseGeometry.CornerRadius(9f, 0.0));
        Assert.Equal(0f, ExpandCloseGeometry.CornerRadius(9f, 1.0));
        Assert.Equal(255, ExpandCloseGeometry.OverviewAlpha(0.0));
        Assert.Equal(0, ExpandCloseGeometry.OverviewAlpha(1.0));
    }

    [Fact]
    public void Windows_Of_The_Previous_Space_Are_Gone_Early_In_The_Animation()
    {
        Assert.Equal(255, ExpandCloseGeometry.OutgoingThumbnailOpacity(0.0));
        Assert.InRange(ExpandCloseGeometry.OutgoingThumbnailOpacity(0.15), 100, 155);
        Assert.Equal(0, ExpandCloseGeometry.OutgoingThumbnailOpacity(ExpandCloseGeometry.OutgoingFadeEnd));
        Assert.Equal(0, ExpandCloseGeometry.OutgoingThumbnailOpacity(0.8));
    }
}
