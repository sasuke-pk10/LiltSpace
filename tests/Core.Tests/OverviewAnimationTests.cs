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
        var flight = new GhostFlight(fromCenterX: 900, fromCenterY: 600, fromWidth: 144, fromHeight: 96, target);

        var start = flight.At(0);
        Assert.Equal((900.0, 600.0, 1.0, 1.0), (start.CenterX, start.CenterY, start.Scale, start.Opacity));

        var end = flight.At(GhostFlight.DurationMs);
        Assert.Equal(480.0, end.CenterX, 3);
        Assert.Equal(65.0, end.CenterY, 3);
        Assert.Equal(0.0, end.Opacity, 3);
        Assert.True(144 * end.Scale <= target.Width * GhostFlight.EndFitRatio + 1e-9);
        Assert.True(96 * end.Scale <= target.Height * GhostFlight.EndFitRatio + 1e-9);
        Assert.True(flight.IsFinished(GhostFlight.DurationMs));
        Assert.False(flight.IsFinished(GhostFlight.DurationMs - 1));
    }

    [Fact]
    public void Ghost_Flight_Keeps_Shrinking_Toward_A_Small_Target_Without_Stalling()
    {
        // 小さなプレビューへ落としても、飛行の計算は途中で止まらず 56×40 より小さくまで縮み続ける
        // （描画側の丸めや下限は Win32 依存のため、ここではなく実機の手順書で確かめる）
        var target = new PixelRect(100, 10, 140, 34);
        var flight = new GhostFlight(fromCenterX: 800, fromCenterY: 500, fromWidth: 300, fromHeight: 200, target);
        var endW = 300 * flight.EndScale;
        var endH = 200 * flight.EndScale;
        Assert.True(endW < 56 && endH < 40, $"end size {endW:0.0}x{endH:0.0}");

        var prev = flight.At(0);
        for (var ms = 1; ms <= GhostFlight.DurationMs; ms++)
        {
            var f = flight.At(ms);
            Assert.True(f.Scale < prev.Scale, $"scale stalled at {ms}ms");
            var prevDist = double.Hypot(prev.CenterX - 120, prev.CenterY - 22);
            var dist = double.Hypot(f.CenterX - 120, f.CenterY - 22);
            Assert.True(dist <= prevDist + 1e-9, $"moved away at {ms}ms");
            prev = f;
        }
    }

    [Fact]
    public void Ghost_Flight_Center_Moves_Less_Than_A_Pixel_Per_Frame_Near_The_End()
    {
        // 終盤は 1 フレーム（約 16ms）で 1px 未満しか動かない。計算は小数のまま返し、丸めは描画側に任せない
        var flight = new GhostFlight(fromCenterX: 1200, fromCenterY: 700, fromWidth: 200, fromHeight: 130, new PixelRect(300, 40, 460, 130));
        var a = flight.At(GhostFlight.DurationMs - 32);
        var b = flight.At(GhostFlight.DurationMs - 16);
        var step = double.Hypot(b.CenterX - a.CenterX, b.CenterY - a.CenterY);
        Assert.InRange(step, 1e-6, 1.0);
        Assert.NotEqual(Math.Round(a.CenterX, 6), Math.Round(b.CenterX, 6));
    }

    [Fact]
    public void Ghost_Stays_Visible_Through_The_Flight_And_Melts_Away_At_The_End()
    {
        var flight = new GhostFlight(900, 600, 200, 130, new PixelRect(300, 40, 460, 130));
        Assert.Equal(1.0, flight.At(GhostFlight.DurationMs * GhostFlight.FadeStart).Opacity, 6);
        var last = 1.0;
        for (var ms = 0; ms <= GhostFlight.DurationMs; ms += 8)
        {
            var o = flight.At(ms).Opacity;
            Assert.True(o <= last + 1e-12);
            last = o;
        }
        Assert.True(flight.At(GhostFlight.DurationMs * 0.75).Opacity is > 0.1 and < 0.9);
    }

    [Fact]
    public void Settle_Curve_Starts_Fast_Ends_Slow_And_Is_Monotonic()
    {
        Assert.Equal(0.0, Easing.Settle(0));
        Assert.Equal(1.0, Easing.Settle(1));
        Assert.True(Easing.Settle(0.25) > 0.6, "most of the distance is covered early");
        var prev = 0.0;
        for (var i = 1; i <= 1000; i++)
        {
            var v = Easing.Settle(i / 1000.0);
            Assert.True(v >= prev - 1e-12);
            prev = v;
        }
        Assert.True(Easing.Settle(0.9) > 0.999, "the last tenth is a slow settle");
        // CSS の ease（cubic-bezier(0.25, 0.1, 0.25, 1)）を t=0.5 で評価した既知の値
        Assert.Equal(0.80240, Easing.CubicBezier(0.5, 0.25, 0.1, 0.25, 1.0), 4);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(15)]
    public void A_Space_Can_Be_Dropped_Anywhere_Across_The_Bar_And_Lands_Next_To_The_Nearest_Card(int count)
    {
        var (_, layout) = Snapshot(count);
        var y = layout.TopBarRect.CenterY;
        var first = layout.SpaceCards[0].Index;
        var last = layout.SpaceCards[^1].Index;

        Assert.Equal(first, OverviewLayoutCalculator.HitTestSpaceInsertSlot(layout, 0, y));
        Assert.Equal(last + 1, OverviewLayoutCalculator.HitTestSpaceInsertSlot(layout, layout.Width - 1, y));
        Assert.Equal(last + 1, OverviewLayoutCalculator.HitTestSpaceInsertSlot(layout, layout.CloseOverlayRect.CenterX, y));
        Assert.Equal(first, OverviewLayoutCalculator.HitTestSpaceReorderTarget(layout, 0, y));
        Assert.Equal(last, OverviewLayoutCalculator.HitTestSpaceReorderTarget(layout, layout.Width - 1, y));

        for (var x = 0; x < layout.Width; x += 7)
        {
            Assert.InRange(OverviewLayoutCalculator.HitTestSpaceInsertSlot(layout, x, y), first, last + 1);
        }

        // バーから離れたステージの上は、これまでどおり取り消し
        Assert.Equal(-1, OverviewLayoutCalculator.HitTestSpaceInsertSlot(layout, layout.Width / 2, layout.StageRect.CenterY));
        Assert.Equal(-1, OverviewLayoutCalculator.HitTestSpaceReorderTarget(layout, layout.Width / 2, layout.StageRect.CenterY));
    }

    [Fact]
    public void A_Dropped_Space_Flies_From_The_Cursor_Onto_Its_Card_And_Hands_Over_Without_A_Gap()
    {
        var (fromState, from) = Snapshot(2);
        var (toState, to) = Snapshot(3);
        var card = to.SpaceCards.First(c => c.SpaceId == 12).Rect;
        var anim = SpaceAppearAnimation.TryLand(fromState, from, toState, to, 12)!;
        var flight = GhostFlight.Landing(1800, 90, card.Width * 1.06, card.Height * 1.06, new PixelRect(card.X, card.Y, card.Right, card.Bottom));

        Assert.Equal((1800.0, 90.0, 1.0, 1.0), (flight.At(0).CenterX, flight.At(0).CenterY, flight.At(0).Scale, flight.At(0).Opacity));
        Assert.Equal(0, anim.NewCardAlpha(0));

        for (var ms = 0; ms <= flight.LengthMs; ms++)
        {
            var ghost = flight.At(ms);
            var t = Math.Min(1.0, ms / (double)anim.LengthMs);
            var alpha = anim.NewCardAlpha(t);
            Assert.Equal(card, anim.NewCardRect(t));
            // 飛んでいるカードが薄くなり始めるのは、置き場所のカードの動きが終わってから（小窓の表示は動きが終わるまで止めている）
            Assert.True(ghost.Opacity >= 1.0 || (t >= 1.0 && alpha == 255), $"gap at {ms}ms");
            // 置き場所のカードが見え始めるのは、飛んでいるカードがほぼ着いてから
            Assert.True(alpha == 0 || Math.Abs(ghost.CenterX - (card.X + card.Width / 2.0)) < card.Width, $"double at {ms}ms");
        }

        var end = flight.At(flight.LengthMs);
        Assert.Equal(card.X + card.Width / 2.0, end.CenterX, 3);
        Assert.Equal(card.Width, card.Width * 1.06 * end.Scale, 3);
        Assert.Equal(0.0, end.Opacity, 3);
    }

    [Fact]
    public void A_Reordered_Space_Lands_While_The_Other_Cards_Finish_Sliding_From_Where_They_Are_Shown()
    {
        var (fromState, from) = Snapshot(3);
        var toState = fromState with
        {
            Spaces = new[] { 11, 12, 10 }.Select((id, i) => fromState.Spaces.First(s => s.SpaceId == id) with { Index = i }).ToList(),
        };
        var to = OverviewLayoutCalculator.Compute(toState);
        var shown = SpaceAppearAnimation.Displaced(from, new Dictionary<int, double> { [11] = -30 }, 0);

        var anim = SpaceAppearAnimation.TryLand(fromState, shown, toState, to, 10)!;

        var moved = to.SpaceCards.First(c => c.SpaceId == 11);
        Assert.Equal(from.SpaceCards.First(c => c.SpaceId == 11).Rect.X - 30, anim.CardRect(moved, 0).X);
        Assert.Equal(moved.Rect, anim.CardRect(moved, 1));
        Assert.Equal(10, anim.NewSpaceId);
        Assert.Null(SpaceAppearAnimation.TryLand(fromState, shown, toState, to, 99));
    }

    [Fact]
    public void The_Bar_A_Space_Was_Dragged_Out_Of_Closes_Up_From_Where_The_Cards_Are_Shown()
    {
        var (fromState, from) = Snapshot(3);
        var toState = fromState with { Spaces = fromState.Spaces.Skip(1).Select((s, i) => s with { Index = i }).ToList() };
        var to = OverviewLayoutCalculator.Compute(toState);
        var shown = SpaceAppearAnimation.Displaced(from, new Dictionary<int, double> { [11] = -190, [12] = -190 }, -190);

        var anim = SpaceAppearAnimation.TryLand(fromState, shown, toState, to, 10)!;

        var card = to.SpaceCards.First(c => c.SpaceId == 11);
        Assert.Equal(from.SpaceCards.First(c => c.SpaceId == 11).Rect.X - 190, anim.CardRect(card, 0).X);
        Assert.Equal(card.Rect, anim.CardRect(card, 1));
        Assert.Equal(from.AddSpaceRect!.Value.X - 190, anim.AddSpaceRect(0)!.Value.X);
        // 手で移したときだけの動き。カードを消しただけなら動かさない
        Assert.Null(SpaceAppearAnimation.TryStart(fromState, shown, toState, to));
    }

    [Fact]
    public void Landing_On_Another_Page_Keeps_The_Other_Cards_Still()
    {
        var (toState, _) = Snapshot(15);
        var fromState = toState with { Spaces = toState.Spaces.Select(s => s with { IsActive = s.Index == 0 }).ToList() };
        var from = OverviewLayoutCalculator.Compute(fromState);
        var to = OverviewLayoutCalculator.Compute(toState);
        Assert.NotEqual(from.FirstVisibleSpaceIndex, to.FirstVisibleSpaceIndex);

        var anim = SpaceAppearAnimation.TryLand(fromState, from, toState, to, to.SpaceCards[^1].SpaceId)!;
        Assert.All(to.SpaceCards, c => Assert.Equal(c.Rect, anim.CardRect(c, 0)));
    }
}
