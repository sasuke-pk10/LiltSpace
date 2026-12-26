namespace LiltSpace.Win32;

public enum SwipePhase
{
    None,
    Begin,
    Move,
    End,
    Cancel,
}

/// <param name="TimeMs">指がその位置にあった時刻。</param>
/// <param name="OffsetMm">横スワイプと決まった位置からの指の移動量。右が正。</param>
/// <param name="VelocityMmPerSec">離した瞬間の速さ。<see cref="SwipePhase.End"/> のときだけ入る。</param>
/// <param name="Direction">動き始めた向き。右なら 1、左なら -1。<see cref="SwipePhase.Begin"/> のときだけ入る。</param>
public readonly record struct SwipeUpdate(SwipePhase Phase, double TimeMs = 0, double OffsetMm = 0, double VelocityMmPerSec = 0, int Direction = 0);

/// <summary>
/// 決められた本数の指による横スワイプを見分け、指の移動量と離した速さを求める。
/// 置いてあるだけの指（親指など）は、動いていないことで見分けて数えない。
/// </summary>
public sealed class SwipeRecognizer
{
    /// <summary>横スワイプを始めるのに必要な移動量。</summary>
    public const double SlopMm = 2.5;
    /// <summary>一方の向きと見なすのに必要な、もう一方の向きに対する動きの比。</summary>
    public const double DirectionRatio = 1.2;
    /// <summary>指が離れ始めてから、スワイプの終わりと見なすまでの猶予。全部の指は同時には離れない。</summary>
    public const double LiftGraceMs = 60;
    /// <summary>離した速さを求めるときに振り返る時間。</summary>
    public const double VelocityWindowMs = 50;
    /// <summary>何も届かないまま指が離れたものと見なす時間。指を止めている間に報告を止める機種があるので長めにとる。</summary>
    public const double SilenceMs = 8000;
    /// <summary>これだけ報告が空いたら、離した報告を取りこぼしていても、次の指は新しく載ったものと見なす。</summary>
    private const double LostLiftMs = 1000;

    /// <summary>縦の動きと決めて諦めるまでの移動量。置いた直後の指は縦に転がるので、始める側より長くとる。</summary>
    private const double VerticalMm = 6.0;
    /// <summary>指が動いてもその重心が動かないとき、ピンチと決めるまでの移動量。</summary>
    private const double PinchMm = 7.5;
    /// <summary>いちばん動いた指に対して、一緒に動いていると見なす比と、止まっていると見なす比。間なら次のフレームを待つ。</summary>
    private const double MovingRatio = 0.5;
    private const double RestingRatio = 0.3;

    private enum State { Waiting, Tracking, Blocked }

    private readonly int _fingers;
    private readonly Dictionary<int, TouchContact> _landed = [];
    private readonly HashSet<int> _resting = [];
    private readonly Dictionary<int, double> _lastX = [];
    private readonly List<(double DeviceMs, double OffsetMm)> _history = [];
    private State _state;
    private double _offset;
    private double _lastFrameMs;
    private double _lastDeviceMs;
    private double? _liftingSinceMs;
    private double _liftVelocity;

    public SwipeRecognizer(int fingers) => _fingers = fingers;

    public int Fingers => _fingers;
    public bool IsTracking => _state == State.Tracking;
    /// <summary>最後に報告が届いてからの時間。</summary>
    public double SilentMs(double nowMs) => nowMs - _lastFrameMs;

    /// <summary>追い続けるのに必要な本数。止めている間に 1 本が一瞬離れても、画面を手放さない。</summary>
    private int HoldFingers => Math.Max(2, _fingers - 1);

    public SwipeUpdate Process(TouchpadFrame frame)
    {
        // こちらが止まっていて報告がまとめて届いたときは、機器の時計では間が空いていない
        var quietMs = Math.Min(frame.TimeMs - _lastFrameMs, frame.DeviceMs - _lastDeviceMs);
        _lastFrameMs = frame.TimeMs;
        _lastDeviceMs = frame.DeviceMs;
        if (_state == State.Tracking) return Track(frame);
        if (_state == State.Blocked)
        {
            if (frame.Contacts.Count >= _fingers && quietMs < LostLiftMs) return default;
            _state = State.Waiting;
        }
        return Wait(frame);
    }

    /// <summary>フレームが届かない間も呼ぶ。離れかけの指が止まったままの場合と、離した報告を取りこぼした場合を終わらせる。</summary>
    public SwipeUpdate Tick(double nowMs)
    {
        if (_state != State.Tracking) return default;
        if (_liftingSinceMs is double since && nowMs - since >= LiftGraceMs) return Finish(_liftVelocity);
        return nowMs - _lastFrameMs >= SilenceMs ? Cancel() : default;
    }

    /// <summary>途中でやめる。指が離れるまで次のスワイプは始めない。</summary>
    public SwipeUpdate Cancel()
    {
        var wasTracking = _state == State.Tracking;
        Clear();
        _state = State.Blocked;
        return wasTracking ? new SwipeUpdate(SwipePhase.Cancel) : default;
    }

