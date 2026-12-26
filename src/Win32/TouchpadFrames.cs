namespace LiltSpace.Win32;

/// <summary>タッチパッドに触れている指 1 本。位置は左上からの mm。</summary>
public readonly record struct TouchContact(int Id, double X, double Y);

/// <summary>ある時点で触れている指すべて。指が離れたフレームでは空になる。</summary>
public sealed record TouchpadFrame(double TimeMs, IReadOnlyList<TouchContact> Contacts)
{
    /// <summary>機器の時計での時刻。差だけに意味がある。知らせがまとめて遅れて届いてもずれないので、速さはこれで測る。</summary>
    public double DeviceMs { get; init; } = TimeMs;
}

/// <summary>HID レポート 1 件に入っている指の枠。</summary>
public readonly record struct TouchSlot(int Id, bool Tip, bool Confident, double X, double Y);

/// <summary>
/// 機器の時計をこちらの時計に合わせる。知らせは遅れて届くことはあっても早く届くことはないので、いちばん早い到着に合わせ、
/// 時計の進み方の違いは少しずつ追いかける。
/// </summary>
public sealed class DeviceClock
{
    /// <summary>機器の時計がこちらより遅れていくとき、1ms あたりに追いかける量。</summary>
    private const double CatchUpRate = 0.01;
    /// <summary>これ以上遅れて届いたら、間が空いたものとして合わせ直す。</summary>
    private const double MaxLagMs = 250;

    private double _offset = double.NaN;
    private double _lastDevice;
    private double _lastLocal;

    public double ToLocal(double deviceMs, double arrivalMs)
    {
        var lag = arrivalMs - deviceMs;
        if (double.IsNaN(_offset) || lag - _offset > MaxLagMs || deviceMs < _lastDevice)
        {
            _offset = lag;
            _lastLocal = double.NegativeInfinity;
        }
        else
        {
            _offset = Math.Min(lag, _offset + (deviceMs - _lastDevice) * CatchUpRate);
        }
        _lastDevice = deviceMs;
        return _lastLocal = Math.Max(_lastLocal, deviceMs + _offset);
    }
}

/// <summary>
/// HID レポートを「1 時点の指すべて」にまとめる。枠の少ない機種は 1 フレームを複数のレポートに分けて送り、
/// 接触数は最初のレポートにだけ入り、続きは 0 になる（ハイブリッド報告）。
/// </summary>
public sealed class TouchpadFrameAssembler
{
    private readonly List<TouchSlot> _slots = [];
    private int _expected;
    private readonly DeviceClock _clock = new();
    private double _timeMs;
    private double _deviceMs;
    private int? _lastScan;

    /// <param name="contactCount">レポートの接触数。続きのレポートでは 0。</param>
    /// <param name="scanTime">機器の走査時刻（100µs 単位の 16bit）。機器が送らなければ null。</param>
    /// <returns>フレームが揃ったときだけ返す。</returns>
    public TouchpadFrame? Add(int contactCount, int? scanTime, ReadOnlySpan<TouchSlot> slots, double arrivalMs)
    {
        if (contactCount > 0)
        {
            _slots.Clear();
            _expected = contactCount;
            AdvanceClock(scanTime, arrivalMs);
        }
        else if (_expected == 0)
        {
            foreach (var s in slots)
            {
                if (s.Tip) return null;
            }
            AdvanceClock(scanTime, arrivalMs);
            return new TouchpadFrame(_timeMs, []) { DeviceMs = _deviceMs };
        }

        var take = Math.Min(_expected - _slots.Count, slots.Length);
        for (var i = 0; i < take; i++) _slots.Add(slots[i]);
        if (_slots.Count < _expected) return null;

        _expected = 0;
        var touching = new List<TouchContact>(_slots.Count);
        foreach (var s in _slots)
        {
            if (s.Tip && s.Confident) touching.Add(new TouchContact(s.Id, s.X, s.Y));
        }
        return new TouchpadFrame(_timeMs, touching) { DeviceMs = _deviceMs };
    }

    /// <summary>速さの計算がメッセージの到着の揺れに左右されないよう、機器の走査時刻で進める。</summary>
    private void AdvanceClock(int? scanTime, double arrivalMs)
    {
        if (scanTime is not int scan)
        {
            _timeMs = _deviceMs = arrivalMs;
            return;
        }
        if (_lastScan is int last) _deviceMs += ((scan - last) & 0xFFFF) / 10.0;
        _lastScan = scan;
        _timeMs = _clock.ToLocal(_deviceMs, arrivalMs);
    }
}
