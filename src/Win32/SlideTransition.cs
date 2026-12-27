using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>
/// macOS Spaces 準拠の VSync 同期・GPU 連結ストリップ（[ 旧画面 | 24px 暗帯 | 新画面 ]）1 回 BitBlt 水平パン遷移、
/// およびタスクバークリック時の押下裏撮影（PreCapture）・押上先行カバー（LiltSpace.PreCover）実装（Python v1.4.1 完全準拠）。
/// </summary>
public sealed class Win32SlideTransition : IDisposable
{
    public const int DurationMs = 340;
    public const int CaptureSettleMs = 75;
    public const int EmptyCaptureSettleMs = 45;
    private const int FallbackTickMs = 10;
    private const int MaxStripWidth = 8192;

    private const string TimerCapture = "slide_capture";
    private const string TimerTick = "slide_tick";
    private const string TimerFailsafe = "slide_failsafe";
    private const string TimerPreCaptureExpire = "slide_pre_capture_expire";
    private const string TimerPreCoverTimeout = "slide_pre_cover_timeout";

    private readonly ITimerScheduler _scheduler;
    private readonly SpaceSnapshotCache _cache;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly NativeMethods.WndProc _preCoverWndProcDelegate;
    private readonly string _className;
    private readonly string _preCoverClassName;
    private bool _classRegistered;
    private bool _preCoverClassRegistered;
    private nint _hwnd;
    private nint _gutterBrush;
    private bool _excludeFromCaptureOk;
    private volatile bool _closed;

    private sealed class SurfaceBuf : IDisposable
    {
        public nint Dc, Bitmap, OldBitmap;
        public int Width, Height;

        public void Dispose()
        {
            if (Dc != 0 && OldBitmap != 0) NativeMethods.SelectObject(Dc, OldBitmap);
            if (Bitmap != 0) NativeMethods.DeleteObject(Bitmap);
            if (Dc != 0) NativeMethods.DeleteDC(Dc);
            Dc = Bitmap = OldBitmap = 0;
        }
    }

    private sealed class PreCaptureEntry(
        string monitorId,
        PixelRect workArea,
        int spaceId,
        IReadOnlyList<long> handles,
        SurfaceBuf buf,
        long capturedAt,
        bool cacheable) : IDisposable
    {
        public string MonitorId { get; } = monitorId;
        public PixelRect WorkArea { get; } = workArea;
        public int SpaceId { get; } = spaceId;
        public IReadOnlyList<long> Handles { get; } = handles;
        public SurfaceBuf? Buf { get; set; } = buf;
        public long CapturedAt { get; } = capturedAt;
        public bool Cacheable { get; } = cacheable;

        public void Dispose()
        {
            Buf?.Dispose();
            Buf = null;
        }
    }

    private SurfaceBuf? _oldBuf;
    private SurfaceBuf? _stripBuf;
    private string _activeMonitorId = "";
    private PixelRect _workArea;
    private double _dpiScale = 1.0;
    private int _direction = 1;
    private int _stripSrcX;
    private int _fallbackSrcX;
    private int _fallbackVisW;
    private volatile bool _active;
    private bool _dualMode;
    private long _startedTicks;
    private bool _singleAnchored;
    private Action? _onPanStarted;
    private Action? _onFinished;
    private string _lastBeginSource = "live_screen";

    // 先行キャプチャ・先行カバー（モニター別）
    private readonly Dictionary<string, PreCaptureEntry> _preCaptures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, nint> _preCoverWindows = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, string> _preCoverMonitorByHwnd = [];
    private bool _preCoverActive;

    private readonly object _vsyncLock = new();
    private int _generation;
    private ManualResetEventSlim _ack = new(true);
    private Thread? _vsyncThread;

    public bool IsActive => _active;
    public bool IsActiveOn(string monitorId) => _active && string.Equals(_activeMonitorId, monitorId, StringComparison.Ordinal);
    public bool IsPreCoverActive => _preCoverActive;
    public string LastBeginSource => _lastBeginSource;

    public Win32SlideTransition(ITimerScheduler scheduler, SpaceSnapshotCache cache)
    {
        _scheduler = scheduler;
        _cache = cache;
        _wndProcDelegate = WndProc;
        _preCoverWndProcDelegate = PreCoverWndProc;
        _className = $"LiltSpace.Slide.{GetHashCode():x}";
        _preCoverClassName = $"LiltSpace.PreCover.{GetHashCode():x}";
        CreateWindow();
    }