    private SwipeUpdate Wait(TouchpadFrame frame)
    {
        foreach (var id in _landed.Keys.Where(id => frame.Contacts.All(c => c.Id != id)).ToList()) _landed.Remove(id);
        foreach (var c in frame.Contacts)
        {
            if (_landed.ContainsKey(c.Id)) continue;
            // 指は 1 本ずつ順に載る。揃うまでは、載るたびに全員の基準を取り直して同じ条件で比べる
            if (_landed.Count < _fingers)
            {
                foreach (var other in frame.Contacts)
                {
                    if (_landed.ContainsKey(other.Id)) _landed[other.Id] = other;
                }
            }
            _landed[c.Id] = c;
        }
        if (_landed.Count < _fingers) return default;

        var farthest = frame.Contacts.Max(Travelled);
        if (farthest < SlopMm) return default;
        var moving = frame.Contacts.Where(c => Travelled(c) >= farthest * MovingRatio).ToList();
        if (moving.Count > _fingers) return Block();
        if (moving.Count < _fingers || frame.Contacts.Count(c => Travelled(c) > farthest * RestingRatio) > _fingers) return default;

        var dx = moving.Average(c => c.X - _landed[c.Id].X);
        var dy = moving.Average(c => c.Y - _landed[c.Id].Y);
        var moved = Math.Sqrt(dx * dx + dy * dy);
        if (moved < SlopMm) return farthest >= PinchMm ? Block() : default;
        if (Math.Abs(dx) < Math.Abs(dy) * DirectionRatio)
        {
            return moved >= VerticalMm && Math.Abs(dy) >= Math.Abs(dx) * DirectionRatio ? Block() : default;
        }

        Clear();
        _state = State.Tracking;
        _offset = 0;
        _history.Add((frame.DeviceMs, 0));
        foreach (var c in moving) _lastX[c.Id] = c.X;
        foreach (var c in frame.Contacts)
        {
            if (!_lastX.ContainsKey(c.Id)) _resting.Add(c.Id);
        }
        return new SwipeUpdate(SwipePhase.Begin, frame.TimeMs, Direction: dx > 0 ? 1 : -1);
    }

    private double Travelled(TouchContact c)
    {
        var from = _landed[c.Id];
        return Math.Sqrt((c.X - from.X) * (c.X - from.X) + (c.Y - from.Y) * (c.Y - from.Y));
    }

    private SwipeUpdate Track(TouchpadFrame frame)
    {
        double sum = 0;
        var common = 0;
        var held = new List<TouchContact>(_fingers);
        _resting.IntersectWith(frame.Contacts.Select(c => c.Id));
        foreach (var c in frame.Contacts)
        {
            if (!_lastX.TryGetValue(c.Id, out var last)) continue;
            sum += c.X - last;
            common++;
            held.Add(c);
        }
        foreach (var c in frame.Contacts)
        {
            if (_lastX.ContainsKey(c.Id) || _resting.Contains(c.Id)) continue;
            // 一瞬離れて戻った指には、別の番号が付くことがある
            if (held.Count < _fingers) held.Add(c);
            else _resting.Add(c.Id);
        }
        _lastX.Clear();
        foreach (var c in held) _lastX[c.Id] = c.X;

        if (held.Count >= HoldFingers)
        {
            _liftingSinceMs = null;
        }
        else if (_liftingSinceMs is null)
        {
            _liftingSinceMs = frame.TimeMs;
            _liftVelocity = VelocityAt(frame.DeviceMs);
        }
        if (_liftingSinceMs is double since && (held.Count == 0 || frame.TimeMs - since >= LiftGraceMs)) return Finish(_liftVelocity);

        // 離れかけの間も残りの指を追う。ここで止めると、払ったときに画面が一瞬つかえて見える
        if (common > 0) _offset += sum / common;
        _history.Add((frame.DeviceMs, _offset));
        _history.RemoveAll(h => frame.DeviceMs - h.DeviceMs > VelocityWindowMs * 2);
        return new SwipeUpdate(SwipePhase.Move, frame.TimeMs, _offset);
    }

    private SwipeUpdate Finish(double velocity)
    {
        var update = new SwipeUpdate(SwipePhase.End, _lastFrameMs, _offset, velocity);
        Clear();
        _state = State.Waiting;
        return update;
    }

    private SwipeUpdate Block()
    {
        Clear();
        _state = State.Blocked;
        return default;
    }

    /// <summary>直近の動きの速さ。離す前に指を止めていれば 0 になる。</summary>
    private double VelocityAt(double deviceMs)
    {
        var first = -1;
        for (var i = 0; i < _history.Count; i++)
        {
            if (deviceMs - _history[i].DeviceMs <= VelocityWindowMs) { first = i; break; }
        }
        if (first < 0 || first == _history.Count - 1) return 0;
        var (t0, x0) = _history[first];
        var (t1, x1) = _history[^1];
        return t1 - t0 < 1 ? 0 : (x1 - x0) / (t1 - t0) * 1000.0;
    }

    private void Clear()
    {
        _landed.Clear();
        _resting.Clear();
        _lastX.Clear();
        _history.Clear();
        _liftingSinceMs = null;
    }
}
