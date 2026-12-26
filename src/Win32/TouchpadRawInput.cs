using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>
/// 精密タッチパッドの指の位置を Raw Input から読む。ほかのアプリが前面でも届く（RIDEV_INPUTSINK）。
/// 横から読むだけなので、Windows 標準のスワイプ動作は止まらない。管理者権限のウィンドウが前面の間は届かない。
/// </summary>
internal sealed unsafe class TouchpadRawInput
{
    private const ushort PageGeneric = 0x01, PageDigitizer = 0x0D;
    private const ushort UsageTouchpad = 0x05, UsageX = 0x30, UsageY = 0x31;
    private const ushort UsageTip = 0x42, UsageConfidence = 0x47, UsageContactId = 0x51, UsageContactCount = 0x54, UsageScanTime = 0x56;
    /// <summary>大きさを名乗らない機種に当てる、ノート PC の平均的な幅。</summary>
    private const double AssumedWidthMm = 105;

    private sealed class Axis
    {
        public int Min;
        public double MmPerUnit, LengthMm;
    }

    private sealed class Finger
    {
        public ushort Collection;
        public Axis? X, Y;
        public bool HasConfidence;
    }

    private sealed class Device
    {
        public required byte[] Preparsed;
        public required Finger[] Fingers;
        public bool HasScanTime;
        public ushort CountCollection, ScanCollection;
        public readonly TouchpadFrameAssembler Assembler = new();
    }

    private readonly Dictionary<nint, Device?> _devices = [];
    private byte[] _buffer = new byte[1024];
    private TouchSlot[] _slots = [];

    public bool IsEnabled { get; private set; }

    /// <summary>指の位置が揃うたびに、機器のハンドルとともに届く。</summary>
    public Action<nint, TouchpadFrame>? OnFrame { get; set; }
    public Action<string>? OnLog { get; set; }

    public static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    public bool Enable(nint hwnd)
    {
        if (IsEnabled) return true;
        IsEnabled = Register(NativeMethods.RIDEV_INPUTSINK | NativeMethods.RIDEV_DEVNOTIFY, hwnd);
        return IsEnabled;
    }

    public void Disable()
    {
        if (!IsEnabled) return;
        // 解除では宛先に 0 を渡す決まり
        Register(NativeMethods.RIDEV_REMOVE, 0);
        IsEnabled = false;
        _devices.Clear();
    }

    /// <summary>指の位置を読めるタッチパッドがつながっているか。古い方式のものは、Windows にマウスとして見えるので含まれない。</summary>
    public static bool IsPresent()
    {
        var itemSize = (uint)sizeof(NativeMethods.RAWINPUTDEVICELIST);
        uint count = 0;
        if (NativeMethods.GetRawInputDeviceList(null, ref count, itemSize) == uint.MaxValue || count == 0) return false;
        var devices = new NativeMethods.RAWINPUTDEVICELIST[count];
        fixed (NativeMethods.RAWINPUTDEVICELIST* p = devices)
        {
            var got = NativeMethods.GetRawInputDeviceList(p, ref count, itemSize);
            if (got == uint.MaxValue) return false;
            for (uint i = 0; i < got; i++)
            {
                if (p[i].dwType != NativeMethods.RIM_TYPEHID) continue;
                var info = new NativeMethods.RID_DEVICE_INFO_HID { cbSize = (uint)sizeof(NativeMethods.RID_DEVICE_INFO_HID) };
                var size = info.cbSize;
                if (NativeMethods.GetRawInputDeviceInfoW(p[i].hDevice, NativeMethods.RIDI_DEVICEINFO, (byte*)&info, ref size) == uint.MaxValue) continue;
                if (info.usUsagePage == PageDigitizer && info.usUsage == UsageTouchpad && Describe(p[i].hDevice) is not null) return true;
            }
        }
        return false;
    }

    public void OnDeviceRemoved(nint device) => _devices.Remove(device);

    private static bool Register(uint flags, nint hwnd)
    {
        var rid = new NativeMethods.RAWINPUTDEVICE { usUsagePage = PageDigitizer, usUsage = UsageTouchpad, dwFlags = flags, hwndTarget = hwnd };
        return NativeMethods.RegisterRawInputDevices(ref rid, 1, (uint)sizeof(NativeMethods.RAWINPUTDEVICE));
    }

