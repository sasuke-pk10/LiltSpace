namespace LiltSpace.Win32;

/// <summary>
/// 指の移動量を画面の位置へ写す。位置は「枠」で表し、0 がスワイプを始めたスペース、±1 が隣。
/// 指を右へ動かすと画面も右へ動き、左のスペース（-1）が見えてくる。
/// </summary>
public sealed class SwipeMotion
{
    /// <summary>隣のスペースがない側へ引っ張ったときに、画面がずれる上限（画面幅に対する比）。</summary>
    public const double EdgeLimit = 0.14;
    /// <summary>端で引っ張り始めたときの、指に対する画面の動きの比。</summary>
    private const double EdgeSlope = 0.5;
    /// <summary>これより速く離したら、位置によらず動いている向きへ進める（枠/秒）。</summary>
    private const double FlickSpeed = 0.75;

    private readonly double _travelMm;
    private readonly double _rawStart;
    private readonly int _min;
    private readonly int _max;
    private readonly int _carried;

    /// <param name="travelMm">隣のスペースまで動かすのに必要な指の移動量。</param>
    /// <param name="startCamera">始まりの位置。まだ動いている画面を捕まえたときは 0 以外になる。</param>
    /// <param name="carried">直前のスワイプで切り替えが決まり、まだその向きへ動いている途中なら、その向き（±1）。</param>
    public SwipeMotion(double travelMm, double startCamera, bool hasLeft, bool hasRight, int carried = 0)
    {
        _travelMm = travelMm;
        _carried = carried;
        _min = hasLeft ? -1 : 0;
        _max = hasRight ? 1 : 0;
        _rawStart = Unresist(startCamera);
    }

    public double CameraFor(double offsetMm) => Resist(_rawStart - offsetMm / _travelMm);

    /// <summary>離したときの行き先の枠と、そのときの画面の速さ（枠/秒）。</summary>
    public (int Slot, double Velocity) Release(double offsetMm, double velocityMmPerSec)
    {
        var camera = CameraFor(offsetMm);
        var velocity = -velocityMmPerSec / _travelMm;
        var slot = velocity > FlickSpeed ? (int)Math.Ceiling(camera)
            : velocity < -FlickSpeed ? (int)Math.Floor(camera)
            : (int)Math.Round(camera, MidpointRounding.AwayFromZero);
        // 続けて払ったときは、前の切り替えが着く前でも 1 回につき 1 つ進める
        if (_carried != 0 && velocity * _carried > FlickSpeed && -offsetMm * _carried > 0) slot = _carried;
        // 端の抵抗を受けている間は、画面は指より遅く動いている
        if (camera < _min || camera > _max) velocity *= EdgeSlope;
        return (Math.Clamp(slot, _min, _max), velocity);
    }

    private double Resist(double raw)
    {
        if (raw > _max) return _max + Pull(raw - _max);
        if (raw < _min) return _min - Pull(_min - raw);
        return raw;
    }

    private double Unresist(double camera)
    {
        if (camera > _max) return _max + Unpull(camera - _max);
        if (camera < _min) return _min - Unpull(_min - camera);
        return camera;
    }

    private static double Pull(double x) => EdgeLimit * (1 - 1 / (x * EdgeSlope / EdgeLimit + 1));

    private static double Unpull(double y)
    {
        // 隣がある間に大きく動いた画面を、隣がなくなってから捕まえることがある
        var k = Math.Min(y / EdgeLimit, 0.98);
        return (1 / (1 - k) - 1) * EdgeLimit / EdgeSlope;
    }
}

/// <summary>指を離したあと、その瞬間の速さのまま動き出し、行き過ぎずに枠へ落ち着く動き（臨界減衰のばね）。</summary>
public readonly struct SwipeSettle
{
    /// <summary>ばねの強さ。大きいほど早く落ち着く。</summary>
    private const double Stiffness = 14;
    private const double MaxStiffness = 60;
    /// <summary>残りがこれ以下になったら着いたと見なす（画面幅 2000px で 1px）。</summary>
    private const double Tolerance = 0.0005;

    private readonly double _from;
    private readonly double _to;
    private readonly double _velocity;
    private readonly double _startMs;
    private readonly double _omega;

    public SwipeSettle(double from, double to, double velocityPerSec, double startMs)
    {
        _from = from;
        _to = to;
        _startMs = startMs;
        _velocity = velocityPerSec;
        // 着地点までの距離に対して速すぎると行き過ぎるので、その分だけばねを強くして止める
        var needed = Math.Abs(to - from) < 1e-9 ? 0 : velocityPerSec / (to - from);
        _omega = Math.Clamp(needed, Stiffness, MaxStiffness);
        if (needed > MaxStiffness) _velocity = MaxStiffness * (to - from);
    }

    public double Target => _to;

    public double CameraAt(double nowMs)
    {
        var t = Math.Max(0, (nowMs - _startMs) / 1000.0);
        var d = _to - _from;
        return _to - Math.Exp(-_omega * t) * (d + (_omega * d - _velocity) * t);
    }

    public bool IsFinished(double nowMs)
    {
        var t = (nowMs - _startMs) / 1000.0;
        return _omega * t > 1 && Math.Abs(CameraAt(nowMs) - _to) <= Tolerance;
    }

    /// <summary>枠の番号を振り直しても、同じ絵が同じ場所に見え続けるようにずらす。</summary>
    public SwipeSettle Shift(int slots) => new(_from + slots, _to + slots, _velocity, _startMs);
}

