namespace LiltSpace.Win32;

/// <param name="Drop">いま離したときの行き先。</param>
/// <param name="InsertSlot">
/// 新しいスペースを差し込む番号（0 始まり、-1 はなし）。候補地がまだ開いていなければ、ここで止まったときに開く場所。
/// </param>
public readonly record struct WindowDragHit(WindowDropTarget Drop, int InsertSlot);

/// <summary>
/// 一覧でドラッグ中のウィンドウの行き先を、位置だけで決める。カードに重なっていればそのスペース、カードの間・端・余白なら新しいスペース。
/// 横位置は、つかんだ場所で見え方が変わらないよう、カーソルではなく縮小した絵の中心で測る。
/// </summary>
public static class OverviewWindowDrop
{
    /// <summary>カードの左右の端から、新しいスペースの候補地とみなす幅（カード幅に対する割合）。</summary>
    public const double EdgeRatio = 0.2;

    private static readonly WindowDropTarget None = new("none");

    public static WindowDragHit HitTest(OverviewLayout layout, int px, int py, int imageCenterX, bool sameMonitor, int openSlot)
    {
        if (px < 0 || py < 0 || px >= layout.Width || py >= layout.Height) return new(None, -1);

        // 候補地が開いている間は、バーから少しはみ出しても閉じない
        var inBar = openSlot >= 0
            ? OverviewLayoutCalculator.IsInSpaceDragBar(layout, py)
            : layout.SpaceCards.Count > 0 && py < layout.TopBarRect.Bottom;
        if (layout.CloseOverlayRect.Contains(px, py)) return new(None, inBar ? openSlot : -1);

        var active = layout.SpaceCards.FirstOrDefault(c => c.IsActive);
        var stage = sameMonitor || active is null
            ? None
            : new WindowDropTarget("space", active.SpaceId, active.Index, IsStageDrop: true);
        if (!inBar) return new(stage, -1);

        return openSlot >= 0
            ? HitOpenBar(layout, px, py, imageCenterX, sameMonitor, openSlot)
            : HitClosedBar(layout, px, py, imageCenterX, sameMonitor, stage);
    }

    private static WindowDragHit HitClosedBar(OverviewLayout layout, int px, int py, int x, bool sameMonitor, WindowDropTarget stage)
    {
        if (layout.AddSpaceRect is { } add && add.Contains(px, py)) return new(new WindowDropTarget("add_space"), -1);

        var slot = SlotAt(layout.SpaceCards, x);
        if (CardAt(layout, x, sameMonitor) is not { } card) return new(stage, slot);
        var fromEdge = Math.Min(x - card.Rect.X, card.Rect.Right - x);
        return new(IntoCard(card), fromEdge < card.Rect.Width * EdgeRatio ? slot : -1);
    }

    private static WindowDragHit HitOpenBar(OverviewLayout layout, int px, int py, int x, bool sameMonitor, int openSlot)
    {
        // よけたカードの中心を越えたら候補地をその先へ移す。越えたカードは逆側へよけるので、境目で行き来しない
        var slot = openSlot;
        var shown = Opened(layout, slot);
        for (var i = 0; i <= layout.SpaceCards.Count; i++)
        {
            var next = SlotAt(shown.SpaceCards, x);
            if (next == slot) break;
            slot = next;
            shown = Opened(layout, slot);
        }

        if (shown.AddSpaceRect is { } add && add.Contains(px, py)) return new(new WindowDropTarget("add_space"), slot);

        var insert = new WindowDropTarget("insert_space", SpaceIndex: slot);
        if (CardAt(shown, x, sameMonitor) is not { } card) return new(insert, slot);

        // スペースが多くカードがよけきれないときも、候補地のそばのカードの端は候補地のままにする
        var rest = layout.SpaceCards.First(c => c.SpaceId == card.SpaceId).Rect;
        var fromSlot = card.Index >= slot ? x - rest.X : rest.Right - x;
        return new(fromSlot < rest.Width * EdgeRatio ? insert : IntoCard(card), slot);
    }

    private static OverviewLayout Opened(OverviewLayout layout, int slot)
    {
        var (cards, add, _) = OverviewLayoutCalculator.ComputeSpaceDragTargets(layout, incomingInsertSlot: slot);
        return SpaceAppearAnimation.Displaced(layout, cards, add);
    }

    private static int SlotAt(IReadOnlyList<SpaceCardLayout> cards, int x) =>
        cards[0].Index + cards.Count(c => c.Rect.CenterX < x);

    /// <summary>中心が重なっていて、ウィンドウを入れられるカード。同じモニターの表示中スペースは、元の場所なので除く。</summary>
    private static SpaceCardLayout? CardAt(OverviewLayout layout, int x, bool sameMonitor) =>
        layout.SpaceCards.FirstOrDefault(c => x >= c.Rect.X && x < c.Rect.Right && !(sameMonitor && c.IsActive));

    private static WindowDropTarget IntoCard(SpaceCardLayout card) => new("space", card.SpaceId, card.Index);
}
