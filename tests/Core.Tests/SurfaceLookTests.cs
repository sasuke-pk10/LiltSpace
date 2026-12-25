using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public class SurfaceLookTests
{
    private const int W = 160, H = 140;
    private static readonly LayoutRect Box = new(50, 40, 60, 40);

    private static uint[] Shade(uint surface, params ShadowLayer[] layers)
    {
        var px = new uint[W * H];
        Array.Fill(px, surface);
        SoftShadow.Paint(px, W, H, Box, 6, layers, 1);
        return px;
    }

    [Fact]
    public void Shadow_Fades_Outward_Without_A_Hard_Edge()
    {
        var px = Shade(0, new ShadowLayer(4, 6, 0x80));

        var below = Enumerable.Range(Box.Bottom, H - Box.Bottom).Select(y => (int)(px[y * W + 80] >> 24)).ToArray();

        Assert.True(below[0] > 60, $"{below[0]}");
        for (var i = 1; i < below.Length; i++) Assert.InRange(below[i - 1] - below[i], 0, 10);
        Assert.Equal(0, below[^1]);
        Assert.True(px[(Box.Bottom + 5) * W + 80] > px[(Box.Y - 6) * W + 80], "影は下に濃く落ちる");
    }

    [Fact]
    public void Shadow_Leaves_The_Covered_Area_Alone_But_Reaches_Under_Round_Corners()
    {
        var px = Shade(0xFFFFFFFF, new ShadowLayer(0, 5, 0xFF));

        Assert.Equal(0xFFFFFFFF, px[60 * W + 80]);
        Assert.NotEqual(0xFFFFFFFF, px[Box.Y * W + Box.X]);
        Assert.All(px, p => Assert.Equal(0xFFu, p >> 24));
    }

    [Fact]
    public void Shadow_Darkens_Colours_Evenly_And_Stays_Inside_The_Surface()
    {
        var px = Shade(0xFF804020, new ShadowLayer(0, 5, 0x80));
        var p = px[60 * W + Box.X - 1];
        Assert.InRange((p >> 16) & 255, 0x50u, 0x70u);
        Assert.InRange(((p >> 16) & 255) / (double)((p >> 8) & 255), 1.9, 2.1);

        // 画面の外へはみ出す位置でも落ちない
        SoftShadow.Paint(px, W, H, new LayoutRect(-30, -20, 50, 500), 6, SoftShadow.Window, 2);
        SoftShadow.Paint(px, W, H, new LayoutRect(400, 400, 50, 50), 6, SoftShadow.Window, 2);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 5)]
    [InlineData(16, 16)]
    public void Hud_Shows_One_Bar_Per_Space_With_Only_The_Current_One_Raised(int current, int total)
    {
        var hud = HudLayout.Compute(current, total, 1.25, 0, 600);

        Assert.Equal(total, hud.Bars.Count);
        var active = Assert.Single(hud.Bars, b => b.IsActive);
        Assert.Equal(current - 1, active.SpaceIndex);
        Assert.All(hud.Bars.Where(b => !b.IsActive), b => Assert.True(b.Rect.Height < active.Rect.Height * 0.7));
        Assert.All(hud.Bars, b => Assert.Equal(active.Rect.CenterY, b.Rect.CenterY, 1.0));
        Assert.InRange(hud.Bars[0].Rect.X - (hud.Width - hud.Bars[^1].Rect.Right), -1, 1);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(20, 11)]
    [InlineData(40, 24)]
    public void Hud_With_Many_Spaces_Shows_The_Ones_Around_The_Current(int current, int first)
    {
        Assert.Equal((first, HudLayout.MaxBars), HudLayout.VisibleBars(current, 40));
        var hud = HudLayout.Compute(current, 40, 1.0, 0, 200);
        Assert.Single(hud.Bars, b => b.IsActive && b.SpaceIndex == current - 1);
        Assert.True(hud.Width <= 200);
        Assert.All(hud.Bars, b => Assert.True(b.Rect.X >= 0 && b.Rect.Right <= hud.Width));
        for (var i = 1; i < hud.Bars.Count; i++) Assert.True(hud.Bars[i].Rect.X > hud.Bars[i - 1].Rect.Right);
    }

    [Fact]
    public void Hud_Message_Sits_Below_The_Bars_And_Fits()
    {
        var hud = HudLayout.Compute(2, 3, 1.0, 260, 480);
        var message = Assert.NotNull(hud.MessageRect);
        Assert.True(message.Width >= 260);
        Assert.All(hud.Bars, b => Assert.True(b.Rect.Bottom <= message.Y));
        Assert.True(message.Bottom < hud.Height);
    }

    [Fact]
    public void Motion_Starts_Fast_And_Settles()
    {
        Assert.Equal((0.0, 1.0), (Motion.Enter(0), Motion.Enter(1)));
        Assert.True(Motion.Enter(0.25) > 0.6);
        Assert.True(Motion.Enter(0.9) > 0.98);
    }

    [Fact]
    public void Logo_Bars_Stay_Visible_On_The_Dark_Panel_In_Every_Theme()
    {
        foreach (var theme in ThemeCatalog.All())
        {
            for (var i = 0; i < 3; i++)
            {
                var c = ThemeCatalog.LogoBarArgb(theme, i);
                var luma = 0.2126 * ((c >> 16) & 255) + 0.7152 * ((c >> 8) & 255) + 0.0722 * (c & 255);
                Assert.True(luma >= 118, $"{theme.Id} {i} {luma}");
                Assert.Equal(c, ThemeCatalog.LogoBarArgb(theme, i + 3));
            }
        }
    }

    [Fact]
    public void Icon_Transparency_Is_Recovered_From_Black_And_White_Backdrops()
    {
        static int Over(int argbStraight, int back)
        {
            var a = (argbStraight >> 24) & 255;
            int C(int shift) => (((argbStraight >> shift) & 255) * a + back * (255 - a) + 127) / 255;
            return C(16) << 16 | C(8) << 8 | C(0);
        }
        int[] source = [unchecked((int)0xFF3366CC), unchecked((int)0x80FF0000), 0];

        var pixels = Assert.IsType<int[]>(IconPixels.Combine(source.Select(p => Over(p, 0)).ToArray(), source.Select(p => Over(p, 255)).ToArray()));

        Assert.Equal(unchecked((int)0xFF3366CC), pixels[0]);
        Assert.Equal(0x80, (int)((uint)pixels[1] >> 24), 1.0);
        Assert.Equal(0x80, (pixels[1] >> 16) & 255, 1.0);
        Assert.Equal(0, pixels[2]);
        Assert.Null(IconPixels.Combine([0, 0], [0xFFFFFF, 0xFFFFFF]));
    }

    [Theory]
    [InlineData(1920, 1040, 1.25)]
    [InlineData(1080, 1880, 1.0)]
    [InlineData(3840, 2120, 2.0)]
    public void Windows_Are_Shown_Bare_With_Their_Title_Right_Below(int w, int h, double dpi)
    {
        var mon = new MonitorInfo("M", new PixelRect(0, 0, w, h), new PixelRect(0, 0, w, h), true, dpi);
        var layout = OverviewLayoutCalculator.Compute(new OverviewState(mon,
            [new SpaceCardInfo(1, 0, 2, true), new SpaceCardInfo(2, 1, 0, false)],
            [
                new WindowCardInfo(1, "A", "A", w, h, new PixelRect(0, 0, w, h), IsMaximized: true),
                new WindowCardInfo(2, "B", "B", 900, 300, new PixelRect(40, 40, 940, 340)),
            ]));

        foreach (var c in layout.WindowCards)
        {
            Assert.Equal(c.ThumbRect.Bottom, c.CaptionRect.Y);
            Assert.True(c.TitleRect.Y >= c.CaptionRect.Y && c.TitleRect.Bottom <= c.CardRect.Bottom);
            Assert.Equal(c.CardRect.CenterX, c.ThumbRect.CenterX, 1.0);
        }
        Assert.Equal(w / (double)h, layout.WindowCards[0].ThumbRect.Width / (double)layout.WindowCards[0].ThumbRect.Height, 0.02);
        Assert.Equal(3.0, layout.WindowCards[1].ThumbRect.Width / (double)layout.WindowCards[1].ThumbRect.Height, 0.05);

        // スペースの小窓もモニターと同じ形で、名前の行を残してカードに収まる
        foreach (var sp in layout.SpaceCards)
        {
            Assert.Equal(w / (double)h, sp.PreviewRect.Width / (double)sp.PreviewRect.Height, 0.04);
            Assert.True(sp.Rect.Bottom - sp.PreviewRect.Bottom >= 18 && sp.PreviewRect.X >= sp.Rect.X && sp.PreviewRect.Right <= sp.Rect.Right);
        }
    }
}
