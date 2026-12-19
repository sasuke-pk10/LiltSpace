using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class OverviewSlideTests
{
    private const int W = 1920;

    [Theory]
    [InlineData(1.0, 38)]
    [InlineData(1.5, 57)]
    [InlineData(2.0, 76)]
    [InlineData(0.5, 24)]
    public void Gutter_Is_38px_Per_Dpi_With_A_24px_Floor(double dpi, int expected)
    {
        Assert.Equal(expected, SpaceGutter.Width(dpi));
    }

    [Fact]
    public void Slide_To_The_Right_Brings_The_New_Face_In_From_The_Right_Edge()
    {
        var gap = SpaceGutter.Width(1.0);
        var slide = new OverviewSpaceSlide(W, gap, direction: +1, nowMs: 0);

        var start = slide.CameraAt(0);
        Assert.Equal(0, slide.FaceX(0, start));
        Assert.Equal(W + gap, slide.FaceX(1, start));

        var end = slide.CameraAt(OverviewSpaceSlide.DurationMs);
        Assert.Equal(-(W + gap), slide.FaceX(0, end));
        Assert.Equal(0, slide.FaceX(1, end));
        Assert.True(slide.IsFinished(OverviewSpaceSlide.DurationMs));
    }

    [Fact]
    public void Slide_To_The_Left_Is_The_Mirror_Image()
    {
        var gap = SpaceGutter.Width(1.0);
        var slide = new OverviewSpaceSlide(W, gap, direction: -1, nowMs: 0);

        Assert.Equal(-1, slide.TargetSlot);
        Assert.Equal(-(W + gap), slide.FaceX(-1, slide.CameraAt(0)));
        Assert.Equal(W + gap, slide.FaceX(0, slide.CameraAt(OverviewSpaceSlide.DurationMs)));
    }

    [Fact]
    public void Gutter_Between_Faces_Keeps_Its_Exact_Width_In_Every_Frame()
    {
        var gap = SpaceGutter.Width(1.25);
        var slide = new OverviewSpaceSlide(W, gap, direction: +1, nowMs: 0);
        for (var ms = 0; ms <= OverviewSpaceSlide.DurationMs; ms += 4)
        {
            var c = slide.CameraAt(ms);
            var oldRight = slide.FaceX(0, c) + W;
            Assert.Equal(gap, slide.FaceX(1, c) - oldRight);
        }
    }

    [Fact]
    public void Camera_Moves_Forward_Without_Overshooting()
    {
        var slide = new OverviewSpaceSlide(W, 38, direction: +1, nowMs: 0);
        var prev = slide.CameraAt(0);
        for (var ms = 5; ms <= OverviewSpaceSlide.DurationMs + 50; ms += 5)
        {
            var c = slide.CameraAt(ms);
            Assert.InRange(c, prev, 1.0);
            prev = c;
        }
        Assert.Equal(1.0, slide.CameraAt(OverviewSpaceSlide.DurationMs + 50));
    }

    [Fact]
    public void Switching_Again_Mid_Slide_Continues_From_The_Current_Position()
    {
        var slide = new OverviewSpaceSlide(W, 38, direction: +1, nowMs: 0);
        var before = slide.CameraAt(150);

        var target = slide.Retarget(+1, nowMs: 150);

        Assert.Equal(2, target);
        Assert.Equal(before, slide.CameraAt(150), 9);
        Assert.False(slide.IsFinished(150 + OverviewSpaceSlide.DurationMs - 1));
        Assert.Equal(2.0, slide.CameraAt(150 + OverviewSpaceSlide.DurationMs));
    }

    [Fact]
    public void Switching_Again_Mid_Slide_Keeps_The_Current_Speed()
    {
        // 連打しても、押した瞬間に減速して脈打たない
        var slide = new OverviewSpaceSlide(W, 38, direction: +1, nowMs: 0);
        var speedBefore = slide.CameraAt(120) - slide.CameraAt(119);

        slide.Retarget(+1, nowMs: 120);

        var speedAfter = slide.CameraAt(121) - slide.CameraAt(120);
        Assert.InRange(speedAfter, speedBefore * 0.9, speedBefore * 1.1);
        var prev = slide.CameraAt(120);
        for (var ms = 125; ms <= 120 + OverviewSpaceSlide.DurationMs; ms += 5)
        {
            var c = slide.CameraAt(ms);
            Assert.InRange(c, prev, 2.0);
            prev = c;
        }
        Assert.Equal(2.0, slide.CameraAt(120 + OverviewSpaceSlide.DurationMs));
    }

    [Fact]
    public void Switching_Again_Starts_From_The_Position_Last_Shown_On_Screen()
    {
        // 描き直しで遅れたフレームのあとでも、画面に出ていた位置から動き直して飛ばない
        var slide = new OverviewSpaceSlide(W, 38, direction: +1, nowMs: 0);

        slide.Retarget(+1, nowMs: 150, fromCamera: 0.3);

        Assert.Equal(0.3, slide.CameraAt(150), 9);
        Assert.True(slide.CameraAt(160) > 0.3);
        Assert.Equal(2.0, slide.CameraAt(150 + OverviewSpaceSlide.DurationMs));
    }

    [Fact]
    public void Reversing_Mid_Slide_Heads_Back_To_The_Face_Still_On_Screen()
    {
        var slide = new OverviewSpaceSlide(W, 38, direction: +1, nowMs: 0);
        var before = slide.CameraAt(120);

        var target = slide.Retarget(-1, nowMs: 120);

        Assert.Equal(0, target);
        Assert.Equal(before, slide.CameraAt(120), 9);
        Assert.Equal(0.0, slide.CameraAt(120 + OverviewSpaceSlide.DurationMs));
        Assert.Equal((0, 1), slide.ReachableSlots(120));
    }

    [Fact]
    public void Visible_Slots_Are_The_Faces_Under_The_Camera()
    {
        Assert.Equal([0], OverviewSpaceSlide.VisibleSlots(0.0));
        Assert.Equal([0, 1], OverviewSpaceSlide.VisibleSlots(0.4));
        Assert.Equal([-1, 0], OverviewSpaceSlide.VisibleSlots(-0.3));
        Assert.Equal([2], OverviewSpaceSlide.VisibleSlots(2.0));
    }

    [Fact]
    public void Thumbnail_Fully_Inside_Keeps_Its_Rect_And_Whole_Source()
    {
        var clip = ThumbnailClip.Clip(new LayoutRect(100, 200, 400, 300), 1600, 1200, new LayoutRect(0, 60, W, 1020));

        Assert.Equal((new LayoutRect(100, 200, 400, 300), new LayoutRect(0, 0, 1600, 1200)), clip);
    }

    [Fact]
    public void Thumbnail_Crossing_The_Left_Edge_Shows_Only_The_Matching_Part_Of_The_Window()
    {
        // 表示先の左 1/4 が画面外。元画像も左 1/4 を落とし、縮尺は変えない
        var clip = ThumbnailClip.Clip(new LayoutRect(-100, 200, 400, 300), 1600, 1200, new LayoutRect(0, 60, W, 1020));

        Assert.NotNull(clip);
        var (dest, src) = clip.Value;
        Assert.Equal(new LayoutRect(0, 200, 300, 300), dest);
        Assert.Equal(new LayoutRect(400, 0, 1200, 1200), src);
        Assert.Equal((double)dest.Width / dest.Height, (double)src.Width / src.Height, 3);
    }

    [Fact]
    public void Thumbnail_Is_Cut_At_The_Bottom_Of_The_Spaces_Bar_And_The_Right_Edge()
    {
        var clip = ThumbnailClip.Clip(new LayoutRect(1800, 40, 240, 120), 960, 480, new LayoutRect(0, 60, W, 1020));

        Assert.NotNull(clip);
        var (dest, src) = clip.Value;
        Assert.Equal(new LayoutRect(1800, 60, 120, 100), dest);
        Assert.Equal(new LayoutRect(0, 80, 480, 400), src);
    }

    [Fact]
    public void Thumbnail_Outside_The_Screen_Is_Hidden()
    {
        Assert.Null(ThumbnailClip.Clip(new LayoutRect(W + 38, 200, 400, 300), 1600, 1200, new LayoutRect(0, 60, W, 1020)));
        Assert.Null(ThumbnailClip.Clip(new LayoutRect(-400, 200, 400, 300), 1600, 1200, new LayoutRect(0, 60, W, 1020)));
    }
}