    public void OnInput(nint lParam)
    {
        if (!IsEnabled) return;
        var headerSize = (uint)sizeof(NativeMethods.RAWINPUTHEADER);
        uint size = 0;
        if (NativeMethods.GetRawInputData(lParam, NativeMethods.RID_INPUT, null, ref size, headerSize) != 0 || size == 0) return;
        if (_buffer.Length < size) _buffer = new byte[size];
        fixed (byte* p = _buffer)
        {
            if (NativeMethods.GetRawInputData(lParam, NativeMethods.RID_INPUT, p, ref size, headerSize) != size) return;
            var header = (NativeMethods.RAWINPUTHEADER*)p;
            if (header->dwType != NativeMethods.RIM_TYPEHID || size < headerSize + 8) return;
            var hid = p + headerSize;
            var reportSize = *(uint*)hid;
            var count = *(uint*)(hid + 4);
            if (reportSize == 0 || headerSize + 8 + (ulong)reportSize * count > size) return;
            if (DeviceFor(header->hDevice) is not { } device) return;

            var arrival = NowMs();
            // 1 つの WM_INPUT に複数のレポートが溜まっていることがある
            for (uint i = 0; i < count; i++) ReadReport(header->hDevice, device, hid + 8 + i * reportSize, reportSize, arrival);
        }
    }

    private void ReadReport(nint handle, Device device, byte* report, uint length, double arrivalMs)
    {
        fixed (byte* pre = device.Preparsed)
        {
            if (!Value(PageDigitizer, device.CountCollection, UsageContactCount, pre, report, length, out var contacts)) return;
            int? scan = device.HasScanTime && Value(PageDigitizer, device.ScanCollection, UsageScanTime, pre, report, length, out var s) ? s : null;

            if (_slots.Length < device.Fingers.Length) _slots = new TouchSlot[device.Fingers.Length];
            var n = 0;
            var usages = stackalloc ushort[16];
            foreach (var f in device.Fingers)
            {
                if (!Value(PageDigitizer, f.Collection, UsageContactId, pre, report, length, out var id)) continue;
                Value(PageGeneric, f.Collection, UsageX, pre, report, length, out var x);
                Value(PageGeneric, f.Collection, UsageY, pre, report, length, out var y);
                bool tip = false, confident = !f.HasConfidence;
                uint used = 16;
                if (NativeMethods.HidP_GetUsages(NativeMethods.HidP_Input, PageDigitizer, f.Collection, usages, ref used, pre, report, length) == NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    for (uint i = 0; i < used; i++)
                    {
                        if (usages[i] == UsageTip) tip = true;
                        else if (usages[i] == UsageConfidence) confident = true;
                    }
                }
                _slots[n++] = new TouchSlot(id, tip, confident, (x - f.X!.Min) * f.X.MmPerUnit, (y - f.Y!.Min) * f.Y.MmPerUnit);
            }
            if (device.Assembler.Add(contacts, scan, _slots.AsSpan(0, n), arrivalMs) is { } frame) OnFrame?.Invoke(handle, frame);
        }
    }

    private static bool Value(ushort page, ushort collection, ushort usage, byte* preparsed, byte* report, uint length, out int value)
    {
        var ok = NativeMethods.HidP_GetUsageValue(NativeMethods.HidP_Input, page, collection, usage, out var v, preparsed, report, length) == NativeMethods.HIDP_STATUS_SUCCESS;
        value = ok ? (int)v : 0;
        return ok;
    }

    private Device? DeviceFor(nint handle)
    {
        if (!_devices.TryGetValue(handle, out var device))
        {
            device = Describe(handle);
            _devices[handle] = device;
            OnLog?.Invoke(device is null
                ? "タッチパッドの指の情報を読み取れませんでした"
                : $"タッチパッドを読み取れます（幅 {device.Fingers[0].X!.LengthMm:F0}mm、1 回の報告に入る指 {device.Fingers.Length} 本）");
        }
        return device;
    }