    public static double CubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        var k = Math.Clamp(x, 0.0, 1.0);
        if (k <= 0.0) return 0.0;
        if (k >= 1.0) return 1.0;
        var t = k;
        for (var i = 0; i < 6; i++)
        {
            var u = 1.0 - t;
            var cx = 3.0 * u * u * t * x1 + 3.0 * u * t * t * x2 + t * t * t;
            var dx = 3.0 * u * u * x1 + 6.0 * u * t * (x2 - x1) + 3.0 * t * t * (1.0 - x2);
            if (Math.Abs(dx) < 1e-6) break;
            var next = t - (cx - k) / dx;
            if (next < 0.0 || next > 1.0)
            {
                // 二分法フォールバック
                double lo = 0.0, hi = 1.0;
                for (var b = 0; b < 12; b++)
                {
                    var mid = (lo + hi) * 0.5;
                    var mu = 1.0 - mid;
                    var mx = 3.0 * mu * mu * mid * x1 + 3.0 * mu * mid * mid * x2 + mid * mid * mid;
                    if (mx < k) lo = mid; else hi = mid;
                }
                t = (lo + hi) * 0.5;
                break;
            }
            t = next;
        }
        var u2 = 1.0 - t;
        return Math.Clamp(3.0 * u2 * u2 * t * y1 + 3.0 * u2 * t * t * y2 + t * t * t, 0.0, 1.0);
    }

    private static double EaseSlide(double t) => CubicBezier(t, 0.32, 0.04, 0.28, 1.0);

    private void CreateWindow()
    {
        var hinst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hinst,
            lpszClassName = _className,
        };
        if (NativeMethods.RegisterClassExW(ref wc) != 0)
        {
            _classRegistered = true;
            var ex = NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE;
            _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace Slide", NativeMethods.WS_POPUP, -10000, -10000, 100, 100, 0, 0, hinst, 0);
            if (_hwnd != 0)
            {
                try { _excludeFromCaptureOk = NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE); }
                catch { _excludeFromCaptureOk = false; }
            }
        }

        var pcWc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_preCoverWndProcDelegate),
            hInstance = hinst,
            lpszClassName = _preCoverClassName,
        };
        if (NativeMethods.RegisterClassExW(ref pcWc) != 0)
        {
            _preCoverClassRegistered = true;
        }

        _gutterBrush = NativeMethods.CreateSolidBrush(SpaceGutter.ColorRef);
    }

    private static SurfaceBuf? CreateFastSurface(nint sdc, int w, int h)
    {
        if (sdc == 0 || w <= 0 || h <= 0) return null;
        var dc = NativeMethods.CreateCompatibleDC(sdc);
        if (dc == 0) return null;
        var bmp = NativeMethods.CreateCompatibleBitmap(sdc, w, h);
        if (bmp == 0)
        {
            // GPU DDB 確保失敗時は 32bpp DIB へフォールバック
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
            bmp = NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _, 0, 0);
        }
        if (bmp == 0)
        {
            NativeMethods.DeleteDC(dc);
            return null;
        }
        var old = NativeMethods.SelectObject(dc, bmp);
        if (old == 0)
        {
            NativeMethods.DeleteObject(bmp);
            NativeMethods.DeleteDC(dc);
            return null;
        }
        return new SurfaceBuf { Dc = dc, Bitmap = bmp, OldBitmap = old, Width = w, Height = h };
    }

    private static SurfaceBuf? CaptureScreen(PixelRect wa)
    {
        if (wa.Width <= 0 || wa.Height <= 0) return null;
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return null;
        try
        {
            var buf = CreateFastSurface(sdc, wa.Width, wa.Height);
            if (buf is null) return null;
            if (!NativeMethods.BitBlt(buf.Dc, 0, 0, wa.Width, wa.Height, sdc, wa.Left, wa.Top, NativeMethods.SRCCOPY))
            {
                buf.Dispose();
                return null;
            }
            return buf;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    // --- タスクバー押下裏撮影（PreCapture）＆押上先行カバー（PreCover）---

    public void PreCapture(IReadOnlyList<PreCaptureTarget> targets, bool cacheable = true)
    {
        if (_active || _preCoverActive) return;
        ClearPreCaptures();
        if (targets.Count == 0) return;

        var now = Stopwatch.GetTimestamp();
        foreach (var t in targets)
        {
            if (t.Monitor.WorkArea.Width <= 0 || t.Monitor.WorkArea.Height <= 0) continue;
            var buf = CaptureScreen(t.Monitor.WorkArea);
            if (buf is null) continue;
            _preCaptures[t.Monitor.Id] = new PreCaptureEntry(
                t.Monitor.Id,
                t.Monitor.WorkArea,
                t.SpaceId,
                t.WindowHandles.ToList(),
                buf,
                now,
                cacheable);
        }

        if (_preCaptures.Count > 0)
        {
            var expireMs = (int)Math.Round(TransitionTimings.PreCaptureMaxAgeSeconds * 1000) + 50;
            _scheduler.SetOnce(TimerPreCaptureExpire, expireMs, () =>
            {
                if (!_preCoverActive) ClearPreCaptures();
            });
        }
    }

    public void ShowPreCover(int timeoutMs = TransitionTimings.PreCoverTimeoutMs)
    {
        if (_active || _preCaptures.Count == 0 || !_preCoverClassRegistered) return;
        var now = Stopwatch.GetTimestamp();
        var shownAny = false;
        foreach (var (monId, entry) in _preCaptures.ToList())
        {
            var age = (now - entry.CapturedAt) / (double)Stopwatch.Frequency;
            if (age > TransitionTimings.PreCaptureMaxAgeSeconds || entry.Buf is null)
            {
                entry.Dispose();
                _preCaptures.Remove(monId);
                continue;
            }
            var pcHwnd = EnsurePreCoverWindow(monId);
            if (pcHwnd == 0) continue;

            var wa = entry.WorkArea;
            NativeMethods.SetWindowPos(
                pcHwnd, NativeMethods.HWND_TOPMOST,
                wa.Left, wa.Top, wa.Width, wa.Height,
                NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
            var hdc = NativeMethods.GetDC(pcHwnd);
            if (hdc != 0)
            {
                try
                {
                    NativeMethods.BitBlt(hdc, 0, 0, wa.Width, wa.Height, entry.Buf.Dc, 0, 0, NativeMethods.SRCCOPY);
                    NativeMethods.GdiFlush();
                }
                finally
                {
                    NativeMethods.ReleaseDC(pcHwnd, hdc);
                }
            }
            shownAny = true;
        }

        if (!shownAny) return;
        _preCoverActive = true;
        _scheduler.SetOnce(TimerPreCoverTimeout, Math.Max(40, timeoutMs), () => CancelPreCover(keepCapture: true));
    }

    public void CancelPreCover(bool keepCapture = false)
    {
        _scheduler.Cancel(TimerPreCoverTimeout);
        _preCoverActive = false;
        foreach (var hwnd in _preCoverWindows.Values)
        {
            if (hwnd != 0) NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
        }
        if (!keepCapture)
        {
            ClearPreCaptures();
        }
    }

    private void ClearPreCaptures()
    {
        _scheduler.Cancel(TimerPreCaptureExpire);
        foreach (var e in _preCaptures.Values) e.Dispose();
        _preCaptures.Clear();
    }

    private nint EnsurePreCoverWindow(string monitorId)
    {
        if (_preCoverWindows.TryGetValue(monitorId, out var existing) && existing != 0)
        {
            return existing;
        }
        var hinst = NativeMethods.GetModuleHandleW(null);
        // WDA_EXCLUDEFROMCAPTURE は設定しない（先行カバー自体の画面を安定表示するため）
        const uint ex = NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW |
                        NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE;
        var hwnd = NativeMethods.CreateWindowExW(ex, _preCoverClassName, "LiltSpace PreCover", NativeMethods.WS_POPUP, -10000, -10000, 100, 100, 0, 0, hinst, 0);
        if (hwnd != 0)
        {
            _preCoverWindows[monitorId] = hwnd;
            _preCoverMonitorByHwnd[hwnd] = monitorId;
        }
        return hwnd;
    }

    private static bool HandleSetsEqual(IReadOnlyList<long> a, IReadOnlyList<long> b)
    {
        if (a.Count == 0 && b.Count == 0) return true;
        var setA = new HashSet<long>(a);
        var setB = new HashSet<long>(b);
        return setA.SetEquals(setB);
    }

    private PreCaptureEntry? TakeFreshPreCapture(string monitorId, PixelRect wa, int spaceId, IReadOnlyList<long> handles)
    {
        if (!_preCaptures.TryGetValue(monitorId, out var entry)) return null;
        var age = (Stopwatch.GetTimestamp() - entry.CapturedAt) / (double)Stopwatch.Frequency;
        if (age > TransitionTimings.PreCaptureMaxAgeSeconds || entry.Buf is null || entry.WorkArea != wa)
        {
            return null;
        }
        if (spaceId > 0 && entry.SpaceId > 0 && entry.SpaceId != spaceId)
        {
            return null;
        }
        if (!HandleSetsEqual(entry.Handles, handles))
        {
            return null;
        }
        _preCaptures.Remove(monitorId);
        return entry;
    }

    // --- スライド遷移本体 ---

    public bool Begin(
        MonitorInfo monitor,
        int direction,
        int sourceSpaceId = 0,
        IReadOnlyList<long>? sourceWindowHandles = null,
        bool cacheSourceSnapshot = true,
        bool preferCachedSource = false)
    {
        var interruptedSameMon = IsActiveOn(monitor.Id);
        // 同一モニターの連続切替では隠さず、表示中のフレームを次の旧画面にする
        // （隠すと素のデスクトップが見え、撮り直すと着地途中の画面が写る）
        var shownFrame = interruptedSameMon ? DetachShownFrame(monitor.WorkArea) : null;
        Stop(hideWindow: !interruptedSameMon);
        if (_hwnd == 0 || monitor.WorkArea.Width <= 0 || monitor.WorkArea.Height <= 0)
        {
            shownFrame?.Dispose();
            Cancel();
            CancelPreCover(keepCapture: false);
            return false;
        }

        var handles = sourceWindowHandles ?? [];
        SurfaceBuf? buf = shownFrame;
        string sourceKind = buf is null ? "live_screen" : "shown_frame";

        // 1. 押下時 pre_capture 一致 → 実画面撮影せず所有権引き継ぎ（同一モニター中断時はスキップ）
        var preEntry = interruptedSameMon ? null : TakeFreshPreCapture(monitor.Id, monitor.WorkArea, sourceSpaceId, handles);
        if (preEntry is not null && preEntry.Buf is not null)
        {
            buf = preEntry.Buf;
            preEntry.Buf = null;
            sourceKind = "pre_capture";
            if (sourceSpaceId > 0)
            {
                if (preEntry.Cacheable)
                {
                    _cache.StoreFromDc(sourceSpaceId, monitor.Id, monitor.WorkArea, handles, buf.Dc, 0, 0, storeFull: true);
                }
                else
                {
                    _cache.Invalidate(sourceSpaceId);
                }
            }
            preEntry.Dispose();
        }

        // 2. 同一モニター中断 or preferCachedSource → 鮮度一致フルキャッシュを再利用
        if (buf is null && (interruptedSameMon || preferCachedSource) && sourceSpaceId > 0)
        {
            var cachedDc = _cache.GetFreshFullDc(sourceSpaceId, monitor.Id, monitor.WorkArea, handles);
            if (cachedDc != 0)
            {
                var sdc = NativeMethods.GetDC(0);
                if (sdc != 0)
                {
                    try
                    {
                        var copy = CreateFastSurface(sdc, monitor.WorkArea.Width, monitor.WorkArea.Height);
                        if (copy is not null && NativeMethods.BitBlt(copy.Dc, 0, 0, monitor.WorkArea.Width, monitor.WorkArea.Height, cachedDc, 0, 0, NativeMethods.SRCCOPY))
                        {
                            buf = copy;
                            sourceKind = "cache";
                        }
                        else
                        {
                            copy?.Dispose();
                        }
                    }
                    finally
                    {
                        NativeMethods.ReleaseDC(0, sdc);
                    }
                }
            }
        }

        // 3. 実画面 BitBlt
        if (buf is null)
        {
            buf = CaptureScreen(monitor.WorkArea);
            if (buf is null)
            {
                Cancel();
                CancelPreCover(keepCapture: false);
                return false;
            }
            sourceKind = "live_screen";
            if (!interruptedSameMon && sourceSpaceId > 0)
            {
                if (cacheSourceSnapshot)
                {
                    _cache.StoreFromDc(sourceSpaceId, monitor.Id, monitor.WorkArea, handles, buf.Dc, 0, 0, storeFull: true);
                }
                else
                {
                    _cache.Invalidate(sourceSpaceId);
                }
            }
        }

        _lastBeginSource = sourceKind;
        _oldBuf = buf;
        _activeMonitorId = monitor.Id;
        _workArea = monitor.WorkArea;
        _dpiScale = Math.Clamp(monitor.DpiScale, 0.75, 3.0);
        _direction = direction >= 0 ? 1 : -1;
        _active = true;
        _dualMode = false;
        _fallbackSrcX = 0;
        _fallbackVisW = _workArea.Width;

        NativeMethods.SetWindowPos(
            _hwnd, NativeMethods.HWND_TOPMOST,
            _workArea.Left, _workArea.Top, _workArea.Width, _workArea.Height,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
        BlitToWindow(_oldBuf.Dc, 0, 0, _workArea.Width);
        // 旧画面が合成されるまで待ってから呼び出し元に旧窓を退避させる
        NativeMethods.DwmFlush();

        // スライド旧画面を出し終えた直後に先行カバーを外す（1 フレームも素の画面を見せない）
        CancelPreCover(keepCapture: true);

        _scheduler.SetOnce(TimerFailsafe, CaptureSettleMs + DurationMs + 350, Cancel);
        return true;
    }

    private SurfaceBuf? DetachShownFrame(PixelRect workArea)
    {
        if (workArea != _workArea) return null;
        if (_dualMode && _stripBuf is not null)
        {
            var travel = _stripBuf.Width - _workArea.Width;
            var srcX = _stripSrcX >= 0 ? _stripSrcX : (_direction > 0 ? 0 : travel);
            var sdc = NativeMethods.GetDC(0);
            if (sdc == 0) return null;
            try
            {
                var copy = CreateFastSurface(sdc, _workArea.Width, _workArea.Height);
                if (copy is not null && NativeMethods.BitBlt(copy.Dc, 0, 0, _workArea.Width, _workArea.Height, _stripBuf.Dc, Math.Clamp(srcX, 0, travel), 0, NativeMethods.SRCCOPY))
                {
                    return copy;
                }
                copy?.Dispose();
                return null;
            }
            finally
            {
                NativeMethods.ReleaseDC(0, sdc);
            }
        }
        var old = _oldBuf;
        _oldBuf = null;
        return old;
    }

    public void Animate(
        string monitorId,
        int targetSpaceId = 0,
        IReadOnlyList<long>? targetWindowHandles = null,
        Action? onPanStarted = null,
        Action? onFinished = null,
        SlideLanding? landing = null)
    {
        _onPanStarted = onPanStarted;
        _onFinished = onFinished;
        if (!_active || _oldBuf is null || _hwnd == 0)
        {
            FireFinished();
            return;
        }

        var gap = SpaceGutter.Width(_dpiScale);
        var fitsStrip = _workArea.Width * 2 + gap <= MaxStripWidth;

        // キャッシュヒット時は WDA_EXCLUDEFROMCAPTURE 成否に関わらず 0ms でストリップ開始
        if (fitsStrip && targetSpaceId > 0)
        {
            var cachedDc = _cache.GetFreshFullDc(targetSpaceId, monitorId, _workArea, targetWindowHandles ?? []);
            if (cachedDc != 0)
            {
                BuildStripAndStartPan(cachedDc, gap);
                return;
            }
        }

        if (fitsStrip && _excludeFromCaptureOk)
        {
            var handlesCopy = targetWindowHandles ?? [];
            var effectiveSettle = handlesCopy.Count == 0 ? EmptyCaptureSettleMs : CaptureSettleMs;
            if (landing is null)
            {
                _scheduler.SetOnce(TimerFailsafe, effectiveSettle + DurationMs + 350, Cancel);
                _scheduler.SetOnce(TimerCapture, effectiveSettle, () => CaptureNewAndStart(gap, monitorId, targetSpaceId, handlesCopy));
            }
            else
            {
                var gate = new SlideCaptureGate(effectiveSettle, landing.RestoresMinimized);
                var startedAt = Stopwatch.GetTimestamp();
                _scheduler.SetOnce(TimerFailsafe, SlideCaptureGate.MaxWaitMs + DurationMs + 350, Cancel);
                _scheduler.SetOnce(TimerCapture, SlideCaptureGate.PollIntervalMs,
                    () => PollLandingThenCapture(gate, startedAt, landing, gap, monitorId, targetSpaceId, handlesCopy));
            }
        }
        else
        {
            StartPanLoop(dualMode: false);
        }
    }

    private void PollLandingThenCapture(
        SlideCaptureGate gate, long startedAt, SlideLanding landing,
        int gap, string monitorId, int targetSpaceId, IReadOnlyList<long> targetHandles)
    {
        if (!_active || _oldBuf is null) return;
        var elapsedMs = (Stopwatch.GetTimestamp() - startedAt) * 1000.0 / Stopwatch.Frequency;
        var targetMonitor = TargetMonitorHandle();
        var notLanded = landing.WindowHandles.Where(h => !HasLanded((nint)h, targetMonitor)).ToList();
        switch (gate.Evaluate(elapsedMs, notLanded.Count == 0))
        {
            case SlideCaptureDecision.Wait:
                _scheduler.SetOnce(TimerCapture, SlideCaptureGate.PollIntervalMs,
                    () => PollLandingThenCapture(gate, startedAt, landing, gap, monitorId, targetSpaceId, targetHandles));
                return;
            case SlideCaptureDecision.CaptureTimedOut:
                landing.OnTimedOut?.Invoke(notLanded);
                break;
        }
        CaptureNewAndStart(gap, monitorId, targetSpaceId, targetHandles);
    }

    private nint TargetMonitorHandle()
    {
        var center = new NativeMethods.POINT(_workArea.Left + _workArea.Width / 2, _workArea.Top + _workArea.Height / 2);
        return NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONULL);
    }

    internal static bool HasLanded(nint hwnd, nint targetMonitor) =>
        targetMonitor != 0 &&
        NativeMethods.IsWindowVisible(hwnd) &&
        !NativeMethods.IsIconic(hwnd) &&
        NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONULL) == targetMonitor;

    private void CaptureNewAndStart(int gap, string monitorId, int targetSpaceId, IReadOnlyList<long> targetHandles)
    {
        if (!_active || _oldBuf is null) return;
        var newBuf = CaptureScreen(_workArea);
        if (newBuf is null)
        {
            StartPanLoop(dualMode: false);
            return;
        }
        try
        {
            // 未ヒット撮影は描画途中の可能性があるため小窓サムネイルのみ更新しフルキャッシュは汚染しない (storeFull: false)
            if (targetSpaceId > 0)
            {
                _cache.StoreFromDc(targetSpaceId, monitorId, _workArea, targetHandles, newBuf.Dc, 0, 0, storeFull: false);
            }
            BuildStripAndStartPan(newBuf.Dc, gap);
        }
        finally
        {
            newBuf.Dispose();
        }
    }

    private void BuildStripAndStartPan(nint newDc, int gap)
    {
        if (!_active || _oldBuf is null) return;
        var w = _workArea.Width;
        var h = _workArea.Height;
        var stripW = w * 2 + gap;
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) { StartPanLoop(dualMode: false); return; }
        try
        {
            var strip = CreateFastSurface(sdc, stripW, h);
            if (strip is null) { StartPanLoop(dualMode: false); return; }

            if (_gutterBrush != 0)
            {
                var rGap = new NativeMethods.RECT(w, 0, w + gap, h);
                NativeMethods.FillRect(strip.Dc, ref rGap, _gutterBrush);
            }
            if (_direction > 0)
            {
                NativeMethods.BitBlt(strip.Dc, 0, 0, w, h, _oldBuf.Dc, 0, 0, NativeMethods.SRCCOPY);
                NativeMethods.BitBlt(strip.Dc, w + gap, 0, w, h, newDc, 0, 0, NativeMethods.SRCCOPY);
            }
            else
            {
                NativeMethods.BitBlt(strip.Dc, 0, 0, w, h, newDc, 0, 0, NativeMethods.SRCCOPY);
                NativeMethods.BitBlt(strip.Dc, w + gap, 0, w, h, _oldBuf.Dc, 0, 0, NativeMethods.SRCCOPY);
            }

            _stripBuf?.Dispose();
            _stripBuf = strip;
            _oldBuf.Dispose();
            _oldBuf = null;
            StartPanLoop(dualMode: true);
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private void StartPanLoop(bool dualMode)
    {
        if (!_active || _hwnd == 0) return;
        _dualMode = dualMode;
        _singleAnchored = false;
        _startedTicks = Stopwatch.GetTimestamp() - (long)(0.012 * Stopwatch.Frequency);
        _stripSrcX = -1;

        var cbPan = _onPanStarted;
        _onPanStarted = null;

        int gen;
        ManualResetEventSlim ack;
        lock (_vsyncLock)
        {
            gen = ++_generation;
            _ack.Set();
            ack = new ManualResetEventSlim(true);
            _ack = ack;
        }

        if (dualMode)
        {
            TickFrame();
        }
        if (cbPan is not null)
        {
            var t0 = Stopwatch.GetTimestamp();
            cbPan();
            // HUD 描画に掛かった時間だけ開始時刻を後ろへずらし次フレームのワープを防止
            var cbElapsed = Stopwatch.GetTimestamp() - t0;
            if (cbElapsed > 0) _startedTicks += cbElapsed;
        }
        if (!_active) return;

        _scheduler.SetOnce(TimerFailsafe, DurationMs + 300, Cancel);
        SpawnVsyncThread(gen, _hwnd, ack);
    }

    private void SpawnVsyncThread(int gen, nint hwnd, ManualResetEventSlim ack)
    {
        _vsyncThread = new Thread(() =>
        {
            var periodSet = false;
            try { periodSet = NativeMethods.timeBeginPeriod(1) == 0; } catch { }
            try
            {
                var startWall = Stopwatch.GetTimestamp();
                var maxTicks = (long)((DurationMs + 320) / 1000.0 * Stopwatch.Frequency);
                while (!_closed && _active)
                {
                    lock (_vsyncLock) { if (_generation != gen) break; }
                    if (Stopwatch.GetTimestamp() - startWall > maxTicks) break;

                    var hr = NativeMethods.DwmFlush();
                    if (hr != 0)
                    {
                        PostSafe(hwnd, gen, 1);
                        break;
                    }
                    if (!ack.Wait(50)) continue;
                    lock (_vsyncLock) { if (_closed || !_active || _generation != gen) break; }
                    ack.Reset();
                    if (!PostSafe(hwnd, gen, 0))
                    {
                        ack.Set();
                        break;
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (periodSet) { try { NativeMethods.timeEndPeriod(1); } catch { } }
            }
        })
        {
            IsBackground = true,
            Name = "LiltSpace.SlideVSync",
        };
        _vsyncThread.Start();
    }

    private bool PostSafe(nint hwnd, int gen, nint lparam)
    {
        lock (_vsyncLock)
        {
            if (_closed || !_active || _generation != gen || _hwnd != hwnd) return false;
            return NativeMethods.PostMessageW(hwnd, NativeMethods.WM_SLIDE_VSYNC, (nuint)gen, lparam);
        }
    }

    private void TickFrame()
    {
        if (!_active || _hwnd == 0) return;
        if (!_dualMode && !_singleAnchored)
        {
            _singleAnchored = true;
            _startedTicks = Stopwatch.GetTimestamp() - (long)(0.008 * Stopwatch.Frequency);
        }
        var elapsedMs = (Stopwatch.GetTimestamp() - _startedTicks) * 1000.0 / Stopwatch.Frequency;
        var progress = elapsedMs / DurationMs;
        if (progress >= 1.0)
        {
            CompleteAndFinish();
            return;
        }
        var eased = EaseSlide(progress);
        if (_dualMode && _stripBuf is not null)
        {
            var travel = _stripBuf.Width - _workArea.Width;
            var sx = _direction > 0 ? (int)Math.Round(travel * eased) : (int)Math.Round(travel * (1.0 - eased));
            sx = Math.Clamp(sx, 0, travel);
            if (sx != _stripSrcX)
            {
                _stripSrcX = sx;
                BlitToWindow(_stripBuf.Dc, sx, 0, _workArea.Width);
            }
        }
        else if (_oldBuf is not null)
        {
            var shift = (int)Math.Round(_workArea.Width * eased);
            var w = _workArea.Width - shift;
            if (w <= 0) { CompleteAndFinish(); return; }
            var dstX = _direction > 0 ? _workArea.Left : _workArea.Left + shift;
            var srcX = _direction > 0 ? shift : 0;
            _fallbackSrcX = srcX;
            _fallbackVisW = w;
            NativeMethods.SetWindowPos(_hwnd, 0, dstX, _workArea.Top, w, _workArea.Height, NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            BlitToWindow(_oldBuf.Dc, srcX, 0, w);
        }
    }

    private void BlitToWindow(nint srcDc, int srcX, int srcY, int width)
    {
        if (_hwnd == 0 || srcDc == 0 || width <= 0) return;
        var hdc = NativeMethods.GetDC(_hwnd);
        if (hdc == 0) return;
        try
        {
            NativeMethods.BitBlt(hdc, 0, 0, width, _workArea.Height, srcDc, srcX, srcY, NativeMethods.SRCCOPY);
            NativeMethods.GdiFlush();
        }
        finally
        {
            NativeMethods.ReleaseDC(_hwnd, hdc);
        }
    }

    private void CompleteAndFinish()
    {
        var cb = _onFinished;
        Cancel();
        cb?.Invoke();
    }

    private void FireFinished()
    {
        var cbPan = _onPanStarted;
        var cbFin = _onFinished;
        _onPanStarted = null;
        _onFinished = null;
        cbPan?.Invoke();
        cbFin?.Invoke();
    }

    public void Cancel() => Stop(hideWindow: true);

    /// <summary>途中でやめる。終わったあとに行うはずだった処理は、引き継ぐ側へ渡す。</summary>
    public Action? CancelForHandover()
    {
        var pending = _onFinished;
        Cancel();
        return pending;
    }

    private void Stop(bool hideWindow)
    {
        _active = false;
        _dualMode = false;
        _onPanStarted = null;
        _onFinished = null;
        lock (_vsyncLock) { _generation++; }
        _ack.Set();
        _scheduler.Cancel(TimerCapture);
        _scheduler.Cancel(TimerTick);
        _scheduler.Cancel(TimerFailsafe);
        if (hideWindow && _hwnd != 0) NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        _oldBuf?.Dispose();
        _oldBuf = null;
        _stripBuf?.Dispose();
        _stripBuf = null;
    }

    private nint PreCoverWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            FrontCard.StayBehind(msg, lParam);
            if (msg == NativeMethods.WM_ERASEBKGND) return 1;
            if (msg == NativeMethods.WM_PAINT)
            {
                var hdc = NativeMethods.BeginPaint(hwnd, out var ps);
                try
                {
                    if (hdc != 0 &&
                        _preCoverMonitorByHwnd.TryGetValue(hwnd, out var monId) &&
                        _preCaptures.TryGetValue(monId, out var entry) &&
                        entry.Buf is not null)
                    {
                        NativeMethods.BitBlt(hdc, 0, 0, entry.WorkArea.Width, entry.WorkArea.Height, entry.Buf.Dc, 0, 0, NativeMethods.SRCCOPY);
                    }
                }
                finally
                {
                    NativeMethods.EndPaint(hwnd, ref ps);
                }
                return 0;
            }
            if (msg == NativeMethods.WM_DESTROY)
            {
                if (_preCoverMonitorByHwnd.Remove(hwnd, out var monId))
                {
                    _preCoverWindows.Remove(monId);
                }
                return 0;
            }
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        catch
        {
            return 0;
        }
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            return WndProcCore(hwnd, msg, wParam, lParam);
        }
        catch
        {
            return 0;
        }
    }

    private nint WndProcCore(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        FrontCard.StayBehind(msg, lParam);
        if (msg == NativeMethods.WM_ERASEBKGND) return 1;
        if (msg == NativeMethods.WM_PAINT)
        {
            var hdc = NativeMethods.BeginPaint(hwnd, out var ps);
            try
            {
                if (hdc != 0)
                {
                    if (_dualMode && _stripBuf is not null)
                    {
                        NativeMethods.BitBlt(hdc, 0, 0, _workArea.Width, _workArea.Height, _stripBuf.Dc, Math.Max(0, _stripSrcX), 0, NativeMethods.SRCCOPY);
                    }
                    else if (_oldBuf is not null)
                    {
                        NativeMethods.BitBlt(hdc, 0, 0, Math.Max(1, _fallbackVisW), _workArea.Height, _oldBuf.Dc, Math.Max(0, _fallbackSrcX), 0, NativeMethods.SRCCOPY);
                    }
                }
            }
            finally
            {
                NativeMethods.EndPaint(hwnd, ref ps);
            }
            return 0;
        }
        if (msg == NativeMethods.WM_SLIDE_VSYNC)
        {
            var gen = (int)wParam;
            ManualResetEventSlim ackRef;
            lock (_vsyncLock)
            {
                ackRef = _ack;
                if (gen != _generation)
                {
                    ackRef.Set();
                    return 0;
                }
            }
            try
            {
                if (lParam == 1)
                {
                    if (_active) _scheduler.SetInterval(TimerTick, FallbackTickMs, TickFrame);
                }
                else
                {
                    TickFrame();
                }
            }
            finally
            {
                ackRef.Set();
            }
            return 0;
        }
        if (msg == NativeMethods.WM_DESTROY)
        {
            lock (_vsyncLock)
            {
                _hwnd = 0;
                _active = false;
            }
            return 0;
        }
        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        _closed = true;
        Cancel();
        CancelPreCover(keepCapture: false);
        var th = _vsyncThread;
        _vsyncThread = null;
        if (th is not null && th.IsAlive && th != Thread.CurrentThread)
        {
            th.Join(250);
        }
        foreach (var hwnd in _preCoverWindows.Values.ToList())
        {
            if (hwnd != 0) NativeMethods.DestroyWindow(hwnd);
        }
        _preCoverWindows.Clear();
        _preCoverMonitorByHwnd.Clear();
        lock (_vsyncLock)
        {
            if (_hwnd != 0) { NativeMethods.DestroyWindow(_hwnd); _hwnd = 0; }
        }
        if (_gutterBrush != 0) { NativeMethods.DeleteObject(_gutterBrush); _gutterBrush = 0; }
        if (_classRegistered) { _classRegistered = false; NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null)); }
        if (_preCoverClassRegistered) { _preCoverClassRegistered = false; NativeMethods.UnregisterClassW(_preCoverClassName, NativeMethods.GetModuleHandleW(null)); }
    }
}
