using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>
/// DWM の画面更新（DwmFlush）ごとに UI スレッドへフレームを届ける共用の時計。
/// 一覧の開閉・ゴーストの吸い込み・スペースの出現を同じフレームで進め、WM_TIMER の 15.6ms 刻みのずれを避ける。
/// 購読者がいる間だけ専用スレッドを回し、UI スレッドが前のフレームを処理し終えるまで次を送らない。
/// </summary>
internal sealed class VsyncFrameClock : IDisposable
{
    private const string TimerFlushIdle = "vsync_clock_after_animations";
    private static readonly nint HwndMessage = new(-3);

    private readonly ITimerScheduler _scheduler;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;
    private readonly bool _classRegistered;
    private nint _hwnd;

    private readonly Dictionary<string, Func<long, bool>> _subscribers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deferring = new(StringComparer.Ordinal);
    private readonly List<Action> _afterAnimations = [];

    private readonly object _lock = new();
    private ManualResetEventSlim _ack = new(true);
    private Thread? _thread;
    private int _gen;
    private volatile bool _disposed;

    public VsyncFrameClock(ITimerScheduler scheduler)
    {
        _scheduler = scheduler;
        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.VsyncClock.{GetHashCode():x}";
        var hinst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hinst,
            lpszClassName = _className,
        };
        _classRegistered = NativeMethods.RegisterClassExW(ref wc) != 0;
        if (_classRegistered)
        {
            _hwnd = NativeMethods.CreateWindowExW(0, _className, "", 0, 0, 0, 0, 0, HwndMessage, 0, hinst, 0);
        }
    }

    /// <summary>吸い込み・出現など、終わるまで重い処理を待たせるアニメーションが動いているか。</summary>
    public bool IsDeferringWork => _deferring.Count > 0;

    /// <param name="onFrame">フレーム時刻（Stopwatch のティック）を受け取り、続けるなら true を返す。</param>
    /// <param name="defersWork">動いている間、<see cref="RunWhenIdle"/> の処理を後ろへ回す。</param>
    public void Subscribe(string key, Func<long, bool> onFrame, bool defersWork)
    {
        if (_disposed) return;
        _subscribers[key] = onFrame;
        if (defersWork) _deferring.Add(key);
        else _deferring.Remove(key);
        EnsureRunning();
    }

    public void Unsubscribe(string key)
    {
        if (!_subscribers.Remove(key)) return;
        AfterRemoved(key);
    }

    /// <summary>吸い込み・出現アニメが動いていなければすぐ、動いていれば全部終わってから実行する。</summary>
    public void RunWhenIdle(Action action)
    {
        if (_disposed) return;
        if (!IsDeferringWork)
        {
            action();
            return;
        }
        _afterAnimations.Add(action);
    }

    private void AfterRemoved(string key)
    {
        if (_deferring.Remove(key) && _deferring.Count == 0 && _afterAnimations.Count > 0)
        {
            // 最後のフレームを画面に出してから実行する
            _scheduler.SetOnce(TimerFlushIdle, 16, FlushAfterAnimations);
        }
        if (_subscribers.Count == 0) StopThread();
    }

    private void FlushAfterAnimations()
    {
        if (IsDeferringWork) return;
        var actions = _afterAnimations.ToList();
        _afterAnimations.Clear();
        foreach (var a in actions)
        {
            try { a(); } catch { }
        }
    }

    private void OnFrame(int gen)
    {
        ManualResetEventSlim ack;
        lock (_lock)
        {
            ack = _ack;
            if (gen != _gen)
            {
                ack.Set();
                return;
            }
        }
        try
        {
            var now = Stopwatch.GetTimestamp();
            foreach (var (key, callback) in _subscribers.ToList())
            {
                if (!_subscribers.TryGetValue(key, out var current) || !ReferenceEquals(current, callback)) continue;
                bool keep;
                try { keep = callback(now); }
                catch { keep = false; }
                // コールバック内で同じキーに付け替えた場合は外さない
                if (!keep && _subscribers.TryGetValue(key, out var after) && ReferenceEquals(after, callback))
                {
                    _subscribers.Remove(key);
                    AfterRemoved(key);
                }
            }
        }
        finally
        {
            ack.Set();
        }
    }

    private void EnsureRunning()
    {
        if (_hwnd == 0 || _thread is { IsAlive: true }) return;
        int gen;
        ManualResetEventSlim ack;
        lock (_lock)
        {
            gen = ++_gen;
            _ack.Set();
            ack = new ManualResetEventSlim(true);
            _ack = ack;
        }
        var target = _hwnd;
        _thread = new Thread(() => RunLoop(gen, ack, target))
        {
            IsBackground = true,
            Name = "LiltSpace.VsyncFrameClock",
        };
        _thread.Start();
    }

    private void RunLoop(int gen, ManualResetEventSlim ack, nint target)
    {
        var periodSet = false;
        try { periodSet = NativeMethods.timeBeginPeriod(1) == 0; } catch { }
        try
        {
            while (!_disposed)
            {
                if (!ack.Wait(40))
                {
                    lock (_lock) { if (_gen != gen) return; }
                    continue;
                }
                lock (_lock) { if (_disposed || _gen != gen) return; }
                if (NativeMethods.DwmFlush() != 0) Thread.Sleep(8);
                lock (_lock)
                {
                    if (_disposed || _gen != gen) return;
                    ack.Reset();
                    if (!NativeMethods.PostMessageW(target, NativeMethods.WM_MC_ANIM_VSYNC, (nuint)gen, 0))
                    {
                        ack.Set();
                        return;
                    }
                }
            }
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (periodSet) { try { NativeMethods.timeEndPeriod(1); } catch { } }
        }
    }

    private void StopThread()
    {
        lock (_lock)
        {
            _gen++;
            _ack.Set();
        }
        _thread = null;
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == NativeMethods.WM_MC_ANIM_VSYNC)
        {
            try { OnFrame((int)wParam); } catch { }
            return 0;
        }
        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _subscribers.Clear();
        _deferring.Clear();
        _afterAnimations.Clear();
        _scheduler.Cancel(TimerFlushIdle);
        var th = _thread;
        StopThread();
        if (th is not null && th.IsAlive && th != Thread.CurrentThread)
        {
            th.Join(250);
        }
        if (_hwnd != 0)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (_classRegistered)
        {
            NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null));
        }
    }
}
