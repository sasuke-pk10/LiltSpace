using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class OverviewAnimationTests
{
    private static readonly MonitorInfo Monitor = new(
        @"\\.\DISPLAY1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1032), true, 1.0);

    private static OverviewState State(int spaceCount, MonitorInfo? monitor = null) =>
        new(monitor ?? Monitor,
            Enumerable.Range(0, spaceCount).Select(i => new SpaceCardInfo(10 + i, i, 0, IsActive: i == spaceCount - 1)).ToList(),
            [],
            CanAddSpace: true,
            CanRemoveActiveSpace: true);

    private static (OverviewState State, OverviewLayout Layout) Snapshot(int spaceCount, MonitorInfo? monitor = null)
    {
        var state = State(spaceCount, monitor);
        return (state, OverviewLayoutCalculator.Compute(state));
    }

    [Fact]
    public void Adding_One_Space_Animates_The_New_Card()
    {
        var (fromState, from) = Snapshot(2);
        var (toState, to) = Snapshot(3);

        var anim = SpaceAppearAnimation.TryStart(fromState, from, toState, to);

        Assert.NotNull(anim);
        Assert.Equal(12, anim.NewSpaceId);
    }

    [Fact]
    public void Other_Changes_Do_Not_Animate()
    {
        var (twoState, two) = Snapshot(2);
        var (threeState, three) = Snapshot(3);
        var (fourState, four) = Snapshot(4);
        var otherMonitor = Monitor with { WorkArea = new PixelRect(0, 0, 1920, 1040) };
        var (movedState, moved) = Snapshot(3, otherMonitor);

        Assert.Null(SpaceAppearAnimation.TryStart(threeState, three, twoState, two));
        Assert.Null(SpaceAppearAnimation.TryStart(twoState, two, fourState, four));
        Assert.Null(SpaceAppearAnimation.TryStart(twoState, two, movedState, moved));
        Assert.Null(SpaceAppearAnimation.TryStart(null, null, threeState, three));
    }

    [Fact]
    public void Adding_A_Space_That_Turns_The_Page_Does_Not_Animate()
    {
        var count = 2;
        while (Snapshot(count + 1).Layout.FirstVisibleSpaceIndex == 0) count++;
        var (fromState, from) = Snapshot(count);
        var (toState, to) = Snapshot(count + 1);

        Assert.Null(SpaceAppearAnimation.TryStart(fromState, from, toState, to));
    }

    [Fact]
    public void Existing_Cards_And_The_Add_Button_Slide_From_Their_Old_Places_To_The_New_Ones()
    {
        var (fromState, from) = Snapshot(2);
        var (toState, to) = Snapshot(3);
        var anim = SpaceAppearAnimation.TryStart(fromState, from, toState, to)!;
        var card = to.SpaceCards.First(c => c.SpaceId == 10);
        var oldCard = from.SpaceCards.First(c => c.SpaceId == 10);

        Assert.Equal(oldCard.Rect, anim.CardRect(card, 0));
        Assert.Equal(card.Rect, anim.CardRect(card, 1));
        Assert.Equal(oldCard.PreviewRect, anim.PreviewRect(card, 0));
        Assert.Equal(from.AddSpaceRect, anim.AddSpaceRect(0));
        Assert.Equal(to.AddSpaceRect, anim.AddSpaceRect(1));
        Assert.NotEqual(from.AddSpaceRect, to.AddSpaceRect);
    }

    [Fact]
    public void New_Card_Fades_In_And_Grows_Up_Into_Its_Place()
    {
        var (fromState, from) = Snapshot(2);
        var (toState, to) = Snapshot(3);
        var anim = SpaceAppearAnimation.TryStart(fromState, from, toState, to)!;
        var final = to.SpaceCards.First(c => c.SpaceId == 12).Rect;

        var start = anim.NewCardRect(0);
        Assert.Equal(0, anim.NewCardAlpha(0));
        Assert.True(start.Width < final.Width && start.Height < final.Height);
        Assert.True(start.CenterY > final.CenterY);

        Assert.Equal(255, anim.NewCardAlpha(1));
        Assert.Equal(final, anim.NewCardRect(1));
    }

    [Fact]
    public void A_Resync_With_The_Same_Layout_Keeps_The_Animation_But_A_Change_Does_Not()
    {
        var (fromState, from) = Snapshot(2);
        var (toState, to) = Snapshot(3);
        var anim = SpaceAppearAnimation.TryStart(fromState, from, toState, to)!;

        var resynced = State(3) with
        {
            Spaces = State(3).Spaces.Select(s => s.SpaceId == 12 ? s with { WindowCount = 1, WindowHandles = [501] } : s).ToList(),
            Windows = [new WindowCardInfo(501, "メモ帳", "notepad", 800, 600)],
        };

        Assert.True(anim.TargetsSameLayout(OverviewLayoutCalculator.Compute(State(3))));
        Assert.True(anim.TargetsSameLayout(OverviewLayoutCalculator.Compute(resynced)));
        Assert.False(anim.TargetsSameLayout(OverviewLayoutCalculator.Compute(State(4))));
    }

    [Fact]
    public void A_Space_Dropped_Into_An_Open_Gap_Starts_From_Where_The_Cards_Are_Shown()
    {
        var (fromState, from) = Snapshot(2);
        var (toState, to) = Snapshot(3);
        var pitch = to.SpaceCards[1].Rect.X - to.SpaceCards[0].Rect.X;
        var cardDx = new Dictionary<int, double> { [10] = -pitch / 2.0, [11] = pitch / 2.0 };
        var shown = SpaceAppearAnimation.Displaced(from, cardDx, pitch / 2.0);

        var anim = SpaceAppearAnimation.TryStart(fromState, shown, toState, to)!;

        var card = to.SpaceCards.First(c => c.SpaceId == 11);
        var shownCard = from.SpaceCards.First(c => c.SpaceId == 11);
        Assert.Equal(shownCard.Rect.X + (int)Math.Round(pitch / 2.0), anim.CardRect(card, 0).X);
        Assert.Equal(shownCard.PreviewRect.X + (int)Math.Round(pitch / 2.0), anim.PreviewRect(card, 0).X);
        Assert.Equal(from.AddSpaceRect!.Value.X + (int)Math.Round(pitch / 2.0), anim.AddSpaceRect(0)!.Value.X);
        Assert.Same(from, SpaceAppearAnimation.Displaced(from, new Dictionary<int, double> { [10] = 0.2 }, 0.3));
    }

    [Fact]
    public void Dropped_Window_Ghost_Ends_Invisible_And_Small_At_The_Target_Preview()
    {
        var target = new PixelRect(400, 20, 560, 110);
        var flight = new GhostFlight(fromCenterX: 900, fromCenterY: 600, fromScale: 0.48, fullWidth: 300, fullHeight: 200, target);

        var start = flight.At(0);
        Assert.Equal((900.0, 600.0, 0.48, 1.0), (start.CenterX, start.CenterY, start.Scale, start.Opacity));

        var end = flight.At(GhostFlight.DurationMs);
        Assert.Equal(480.0, end.CenterX, 3);
        Assert.Equal(65.0, end.CenterY, 3);
        Assert.Equal(0.0, end.Opacity, 3);
        Assert.True(300 * end.Scale <= target.Width && 200 * end.Scale <= target.Height);
        Assert.True(flight.IsFinished(GhostFlight.DurationMs));
        Assert.False(flight.IsFinished(GhostFlight.DurationMs - 1));
    }
}
