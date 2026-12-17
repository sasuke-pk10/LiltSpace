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

/// <summary>アニメーションの緩急。</summary>
public static class Easing
{
    /// <summary>CSS の cubic-bezier(x1, y1, x2, y2) と同じ曲線で、進み具合 t (0..1) を変換する。</summary>
    public static double CubicBezier(double t, double x1, double y1, double x2, double y2)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;

        // x(u) = t となる u をニュートン法で求め、収束しなければ二分法に切り替える
        var u = t;
        for (var i = 0; i < 8; i++)
        {
            var err = Sample(u, x1, x2) - t;
            if (Math.Abs(err) < 1e-7) return Sample(u, y1, y2);
            var d = SampleDerivative(u, x1, x2);
            if (Math.Abs(d) < 1e-7) break;
            u -= err / d;
        }
        double lo = 0, hi = 1;
        u = t;
        for (var i = 0; i < 60; i++)
        {
            var x = Sample(u, x1, x2);
            if (Math.Abs(x - t) < 1e-7) break;
            if (x < t) lo = u;
            else hi = u;
            u = (lo + hi) / 2;
        }
        return Sample(u, y1, y2);
    }

    /// <summary>素早く動き出して長くゆっくり止まる、macOS の Mission Control に近い減速。</summary>
    public static double Settle(double t) => CubicBezier(t, 0.22, 1.0, 0.36, 1.0);

    public static double SmoothStep(double edge0, double edge1, double x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3 - 2 * t);
    }

    private static double Sample(double u, double p1, double p2)
    {
        var v = 1 - u;
        return 3 * v * v * u * p1 + 3 * v * u * u * p2 + u * u * u;
    }

    private static double SampleDerivative(double u, double p1, double p2)
    {
        var v = 1 - u;
        return 3 * v * v * p1 + 6 * v * u * (p2 - p1) + 3 * u * u * (1 - p2);
    }
}

/// <param name="Scale">飛び始めの大きさに対する倍率。</param>
public readonly record struct GhostFlightFrame(double CenterX, double CenterY, double Scale, double Opacity);

/// <summary>
/// ドロップしたウィンドウのゴーストを、移動先スペースのプレビュー中心へ縮めながら吸い込ませる。
/// 位置と大きさは小数のまま返し、描画側で丸めない（中心が 1px 揺れないように）。
/// </summary>
public sealed class GhostFlight
{
    public const int DurationMs = 320;

    /// <summary>最後はプレビューのこの割合まで縮む。</summary>
    public const double EndFitRatio = 0.5;

    /// <summary>この進み具合まではくっきり見せ、残りで溶けるように消す。</summary>
    public const double FadeStart = 0.42;

    private readonly double _fromX, _fromY;
    private readonly double _toX, _toY;

    public double EndScale { get; }

    public GhostFlight(double fromCenterX, double fromCenterY, double fromWidth, double fromHeight, PixelRect target)
    {
        _fromX = fromCenterX;
        _fromY = fromCenterY;
        _toX = target.Left + target.Width / 2.0;
        _toY = target.Top + target.Height / 2.0;
        var fit = Math.Min(target.Width / Math.Max(1.0, fromWidth), target.Height / Math.Max(1.0, fromHeight));
        EndScale = Math.Min(1.0, fit * EndFitRatio);
    }

    public bool IsFinished(double elapsedMs) => elapsedMs >= DurationMs;

    public GhostFlightFrame At(double elapsedMs)
    {
        var t = Math.Clamp(elapsedMs / DurationMs, 0.0, 1.0);
        var e = Easing.Settle(t);
        return new GhostFlightFrame(
            _fromX + (_toX - _fromX) * e,
            _fromY + (_toY - _fromY) * e,
            1.0 + (EndScale - 1.0) * e,
            1.0 - Easing.SmoothStep(FadeStart, 1.0, t));
    }
}
