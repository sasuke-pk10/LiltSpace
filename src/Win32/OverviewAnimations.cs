namespace LiltSpace.Win32;

/// <summary>
/// スペースが 1 つ増えたときだけ、既存カードと「+」を旧位置から新位置へ滑らせ、新しいカードを縮小・透明・少し下から出現させる。
/// ページ送りや複数の増減など、位置の対応が付かない変化ではアニメーションしない。
/// </summary>
public sealed class SpaceAppearAnimation
{
    public const int DurationMs = 230;
    public const double StartScale = 0.84;
    public const int StartOffsetY = 8;

    private readonly OverviewLayout _from;
    private readonly Dictionary<int, SpaceCardLayout> _fromCards;
    private OverviewLayout _to;

    public int NewSpaceId { get; }

    private SpaceAppearAnimation(OverviewLayout from, OverviewLayout to, int newSpaceId)
    {
        _from = from;
        _fromCards = from.SpaceCards.ToDictionary(c => c.SpaceId);
        _to = to;
        NewSpaceId = newSpaceId;
    }

    public static SpaceAppearAnimation? TryStart(OverviewState? fromState, OverviewLayout? from, OverviewState toState, OverviewLayout to)
    {
        if (fromState is null || from is null) return null;
        if (!string.Equals(fromState.Monitor.Id, toState.Monitor.Id, StringComparison.Ordinal)) return null;
        if (fromState.Monitor.WorkArea != toState.Monitor.WorkArea) return null;
        if (from.FirstVisibleSpaceIndex != to.FirstVisibleSpaceIndex) return null;

        var fromIds = fromState.Spaces.Select(s => s.SpaceId).ToHashSet();
        var toIds = toState.Spaces.Select(s => s.SpaceId).ToList();
        if (toIds.Count != fromIds.Count + 1 || !fromIds.All(toIds.Contains)) return null;
        var added = toIds.First(id => !fromIds.Contains(id));
        if (!to.SpaceCards.Any(c => c.SpaceId == added)) return null;
        return new SpaceAppearAnimation(from, to, added);
    }

    /// <summary>同じ配置での再同期ならアニメーションを続け、描画内容だけ新しいレイアウトへ差し替える。</summary>
    public bool TargetsSameLayout(OverviewLayout layout) =>
        layout.Width == _to.Width &&
        layout.Height == _to.Height &&
        layout.FirstVisibleSpaceIndex == _to.FirstVisibleSpaceIndex &&
        layout.AddSpaceRect == _to.AddSpaceRect &&
        layout.SpaceCards.Select(c => (c.SpaceId, c.Rect, c.PreviewRect))
            .SequenceEqual(_to.SpaceCards.Select(c => (c.SpaceId, c.Rect, c.PreviewRect)));

    public void Retarget(OverviewLayout layout) => _to = layout;

    /// <summary>ドラッグで開いた隙間などのずれを足し、いま画面に出ている配置を返す。</summary>
    public static OverviewLayout Displaced(OverviewLayout layout, IReadOnlyDictionary<int, double> cardDx, double addDx)
    {
        var add = (int)Math.Round(addDx);
        if (add == 0 && cardDx.Values.All(dx => (int)Math.Round(dx) == 0)) return layout;
        var cards = layout.SpaceCards.Select(c =>
        {
            var dx = (int)Math.Round(cardDx.GetValueOrDefault(c.SpaceId, 0.0));
            return dx == 0 ? c : c with { Rect = c.Rect with { X = c.Rect.X + dx }, PreviewRect = c.PreviewRect with { X = c.PreviewRect.X + dx } };
        }).ToList();
        var addRect = layout.AddSpaceRect is { } r && add != 0 ? r with { X = r.X + add } : layout.AddSpaceRect;
        return layout with { SpaceCards = cards, AddSpaceRect = addRect };
    }

    public static double Ease(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return 1.0 - Math.Pow(1.0 - t, 3.0);
    }

    public LayoutRect CardRect(SpaceCardLayout card, double t) =>
        card.SpaceId != NewSpaceId && _fromCards.TryGetValue(card.SpaceId, out var f) ? Lerp(f.Rect, card.Rect, Ease(t)) : card.Rect;

    public LayoutRect PreviewRect(SpaceCardLayout card, double t) =>
        card.SpaceId != NewSpaceId && _fromCards.TryGetValue(card.SpaceId, out var f) ? Lerp(f.PreviewRect, card.PreviewRect, Ease(t)) : card.PreviewRect;

    public LayoutRect? AddSpaceRect(double t) =>
        _to.AddSpaceRect is { } target
            ? _from.AddSpaceRect is { } start ? Lerp(start, target, Ease(t)) : target
            : null;

    public LayoutRect NewCardRect(double t)
    {
        var final = _to.SpaceCards.First(c => c.SpaceId == NewSpaceId).Rect;
        var e = Ease(t);
        var scale = StartScale + (1.0 - StartScale) * e;
        var w = (int)Math.Round(final.Width * scale);
        var h = (int)Math.Round(final.Height * scale);
        var dy = (int)Math.Round(StartOffsetY * _to.DpiScale * (1.0 - e));
        return new LayoutRect(
            final.X + (final.Width - w) / 2,
            final.Y + (final.Height - h) / 2 + dy,
            w,
            h);
    }

    public byte NewCardAlpha(double t) => (byte)Math.Round(255 * Ease(t));

    private static LayoutRect Lerp(LayoutRect a, LayoutRect b, double e) => new(
        (int)Math.Round(a.X + (b.X - a.X) * e),
        (int)Math.Round(a.Y + (b.Y - a.Y) * e),
        (int)Math.Round(a.Width + (b.Width - a.Width) * e),
        (int)Math.Round(a.Height + (b.Height - a.Height) * e));
}

public readonly record struct GhostFlightFrame(double CenterX, double CenterY, double Scale, double Opacity);

/// <summary>ドロップしたウィンドウのゴーストを、移動先スペースのプレビュー中心へ縮めながら吸い込ませる。</summary>
public sealed class GhostFlight
{
    public const int DurationMs = 250;
    private const double EndFitRatio = 0.6;

    private readonly double _fromX, _fromY, _fromScale;
    private readonly double _toX, _toY, _toScale;

    public GhostFlight(double fromCenterX, double fromCenterY, double fromScale, int fullWidth, int fullHeight, PixelRect target)
    {
        _fromX = fromCenterX;
        _fromY = fromCenterY;
        _fromScale = fromScale;
        _toX = target.Left + target.Width / 2.0;
        _toY = target.Top + target.Height / 2.0;
        var fit = Math.Min(target.Width / (double)Math.Max(1, fullWidth), target.Height / (double)Math.Max(1, fullHeight));
        _toScale = Math.Min(fromScale, fit) * EndFitRatio;
    }

    public bool IsFinished(double elapsedMs) => elapsedMs >= DurationMs;

    public GhostFlightFrame At(double elapsedMs)
    {
        var t = Math.Clamp(elapsedMs / DurationMs, 0.0, 1.0);
        var e = SpaceAppearAnimation.Ease(t);
        return new GhostFlightFrame(
            _fromX + (_toX - _fromX) * e,
            _fromY + (_toY - _fromY) * e,
            _fromScale + (_toScale - _fromScale) * e,
            1.0 - t * t);
    }
}