    private static Device? Describe(nint handle)
    {
        uint size = 0;
        NativeMethods.GetRawInputDeviceInfoW(handle, NativeMethods.RIDI_PREPARSEDDATA, null, ref size);
        if (size == 0) return null;
        var preparsed = new byte[size];
        fixed (byte* pre = preparsed)
        {
            if (NativeMethods.GetRawInputDeviceInfoW(handle, NativeMethods.RIDI_PREPARSEDDATA, pre, ref size) == uint.MaxValue) return null;
            if (NativeMethods.HidP_GetCaps(pre, out var caps) != NativeMethods.HIDP_STATUS_SUCCESS) return null;

            var valueCount = caps.NumberInputValueCaps;
            var values = new NativeMethods.HIDP_VALUE_CAPS[Math.Max((ushort)1, valueCount)];
            fixed (NativeMethods.HIDP_VALUE_CAPS* pv = values)
            {
                if (NativeMethods.HidP_GetValueCaps(NativeMethods.HidP_Input, pv, ref valueCount, pre) != NativeMethods.HIDP_STATUS_SUCCESS) return null;
            }
            var buttonCount = caps.NumberInputButtonCaps;
            var buttons = new NativeMethods.HIDP_BUTTON_CAPS[Math.Max((ushort)1, buttonCount)];
            fixed (NativeMethods.HIDP_BUTTON_CAPS* pb = buttons)
            {
                if (buttonCount > 0 && NativeMethods.HidP_GetButtonCaps(NativeMethods.HidP_Input, pb, ref buttonCount, pre) != NativeMethods.HIDP_STATUS_SUCCESS) buttonCount = 0;
            }

            var fingers = new SortedDictionary<ushort, Finger>();
            var hasCount = false;
            var result = new Device { Preparsed = preparsed, Fingers = [] };
            foreach (var v in values.AsSpan(0, valueCount))
            {
                if (v.UsagePage != PageDigitizer) continue;
                switch (v.Usage)
                {
                    case UsageContactId: fingers[v.LinkCollection] = new Finger { Collection = v.LinkCollection }; break;
                    case UsageContactCount: hasCount = true; result.CountCollection = v.LinkCollection; break;
                    case UsageScanTime: result.HasScanTime = true; result.ScanCollection = v.LinkCollection; break;
                }
            }
            foreach (var v in values.AsSpan(0, valueCount))
            {
                if (v.UsagePage != PageGeneric || !fingers.TryGetValue(v.LinkCollection, out var f)) continue;
                if (v.Usage == UsageX) f.X = AxisOf(v);
                else if (v.Usage == UsageY) f.Y = AxisOf(v);
            }
            foreach (var b in buttons.AsSpan(0, buttonCount))
            {
                if (b.UsagePage == PageDigitizer && fingers.TryGetValue(b.LinkCollection, out var f) &&
                    (b.IsRange != 0 ? b.UsageMin <= UsageConfidence && UsageConfidence <= b.UsageMax : b.UsageMin == UsageConfidence))
                {
                    f.HasConfidence = true;
                }
            }
            var usable = fingers.Values.Where(f => f.X is not null && f.Y is not null).ToArray();
            if (!hasCount || usable.Length == 0) return null;
            result.Fingers = usable;
            return result;
        }
    }

    private static Axis AxisOf(in NativeMethods.HIDP_VALUE_CAPS caps)
    {
        var mmPerUnit = MmPerUnit(caps.LogicalMin, caps.LogicalMax, caps.PhysicalMin, caps.PhysicalMax, caps.Units, caps.UnitsExp);
        return new Axis { Min = caps.LogicalMin, MmPerUnit = mmPerUnit, LengthMm = mmPerUnit * ((double)caps.LogicalMax - caps.LogicalMin) };
    }

    /// <summary>HID の論理座標 1 目盛りが何 mm か。大きさが書かれていない・ありえない値なら平均的な幅から見積もる。</summary>
    internal static double MmPerUnit(int logicalMin, int logicalMax, int physicalMin, int physicalMax, uint units, uint unitsExp)
    {
        double logical = Math.Max(1L, (long)logicalMax - logicalMin);
        var fallback = AssumedWidthMm / logical;
        double unitMm = units switch { 0x11 => 10.0, 0x13 => 25.4, _ => 0 };
        if (unitMm == 0 || physicalMax <= physicalMin) return fallback;
        // 指数は 4bit の符号つき（0xF = -1）
        var exponent = unitsExp is >= 8 and <= 15 ? (int)unitsExp - 16 : (int)unitsExp;
        if (exponent is < -8 or > 7) return fallback;
        var total = ((double)physicalMax - physicalMin) * Math.Pow(10, exponent) * unitMm;
        return total is >= 20 and <= 400 ? total / logical : fallback;
    }
}
