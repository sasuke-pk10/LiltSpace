using LiltSpace.Win32;
using Xunit;

namespace Core.Tests;

public class OverviewWindowDropTests
{
    private static OverviewLayout Layout(int count, int active = 0) => OverviewLayoutCalculator.Compute(new OverviewState(
        new MonitorInfo("M1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), IsPrimary: true, DpiScale: 1.25),
        [.. Enumerable.Range(0, count).Select(i => new SpaceCardInfo(10 + i, i, 0, i == active))],
        []));

    private static WindowDragHit Hit(OverviewLayout layout, int imageX, int openSlot = -1, bool sameMonitor = true, int? cursorX = null, int? y = null) =>
        OverviewWindowDrop.HitTest(layout, cursorX ?? Math.Clamp(imageX, 0, layout.Width - 1), y ?? layout.TopBarRect.CenterY, imageX, sameMonitor, openSlot);

    [Fact]
    public void Before_Opening_The_Middle_Of_A_Card_Means_That_Space_And_Edges_Or_Gaps_Offer_A_New_One()
    {
        var layout = Layout(3);
        var card = layout.SpaceCards[1];

        Assert.Equal(new WindowDragHit(new WindowDropTarget("space", 11, 1), -1), Hit(layout, card.Rect.CenterX));

        var leftEdge = Hit(layout, card.Rect.X + 4);
        Assert.Equal(("space", 11, 1), (leftEdge.Drop.Kind, leftEdge.Drop.SpaceId, leftEdge.InsertSlot));
        Assert.Equal(2, Hit(layout, card.Rect.Right - 4).InsertSlot);

        // 隙間と余白は、止まる前に離せば従来どおり取り消し
        Assert.Equal(new WindowDragHit(new WindowDropTarget("none"), 2), Hit(layout, card.Rect.Right + layout.SpaceCardGap / 2));
        Assert.Equal(new WindowDragHit(new WindowDropTarget("none"), 0), Hit(layout, 5));
    }

    [Fact]
    public void The_Current_Space_Is_Not_A_Destination_On_Its_Own_Monitor_But_Is_From_Another()
    {
        var layout = Layout(3, active: 1);
        var x = layout.SpaceCards[1].Rect.CenterX;

        var same = Hit(layout, x);
        Assert.Equal("none", same.Drop.Kind);
        Assert.InRange(same.InsertSlot, 1, 2);
        Assert.Equal(new WindowDragHit(new WindowDropTarget("space", 11, 1), -1), Hit(layout, x, sameMonitor: false));
    }

    [Fact]
    public void The_Picture_Decides_The_Place_Not_The_Point_That_Was_Grabbed()
    {
        var layout = Layout(4);
        var gap = layout.SpaceCards[2].Rect.Right + layout.SpaceCardGap / 2;

        // 窓の左端・右端のどちらをつかんでも、絵が同じ場所にあれば同じ候補地
        Assert.Equal(3, Hit(layout, gap, openSlot: 3, cursorX: gap - 80).InsertSlot);
        Assert.Equal(Hit(layout, gap, openSlot: 3, cursorX: gap - 80), Hit(layout, gap, openSlot: 3, cursorX: gap + 80));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(15)]
    public void Sweeping_The_Open_Slot_Moves_One_Step_At_A_Time_Without_Flicker(int count)
    {
        var layout = Layout(count, active: count / 2);
        var first = layout.SpaceCards[0].Index;
        var end = layout.SpaceCards[^1].Index + 1;

        foreach (var direction in new[] { 1, -1 })
        {
            var slot = direction > 0 ? first : end;
            var changes = 0;
            for (var step = 0; step < layout.Width; step++)
            {
                var x = direction > 0 ? step : layout.Width - 1 - step;
                var hit = Hit(layout, x, slot, cursorX: 1);
                Assert.Contains(hit.InsertSlot - slot, new[] { 0, direction });
                if (hit.InsertSlot != slot) changes++;
                slot = hit.InsertSlot;
                Assert.Equal(hit, Hit(layout, x, slot, cursorX: 1));
            }
            Assert.Equal(direction > 0 ? end : first, slot);
            Assert.Equal(end - first, changes);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(15)]
    public void The_Slot_That_Opens_Stays_Under_The_Picture(int count)
    {
        var layout = Layout(count, active: count / 2);
        for (var x = 0; x < layout.Width; x++)
        {
            var slot = Hit(layout, x, cursorX: 1).InsertSlot;
            if (slot < 0) continue;
            Assert.Equal(new WindowDragHit(new WindowDropTarget("insert_space", SpaceIndex: slot), slot), Hit(layout, x, slot, cursorX: 1));
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    public void With_A_Slot_Open_Every_Other_Space_Can_Still_Be_Chosen_By_Position(int count)
    {
        var layout = Layout(count);
        var reached = new HashSet<int>();
        var slot = 0;
        for (var x = 0; x < layout.Width; x++)
        {
            var hit = Hit(layout, x, slot, cursorX: 1);
            slot = hit.InsertSlot;
            if (hit.Drop.Kind == "space") reached.Add(hit.Drop.SpaceId);
        }
        Assert.Equal(Enumerable.Range(11, count - 1), reached.Order());
    }

    [Fact]
    public void Plus_Button_Keeps_Working_And_Follows_The_Opened_Bar()
    {
        var layout = Layout(3);
        var add = layout.AddSpaceRect!.Value;
        Assert.Equal(new WindowDragHit(new WindowDropTarget("add_space"), -1), Hit(layout, add.CenterX));

        var (_, addDx, _) = OverviewLayoutCalculator.ComputeSpaceDragTargets(layout, incomingInsertSlot: 3);
        Assert.True(addDx > 0);
        Assert.Equal("add_space", Hit(layout, add.CenterX, openSlot: 3, cursorX: add.CenterX + (int)addDx).Drop.Kind);
    }

    [Fact]
    public void Leaving_The_Bar_Closes_The_Slot_With_A_Little_Slack()
    {
        var layout = Layout(3);
        var x = layout.SpaceCards[1].Rect.Right + 4;
        var justBelow = layout.TopBarRect.Bottom + 5;

        Assert.Equal(-1, Hit(layout, x, y: justBelow).InsertSlot);
        Assert.Equal(2, Hit(layout, x, openSlot: 2, y: justBelow).InsertSlot);
        Assert.Equal(new WindowDragHit(new WindowDropTarget("none"), -1), Hit(layout, x, openSlot: 2, y: layout.StageRect.CenterY));

        // 別モニターのステージでは、これまでどおり表示中のスペースへ
        var stage = Hit(layout, x, openSlot: 2, sameMonitor: false, y: layout.StageRect.CenterY);
        Assert.Equal(new WindowDragHit(new WindowDropTarget("space", 10, 0, IsStageDrop: true), -1), stage);
        Assert.Equal("none", Hit(layout, layout.CloseOverlayRect.CenterX, y: layout.CloseOverlayRect.CenterY).Drop.Kind);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(15)]
    public void The_Pocket_Sits_In_The_Gap_Between_Its_Neighbours(int count)
    {
        var layout = Layout(count, active: count / 2);
        for (var i = 1; i < layout.SpaceCards.Count; i++)
        {
            var (dx, _, pocket) = OverviewLayoutCalculator.ComputeSpaceDragTargets(layout, incomingInsertSlot: layout.SpaceCards[i].Index);
            var left = layout.SpaceCards[i - 1];
            var right = layout.SpaceCards[i];
            var middle = (left.Rect.Right + dx[left.SpaceId] + right.Rect.X + dx[right.SpaceId]) / 2;
            Assert.InRange(pocket!.Value.CenterX, middle - 2, middle + 2);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(15)]
    public void Cards_Make_Visible_Room_Even_When_The_Bar_Is_Full(int count)
    {
        var layout = Layout(count, active: count / 2);
        var w = layout.SpaceCards[0].Rect.Width;
        for (var slot = layout.SpaceCards[0].Index; slot <= layout.SpaceCards[^1].Index + 1; slot++)
        {
            var (dx, addDx, pocket) = OverviewLayoutCalculator.ComputeSpaceDragTargets(layout, incomingInsertSlot: slot);
            Assert.True(pocket!.Value.Width >= w * 0.9, $"slot {slot}: pocket {pocket.Value.Width}, card {w}");

            var shown = SpaceAppearAnimation.Displaced(layout, dx, addDx);
            Assert.True(shown.SpaceCards[0].Rect.X >= (layout.PrevPageRect?.Right ?? 0));
            Assert.True(shown.SpaceCards[^1].Rect.Right <= (layout.NextPageRect?.X ?? shown.AddSpaceRect!.Value.X));
            Assert.True(shown.AddSpaceRect!.Value.Right <= layout.CloseOverlayRect.X);
            foreach (var (a, b) in shown.SpaceCards.Zip(shown.SpaceCards.Skip(1)))
            {
                Assert.True(a.Rect.Right - b.Rect.X <= w * OverviewLayoutCalculator.MaxCardOverlapRatio + 2);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Pausing_Far_From_The_Cards_Opens_The_Place_Right_Beside_The_End_Card(int count)
    {
        var layout = Layout(count);
        var after = Layout(count + 1);
        foreach (var (x, slot) in new[] { (0, 0), (layout.SpaceCards[0].Rect.X / 2, 0), (layout.CloseOverlayRect.X - 40, count), (layout.Width - 1, count) })
        {
            Assert.Equal(slot, Hit(layout, x, cursorX: 1).InsertSlot);

            var (dx, addDx, pocket) = OverviewLayoutCalculator.ComputeSpaceDragTargets(layout, incomingInsertSlot: slot);
            var shown = SpaceAppearAnimation.Displaced(layout, dx, addDx);
            var distance = slot == 0
                ? shown.SpaceCards[0].Rect.X - pocket!.Value.Right
                : pocket!.Value.X - shown.SpaceCards[^1].Rect.Right;
            Assert.InRange(distance, 0, layout.SpaceCardGap);

            // 離したあとの新しいカードも、候補地と同じ場所に収まる
            Assert.InRange(after.SpaceCards[slot].Rect.CenterX - pocket.Value.CenterX, -layout.SpaceCardGap, layout.SpaceCardGap);
        }
    }
}
