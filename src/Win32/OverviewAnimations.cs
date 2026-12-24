namespace LiltSpace.Win32;

/// <summary>
/// スペースが 1 つ増えたときだけ、既存カードと「+」を旧位置から新位置へ滑らせ、新しいカードを縮小・透明・少し下から出現させる。
/// ページ送りや複数の増減など、位置の対応が付かない変化ではアニメーションしない。
/// ドラッグして離したスペースでは、飛んでくるゴーストが着くまでカードを隠し、ゴーストの下で完成させてから入れ替わる。
/// </summary>
public sealed class SpaceAppearAnimation
{
    public const int DurationMs = 230;
    public const double StartScale = 0.84;
    public const int StartOffsetY = 8;

    private readonly OverviewLayout _from;
    private readonly Dictionary<int, SpaceCardLayout> _fromCards;
    private readonly bool _landing;
    private OverviewLayout _to;

    public int NewSpaceId { get; }
    public int LengthMs => _landing ? GhostFlight.LandingFadeStartMs : DurationMs;

    private SpaceAppearAnimation(OverviewLayout from, OverviewLayout to, int newSpaceId, bool landing = false)
    {
        _landing = landing;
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

    /// <summary>
    /// ドラッグして離したスペースの着地。ページが変わったときは、ほかのカードは滑らせない。
    /// 移動元のバーのように、離したスペースのカードがなくなる側では、残りのカードを詰める動きだけにする。
    /// </summary>
    public static SpaceAppearAnimation? TryLand(OverviewState? fromState, OverviewLayout? from, OverviewState toState, OverviewLayout to, int spaceId)
    {
        if (fromState is null || from is null) return null;
        if (fromState.Monitor.Id != toState.Monitor.Id || fromState.Monitor.WorkArea != toState.Monitor.WorkArea) return null;
        var samePage = from.FirstVisibleSpaceIndex == to.FirstVisibleSpaceIndex;
        var arrives = to.SpaceCards.Any(c => c.SpaceId == spaceId);
        var leaves = samePage && from.SpaceCards.Any(c => c.SpaceId == spaceId);
        if (!arrives && !leaves) return null;
        return new SpaceAppearAnimation(samePage ? from : to, to, spaceId, landing: true);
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
        if (_landing) return final;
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

    public byte NewCardAlpha(double t) => (byte)Math.Round(255 * (_landing
        ? Easing.SmoothStep(GhostFlight.LandingRevealStartMs / (double)LengthMs, 1.0, t)
        : Ease(t)));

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
/// ドロップしたスペースのゴーストは、置き場所のカードと同じ大きさにして重ねる（<see cref="Landing"/>）。
/// 位置と大きさは小数のまま返し、描画側で丸めない（中心が 1px 揺れないように）。
/// </summary>
public sealed class GhostFlight
{
    public const int DurationMs = 320;

    /// <summary>最後はプレビューのこの割合まで縮む。</summary>
    public const double EndFitRatio = 0.5;

    /// <summary>この進み具合まではくっきり見せ、残りで溶けるように消す。</summary>
    public const double FadeStart = 0.42;

    public const int LandingDurationMs = 380;

    /// <summary>スペースの着地で、置き場所のカードを出し始める時刻。ゴーストはほぼ着いている。</summary>
    public const int LandingRevealStartMs = 160;

    /// <summary>スペースの着地で、置き場所のカードが小窓まで出そろい、ゴーストが消え始める時刻。</summary>
    public const int LandingFadeStartMs = 240;

    private readonly double _fromX, _fromY;
    private readonly double _toX, _toY;
    private readonly double _fadeStart;

    public int LengthMs { get; }

    public double EndScale { get; }

    public GhostFlight(double fromCenterX, double fromCenterY, double fromWidth, double fromHeight, PixelRect target)
        : this(fromCenterX, fromCenterY, fromWidth, fromHeight, target, EndFitRatio, DurationMs, FadeStart)
    {
    }

    public static GhostFlight Landing(double fromCenterX, double fromCenterY, double fromWidth, double fromHeight, PixelRect card) =>
        new(fromCenterX, fromCenterY, fromWidth, fromHeight, card, endFitRatio: 1.0, LandingDurationMs, LandingFadeStartMs / (double)LandingDurationMs);

    private GhostFlight(
        double fromCenterX, double fromCenterY, double fromWidth, double fromHeight, PixelRect target, double endFitRatio, int lengthMs, double fadeStart)
    {
        LengthMs = lengthMs;
        _fadeStart = fadeStart;
        _fromX = fromCenterX;
        _fromY = fromCenterY;
        _toX = target.Left + target.Width / 2.0;
        _toY = target.Top + target.Height / 2.0;
        var fit = Math.Min(target.Width / Math.Max(1.0, fromWidth), target.Height / Math.Max(1.0, fromHeight));
        EndScale = Math.Min(1.0, fit * endFitRatio);
    }

    public bool IsFinished(double elapsedMs) => elapsedMs >= LengthMs;

    public GhostFlightFrame At(double elapsedMs)
    {
        var t = Math.Clamp(elapsedMs / LengthMs, 0.0, 1.0);
        var e = Easing.Settle(t);
        return new GhostFlightFrame(
            _fromX + (_toX - _fromX) * e,
            _fromY + (_toY - _fromY) * e,
            1.0 + (EndScale - 1.0) * e,
            1.0 - Easing.SmoothStep(_fadeStart, 1.0, t));
    }
}

/// <summary>スペースどうしの境目に挟む黒い縦帯。一覧の中でも通常の切替でも同じ見た目にする。</summary>
public static class SpaceGutter
{
    public const int BasePx = 38;
    public const int MinPx = 24;

    /// <summary>#000000（COLORREF 0x00BBGGRR）。</summary>
    public const uint ColorRef = 0x00000000;

    public static int Width(double dpiScale) => Math.Max(MinPx, (int)Math.Round(BasePx * dpiScale));
}

/// <summary>
/// 一覧表示中の横スライド。各スペースの面を横一列の「枠」に並べ、カメラ（枠の番号を小数で表した位置）を動かして表示する。
/// 最初の面は枠 0、切替先は ±1、続けて切り替えるたびに今の行き先から 1 枠ずつ伸ばす。
/// 切替の途中で次の切替が来ても、その時点のカメラ位置から動き直すので途切れない。
/// </summary>
public sealed class OverviewSpaceSlide
{
    public const int DurationMs = 300;

    private double _from;
    private double _to;
    private double _startMs;
    /// <summary>続けて切り替えたときの出だしの傾き（進み具合の初速）。最初の切替では NaN（既定の曲線）。</summary>
    private double _startSlope = double.NaN;

    /// <summary>隣の面までの距離（面の幅＋黒帯の幅）。</summary>
    public int Travel { get; }
    public int TargetSlot { get; private set; }

    public OverviewSpaceSlide(int faceWidth, int gutterWidth, int direction, double nowMs)
    {
        Travel = faceWidth + gutterWidth;
        _from = 0;
        TargetSlot = Math.Sign(direction);
        _to = TargetSlot;
        _startMs = nowMs;
    }

    public static double Ease(double t) => Easing.CubicBezier(t, 0.32, 0.04, 0.28, 1.0);

    /// <summary>出だしの傾き <paramref name="slope"/> で動き出し、傾き 0 で着く 3 次曲線。0〜3 の傾きなら行き過ぎない。</summary>
    public static double ContinueEase(double slope, double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        return ((slope - 2) * t + (3 - 2 * slope)) * t * t + slope * t;
    }

    public double CameraAt(double nowMs)
    {
        var t = Math.Clamp((nowMs - _startMs) / DurationMs, 0.0, 1.0);
        var eased = double.IsNaN(_startSlope) ? Ease(t) : ContinueEase(_startSlope, t);
        return _from + (_to - _from) * eased;
    }

    public bool IsFinished(double nowMs) => nowMs - _startMs >= DurationMs;

    /// <summary>
    /// 今のカメラ位置から、行き先の隣の枠へ向けて動き直す。新しい行き先の枠を返す。
    /// <paramref name="fromCamera"/> には最後に画面へ出した位置を渡す（描き直しで遅れた分だけ飛ばないように）。
    /// </summary>
    public int Retarget(int direction, double nowMs, double? fromCamera = null)
    {
        // 今の速さ（枠/ms）を出だしに引き継ぎ、押すたびに減速して脈打たないようにする。逆向きなら止まってから戻る
        var speed = CameraAt(nowMs) - CameraAt(nowMs - 1);
        _from = fromCamera ?? CameraAt(nowMs);
        TargetSlot += Math.Sign(direction);
        _to = TargetSlot;
        _startMs = nowMs;
        var distance = _to - _from;
        _startSlope = Math.Abs(distance) < 1e-6 ? 0 : Math.Clamp(speed * DurationMs / distance, 0.0, 3.0);
        return TargetSlot;
    }

    /// <summary>枠の左端の画面 X。隣り合う枠の差が常にちょうど Travel になるよう、四捨五入は切り捨て基準で行う。</summary>
    public int FaceX(int slot, double camera) => (int)Math.Floor((slot - camera) * Travel + 0.5);

    /// <summary>カメラ位置で画面に掛かる枠（1 つか 2 つ）。</summary>
    public static IReadOnlyList<int> VisibleSlots(double camera)
    {
        var lo = (int)Math.Floor(camera);
        var hi = (int)Math.Ceiling(camera);
        return lo == hi ? [lo] : [lo, hi];
    }

    /// <summary>これからの動きで画面に掛かりうる枠の範囲。範囲外の面は解放してよい。</summary>
    public (int Min, int Max) ReachableSlots(double nowMs)
    {
        var c = CameraAt(nowMs);
        return ((int)Math.Floor(Math.Min(c, _to)), (int)Math.Ceiling(Math.Max(c, _to)));
    }
}

/// <summary>DWM サムネイルの表示先と元画像の範囲を、見える領域に合わせて同じ比率で切り詰める。</summary>
public static class ThumbnailClip
{
    /// <returns>見える部分がなければ null。</returns>
    public static (LayoutRect Dest, LayoutRect Source)? Clip(LayoutRect dest, int sourceWidth, int sourceHeight, LayoutRect visible)
    {
        if (dest.Width <= 0 || dest.Height <= 0 || sourceWidth <= 0 || sourceHeight <= 0) return null;
        var left = Math.Max(dest.X, visible.X);
        var top = Math.Max(dest.Y, visible.Y);
        var right = Math.Min(dest.Right, visible.Right);
        var bottom = Math.Min(dest.Bottom, visible.Bottom);
        if (right <= left || bottom <= top) return null;

        var sx0 = (int)Math.Round((left - dest.X) * (double)sourceWidth / dest.Width);
        var sy0 = (int)Math.Round((top - dest.Y) * (double)sourceHeight / dest.Height);
        var sx1 = (int)Math.Round((right - dest.X) * (double)sourceWidth / dest.Width);
        var sy1 = (int)Math.Round((bottom - dest.Y) * (double)sourceHeight / dest.Height);
        if (sx1 <= sx0 || sy1 <= sy0) return null;
        return (new LayoutRect(left, top, right - left, bottom - top), new LayoutRect(sx0, sy0, sx1 - sx0, sy1 - sy0));
    }
}

/// <summary>
/// クリックしたスペースのカードから、そのスペースの画面全体へ広げて一覧を閉じる動き。
/// 進み具合 1 で面は作業領域全体に、各ウィンドウは実際の位置と大きさにちょうど重なる。
/// </summary>
public static class ExpandCloseGeometry
{
    public const int DurationMs = 250;

    /// <summary>この進み具合までに、切替前のスペースのライブサムネイルを消し終える。</summary>
    public const double OutgoingFadeEnd = 0.3;

    public static double Ease(double t) => Easing.Settle(t);

    public static LayoutRect FaceRect(LayoutRect from, int width, int height, double eased)
    {
        var e = Math.Clamp(eased, 0.0, 1.0);
        var x = from.X * (1 - e);
        var y = from.Y * (1 - e);
        var r = from.Right + (width - from.Right) * e;
        var b = from.Bottom + (height - from.Bottom) * e;
        var ix = (int)Math.Round(x);
        var iy = (int)Math.Round(y);
        return new LayoutRect(ix, iy, Math.Max(1, (int)Math.Round(r) - ix), Math.Max(1, (int)Math.Round(b) - iy));
    }

    /// <summary>
    /// 作業領域上のウィンドウ位置を、面の中へ同じ比率で写す。作業領域からはみ出す分もそのまま写し、切り詰めは
    /// <see cref="ThumbnailClip"/> に任せる（はみ出しを詰めると最大化ウィンドウの着地がずれる）。
    /// </summary>
    public static LayoutRect ProjectWindow(PixelRect window, PixelRect workArea, LayoutRect face)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return face;
        var sx = face.Width / (double)workArea.Width;
        var sy = face.Height / (double)workArea.Height;
        var x0 = (int)Math.Round(face.X + (window.Left - workArea.Left) * sx);
        var y0 = (int)Math.Round(face.Y + (window.Top - workArea.Top) * sy);
        var x1 = (int)Math.Round(face.X + (window.Right - workArea.Left) * sx);
        var y1 = (int)Math.Round(face.Y + (window.Bottom - workArea.Top) * sy);
        return new LayoutRect(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
    }

    public static float CornerRadius(float startRadius, double eased) => startRadius * (float)(1 - Math.Clamp(eased, 0.0, 1.0));

    /// <summary>一覧の暗幕・バーの不透明度（0〜255）。</summary>
    public static byte OverviewAlpha(double eased) => (byte)Math.Round(255 * (1 - Math.Clamp(eased, 0.0, 1.0)));

    public static byte OutgoingThumbnailOpacity(double eased) =>
        (byte)Math.Round(255 * (1 - Math.Clamp(eased / OutgoingFadeEnd, 0.0, 1.0)));
}