/// <summary>
/// 指の報告と画面の描き直しは周期が違うので、最新の報告をそのまま描くと、一定の速さで動かしても進み方が跳ねる。
/// 報告 1 回分ほど前の時点の指の位置を、前後の報告から求めて描く。
/// 重い処理のあとで報告がまとめて届いたときも、画面を飛ばさずに短い時間で追いつかせる。
/// </summary>
public sealed class SwipeResampler
{
    private const double MinDelayMs = 4;
    private const double MaxDelayMs = 20;
    /// <summary>遅れて届いた分を追いつかせる速さ（残りが約 1/3 になるまでの時間）。</summary>
    private const double CatchUpMs = 40;
    /// <summary>これより遅れて届いたら、間に合わなかったものとして追いつかせる。続けて届く分もひとまとまりと見なす。</summary>
    private const double LateMs = 8;
    private const double BurstMs = 5;

    private readonly List<(double TimeMs, double Offset)> _samples = [];
    /// <summary>報告の間隔。機種によって違うので、届いた報告から求める。</summary>
    private double _intervalMs = 8;
    private double _behind;
    private double _behindSinceMs;
    private double _burstUntilMs = double.NegativeInfinity;

    private double DelayMs => Math.Clamp(_intervalMs * 1.25, MinDelayMs, MaxDelayMs);

    public void Restart(double timeMs)
    {
        _samples.Clear();
        _samples.Add((timeMs, 0));
        _behind = 0;
    }

    public void Add(double timeMs, double offset, double nowMs)
    {
        if (nowMs - timeMs > DelayMs + LateMs) _burstUntilMs = nowMs + BurstMs;
        if (nowMs > _burstUntilMs)
        {
            Append(timeMs, offset);
            return;
        }
        var shown = At(nowMs);
        Append(timeMs, offset);
        _behind = shown - Follow(nowMs);
        _behindSinceMs = nowMs;
    }

    private void Append(double timeMs, double offset)
    {
        var gap = timeMs - _samples[^1].TimeMs;
        if (gap <= 0)
        {
            _samples[^1] = (_samples[^1].TimeMs, offset);
            return;
        }
        if (gap < 40) _intervalMs += (gap - _intervalMs) * 0.2;
        _samples.Add((timeMs, offset));
        if (_samples.Count > 8) _samples.RemoveAt(0);
    }

    public double At(double nowMs) => Follow(nowMs) + _behind * Math.Exp(-(nowMs - _behindSinceMs) / CatchUpMs);

    private double Follow(double nowMs)
    {
        var t = nowMs - DelayMs;
        for (var i = _samples.Count - 1; i > 0; i--)
        {
            var (t0, x0) = _samples[i - 1];
            var (t1, x1) = _samples[i];
            if (t >= t1) return x1;
            if (t >= t0) return x0 + (x1 - x0) * (t - t0) / (t1 - t0);
        }
        return _samples[0].Offset;
    }
}

/// <summary>
/// 指で動かしている間と、離して落ち着くまでの画面の位置。
/// 切り替えが決まったら <see cref="Rebase"/> で枠を振り直し、0 が常に「いまのスペース」を指すようにする。
/// </summary>
public sealed class SwipeCamera
{
    private SwipeMotion? _motion;
    private SwipeSettle? _settle;
    private readonly SwipeResampler _finger = new();
    private int _carried;

    public double At(double nowMs) =>
        _motion is not null ? _motion.CameraFor(_finger.At(nowMs))
        : _settle is SwipeSettle s && !s.IsFinished(nowMs) ? s.CameraAt(nowMs)
        : _settle?.Target ?? 0;

    public bool IsSettled(double nowMs) => _motion is null && (_settle is not SwipeSettle s || s.IsFinished(nowMs));

    /// <summary>画面をつかむ。まだ動いていれば、その位置から始める。</summary>
    /// <param name="startedMs">指が動き始めた時刻。</param>
    public void Grab(double startedMs, double nowMs, double travelMm, bool hasLeft, bool hasRight)
    {
        var settled = IsSettled(nowMs);
        _motion = new SwipeMotion(travelMm, At(nowMs), hasLeft, hasRight, settled ? 0 : _carried);
        _settle = null;
        _finger.Restart(startedMs);
        _carried = 0;
    }

    /// <param name="timeMs">指がその位置にあった時刻。</param>
    public void Drag(double offsetMm, double timeMs, double nowMs) => _finger.Add(timeMs, offsetMm, nowMs);

    /// <summary>指を離す。返すのは行き先の枠。</summary>
    public int Release(double offsetMm, double velocityMmPerSec, double nowMs)
    {
        if (_motion is null) return 0;
        var (slot, velocity) = _motion.Release(offsetMm, velocityMmPerSec);
        _settle = new SwipeSettle(At(nowMs), slot, velocity, nowMs);
        _motion = null;
        return slot;
    }

    /// <summary>切り替えをやめて、いまのスペースへ戻す。</summary>
    public void Return(double nowMs)
    {
        _settle = new SwipeSettle(At(nowMs), 0, 0, nowMs);
        _motion = null;
        _carried = 0;
    }

    /// <summary>枠 <paramref name="slot"/> のスペースが「いまのスペース」になったので、そこを 0 に振り直す。</summary>
    public void Rebase(int slot)
    {
        if (_settle is SwipeSettle s) _settle = s.Shift(-slot);
        _carried = Math.Sign(slot);
    }
}
