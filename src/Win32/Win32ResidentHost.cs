using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Win32;

/// <summary>
/// 単一 UI スレッドの Win32 メッセージループ・ホットキー・トレイアイコン・タイマー・
/// WinEventHook（前面化/最小化解除）・専用スレッド WH_MOUSE_LL（30ms 同期ゲート付きタスクバー押下監視）・
/// オーバーレイ群（HUD / スライド遷移 / スペース一覧 / カスタムフライアウト / 設定ウィンドウ）を統合管理する。
/// </summary>
public sealed class Win32ResidentHost : IPlatformAdapter, ITimerScheduler, IDisposable
{
    public const string ControlWindowTitle = "LiltSpace.MessageHost.Control";
    private const uint TrayIconId = 1;

    private const int CmdOverview = 1001;
    private const int CmdAddSpace = 1002;
    private const int CmdRemoveSpace = 1003;
    private const int CmdRestoreAll = 1004;
    private const int CmdSettings = 1005;
    private const int CmdApplyUpdate = 1006;
    private const int CmdCheckUpdates = 1007;
    private const int CmdTutorial = 1008;
    private const int CmdQuit = 1009;

    private const int TaskbarClickMaxMovePx = 8;
    private const double TaskbarClickMaxSeconds = 1.5;
    private const int PreCoverSyncGateMs = 30;
    private const int MaxTaskbars = 16;
    private const double TaskbarRectRetrySeconds = 0.5;

    private static readonly HashSet<string> ShellNonTaskbarClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "CabinetWClass",
        "ExploreWClass",
        "Progman",
        "WorkerW",
        "#32770",
        "#32768",
        "OperationStatusWindow",
    };

    private sealed record HookDownPoint(int X, int Y, long At);

    /// <summary>
    /// 破棄不要のマネージド同期ゲート（WaitHandle 未参照のため OS ハンドル非確保・ObjectDisposedException 根絶）。
    /// </summary>
    private sealed class PreCoverSyncGate
    {
        private readonly ManualResetEventSlim _done = new(false);
        private int _released;

        public bool IsReleased => Volatile.Read(ref _released) != 0;
        public void MarkReleased() => Volatile.Write(ref _released, 1);
        public void SignalDone() => _done.Set();
        public void Wait(int timeoutMs) => _done.Wait(timeoutMs);
    }

    private sealed record TaskbarMouseEvent(
        uint Message,
        int X,
        int Y,
        long AtTicks,
        PreCoverSyncGate? Gate = null);

    private readonly Win32Monitors _monitors = new();
    private readonly Win32ProcessAccess _processAccess = new();
    private readonly Win32WindowEnumerator _enumerator;
    private readonly Win32WindowControl _windowControl;
    private readonly ShowWindowHider _hider;
    private readonly SpaceSnapshotCache _snapshotCache = new();
    private readonly Action<string>? _onLog;
    private string _slideMonitorId = "";
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly string _className;

    private nint _hwnd;
    private nint _suspendResumeHandle;
    private bool _classRegistered;
    private uint _taskbarCreatedMsg;
    private nint _customHicon;
    private string? _customHiconThemeId;
    private bool _trayAdded;
    private bool _disposed;
    private bool _menuOpen;
    private bool _quitRequested;
    private Exception? _callbackException;

    private readonly Dictionary<string, (nuint Id, bool Repeat, Action Callback)> _timersByName = [];
    private readonly Dictionary<nuint, string> _timerNamesById = [];
    private nuint _nextTimerId = 100;
    private readonly HashSet<int> _registeredHotkeys = [];
    private readonly ConcurrentQueue<Action> _uiActions = new();

    // WinEventHook 関連
    private NativeMethods.WinEventProc? _fgHookProc;
    private nint _fgHook;
    private nint _minHook;
    private readonly List<Delegate> _retainedHookProcs = [];

    // 専用スレッド WH_MOUSE_LL タスクバークリック監視
    private Thread? _mouseHookThread;
    private volatile uint _mouseHookThreadId;
    private volatile bool _mouseHookStopRequested;
    private NativeMethods.HookProc? _mouseHookProc;
    private nint _mouseHookHandle;
    private readonly ManualResetEventSlim _mouseHookReady = new(false);
    private readonly ConcurrentQueue<TaskbarMouseEvent> _mouseEvents = new();
    private volatile bool _preCoverArmed;
    private volatile (PixelRect Bar, PixelRect? Notify)[] _taskbarRects = [];
    private uint _trayPid;
    private long _lastTaskbarRectRetryTicks;
    private long _hookLastDownAt;
    private HookDownPoint? _hookDown;
    private HookDownPoint? _hookDownFromMain;
    private HookDownPoint? _taskbarDown;
    private PreCoverSyncGate? _pendingGate;

    private readonly GdiplusHudOverlay _hud;
    private readonly Win32SlideTransition _slide;
    private readonly MultiMonitorOverview _overview;
    private readonly Win32TrayFlyoutMenu _flyout;
    private readonly Win32SettingsWindow _settingsWindow;
    private TutorialCard? _tutorial;
    private bool _altPressRead;
    private long _lastTrayMenuTicks;

    private string _themeId = ThemeCatalog.DefaultThemeId;
    private string _overviewShortcut = "Ctrl+Alt+↑";
    private string _addSpaceShortcut = "Ctrl+Alt+N";
    private string _removeSpaceShortcut = "Ctrl+Alt+W";
    private bool _startupEnabled;
    private const string TimerSwipeWatch = "touchpad_swipe_watch";
    private const int SwipeWatchMs = 30;
    /// <summary>報告が途絶えてから、権限の高いアプリに遮られたか確かめるまでの時間。</summary>
    private const double SwipeCutOffMs = 300;
    private readonly TouchpadRawInput _touchpad = new();
    private SwipeStage? _swipeStage;
    private SwipeRecognizer? _swipe;
    private nint _swipeDevice;
    private UpdateUiState _updateState = UpdateUiState.Idle;

    /// <summary>ドラッグ開始時に撮ったウィンドウの画像を、ドロップ時に撮り直さず使える時間。</summary>
    private const int WindowPreviewReuseMs = 10_000;

    public int OwnPid => Environment.ProcessId;
    public bool IsElevated => _processAccess.IsCurrentProcessElevated;
    public ShowWindowHider Hider => _hider;
    public Win32WindowEnumerator Enumerator => _enumerator;
    public Win32Monitors Monitors => _monitors;
    public Win32ProcessAccess ProcessAccess => _processAccess;
    public bool IsOverviewVisible => _overview.IsVisible;
    public bool IsOverviewInteracting => _overview.IsInteracting;
    public OverviewCallbacks OverviewCallbacks => _overview.Callbacks;
    public SettingsWindowCallbacks SettingsCallbacks => _settingsWindow.Callbacks;

    /// <summary>自動更新を行わない版で、設定画面の「自動で更新を確認」の代わりに出す案内。</summary>
    public void SetAutoUpdateUnavailable(string? message) => _settingsWindow.SetAutoUpdateUnavailable(message);
    public string LastTransitionBeginSource => _slide.LastBeginSource;
    public bool IsPreCoverActive => _slide.IsPreCoverActive;

    public Action<int>? OnHotkey { get; set; }
    public Action? OnDisplayChange { get; set; }
    public Action? OnPowerResume { get; set; }
    public Action? OnQueryAppUpdateEndSession { get; set; }
    public Action? OnEndSessionCanceled { get; set; }
    public Action<bool>? OnEndSession { get; set; }
    public Action<long, long>? OnForegroundChanged { get; set; }
    public Action? OnOwnWindowActivated { get; set; }
    public Action<long, long>? OnWindowMinimized { get; set; }
    public Action<long, long>? OnWindowRestored { get; set; }
    public Action<bool>? OnTaskbarMouseDown { get; set; }
    public Action<bool>? OnTaskbarMouseUp { get; set; }
    public Action? OnOtherMouseDown { get; set; }
    public Action? OnOpenOverview { get; set; }
    public Action? OnOverviewHidden { get; set; }
    public Action? OnOpenSettings { get; set; }
    public Action? OnOpenTutorial { get; set; }
    public Action<TutorialCommand>? OnTutorialCommand { get; set; }
    public Action? OnAddSpace { get; set; }
    public Action? OnRemoveSpace { get; set; }
    public Action? OnRestoreAll { get; set; }
    public Action? OnCheckUpdates { get; set; }
    public Action? OnApplyUpdate { get; set; }
    public Action<bool>? OnQuitRequested { get; set; }

    public Win32ResidentHost(
        string initialThemeId = ThemeCatalog.DefaultThemeId,
        string initialHideMode = AppSettings.DefaultHideMode,
        Action<string>? onLog = null)
    {
        _onLog = onLog;
        _themeId = ThemeCatalog.Normalize(initialThemeId);
        _enumerator = new Win32WindowEnumerator(_monitors, _processAccess);
        _windowControl = new Win32WindowControl(_enumerator, _processAccess);
        _hider = new ShowWindowHider(
            _enumerator,
            _processAccess,
            _monitors.GetAll,
            hideMode: initialHideMode,
            parkOffscreen: true);
        if (_onLog is not null) _hider.SetLog(_onLog);

        _wndProcDelegate = WndProc;
        _className = $"LiltSpace.Host.{GetHashCode():x}";
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

        CreateMessageWindow();

        _hud = new GdiplusHudOverlay(this, _themeId);
        _slide = new Win32SlideTransition(this, _snapshotCache);
        _overview = new MultiMonitorOverview(this, _snapshotCache, _themeId)
        {
            OnAllHidden = () =>
            {
                _windowControl.LockForeground(false);
                OnOverviewHidden?.Invoke();
            },
        };
        _flyout = new Win32TrayFlyoutMenu(this, DispatchMenuCommand, _ => { }, _themeId);
        _settingsWindow = new Win32SettingsWindow
        {
            OnActivated = () => OnOwnWindowActivated?.Invoke(),
        };

        AddOrUpdateTrayIcon(add: true);
    }

    private void CreateMessageWindow()
    {
        var hinst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hinst,
            lpszClassName = _className,
        };
        if (NativeMethods.RegisterClassExW(ref wc) == 0)
        {
            throw new InvalidOperationException("Win32 ホストウィンドウクラスの登録に失敗しました。");
        }
        _classRegistered = true;

        _hwnd = NativeMethods.CreateWindowExW(
            NativeMethods.WS_EX_TOOLWINDOW,
            _className,
            ControlWindowTitle,
            NativeMethods.WS_POPUP,
            0, 0, 0, 0, 0, 0, hinst, 0);
        if (_hwnd == 0)
        {
            throw new InvalidOperationException("Win32 ホストウィンドウの作成に失敗しました。");
        }
        try
        {
            // Modern Standby (S0 Low Power Idle) 環境でも WM_POWERBROADCAST を確実に受け取るため登録する
            _suspendResumeHandle = NativeMethods.RegisterSuspendResumeNotification(_hwnd, NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        }
        catch { }
    }

    public int RunMessageLoop()
    {
        while (NativeMethods.GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);
        }
        if (_callbackException is not null)
        {
            var ex = _callbackException;
            _callbackException = null;
            throw new InvalidOperationException("Win32 コールバック内で未処理例外が発生しました。", ex);
        }
        return 0;
    }

    private void RecordCallbackException(Exception ex)
    {
        _callbackException ??= ex;
        try { _onLog?.Invoke($"未捕捉コールバック例外: {ex}"); } catch { }
        NativeMethods.PostQuitMessage(1);
    }

    public void PostUiAction(Action action)
    {
        if (_disposed || _hwnd == 0) return;
        _uiActions.Enqueue(action);
        NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_APP_INVOKE, 0, 0);
    }

    // --- WinEventHook（前面化・最小化開始/解除）---

    public void StartForegroundWatch()
    {
        if (_fgHook != 0 || _minHook != 0) return;
        _fgHookProc = OnWinEvent;
        const uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        _fgHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            0,
            _fgHookProc,
            0,
            0,
            flags);
        if (_fgHook == 0)
        {
            _onLog?.Invoke("前面ウィンドウの監視を開始できませんでした");
        }
        _minHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
            NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
            0,
            _fgHookProc,
            0,
            0,
            flags);
        if (_minHook == 0)
        {
            _onLog?.Invoke("最小化イベントの監視を開始できませんでした");
        }
    }

    private void StopForegroundWatch()
    {
        var unhookFailed = false;
        if (_fgHook != 0)
        {
            if (!NativeMethods.UnhookWinEvent(_fgHook)) unhookFailed = true;
            _fgHook = 0;
        }
        if (_minHook != 0)
        {
            if (!NativeMethods.UnhookWinEvent(_minHook)) unhookFailed = true;
            _minHook = 0;
        }
        if (unhookFailed && _fgHookProc is not null)
        {
            _retainedHookProcs.Add(_fgHookProc);
        }
        _fgHookProc = null;
    }

    private void OnWinEvent(nint hHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (hwnd == 0 || idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF) return;
        try
        {
            var rootOwner = (long)NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOTOWNER);
            var h = (long)hwnd;
            if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
            {
                OnForegroundChanged?.Invoke(h, rootOwner);
            }
            else if (eventType == NativeMethods.EVENT_SYSTEM_MINIMIZESTART)
            {
                OnWindowMinimized?.Invoke(h, rootOwner);
            }
            else if (eventType == NativeMethods.EVENT_SYSTEM_MINIMIZEEND)
            {
                OnWindowRestored?.Invoke(h, rootOwner);
            }
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"前面ウィンドウの変化を処理できませんでした: {ex.Message}");
        }
    }

    // --- 専用スレッド WH_MOUSE_LL（タスクバー押下/押上・30ms 同期ゲート）---

    public void StartMouseWatch()
    {
        if (_mouseHookThread is not null) return;
        _mouseHookStopRequested = false;
        RefreshTaskbarRects();
        _mouseHookReady.Reset();
        _mouseHookThread = new Thread(MouseHookThreadMain)
        {
            IsBackground = true,
            Name = "LiltSpace.TaskbarMouseHook",
        };
        _mouseHookThread.Start();
        _mouseHookReady.Wait(1000);
    }

    private void StopMouseWatch()
    {
        _mouseHookStopRequested = true;
        Volatile.Read(ref _pendingGate)?.SignalDone();
        var tid = _mouseHookThreadId;
        var thread = _mouseHookThread;
        _mouseHookThread = null;
        _mouseHookThreadId = 0;
        if (tid != 0)
        {
            NativeMethods.PostThreadMessageW(tid, NativeMethods.WM_QUIT, 0, 0);
        }
        if (thread is not null && !thread.Join(1000))
        {
            if (_mouseHookProc is not null) _retainedHookProcs.Add(_mouseHookProc);
        }
    }

    private void MouseHookThreadMain()
    {
        NativeMethods.PeekMessageW(out _, 0, NativeMethods.WM_USER, NativeMethods.WM_USER, NativeMethods.PM_NOREMOVE);
        _mouseHookThreadId = NativeMethods.GetCurrentThreadId();
        if (_mouseHookStopRequested)
        {
            _mouseHookReady.Set();
            return;
        }
        _mouseHookProc = OnLowLevelMouse;
        _mouseHookHandle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseHookProc, 0, 0);
        _mouseHookReady.Set();
        if (_mouseHookHandle == 0)
        {
            _onLog?.Invoke("タスクバーのマウス監視フックを登録できませんでした");
            return;
        }
        try
        {
            if (_mouseHookStopRequested) return;
            while (NativeMethods.GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                if (_mouseHookStopRequested) break;
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            var h = _mouseHookHandle;
            _mouseHookHandle = 0;
            if (h != 0 && !NativeMethods.UnhookWindowsHookEx(h) && _mouseHookProc is not null)
            {
                _retainedHookProcs.Add(_mouseHookProc);
            }
        }
    }

    private nint OnLowLevelMouse(int nCode, nuint wParam, nint lParam)
    {
        try
        {
            if (nCode == NativeMethods.HC_ACTION && lParam != 0)
            {
                var msg = (uint)wParam;
                if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_LBUTTONUP)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    var x = info.pt.X;
                    var y = info.pt.Y;
                    var now = Stopwatch.GetTimestamp();

                    if (msg == NativeMethods.WM_LBUTTONDOWN)
                    {
                        Volatile.Write(ref _hookLastDownAt, now);
                        if (_preCoverArmed && PointInTaskbarRects(_taskbarRects, x, y))
                        {
                            Volatile.Write(ref _hookDown, new HookDownPoint(x, y, now));
                        }
                        else
                        {
                            Volatile.Write(ref _hookDown, null);
                        }
                        Volatile.Write(ref _hookDownFromMain, null);
                        _mouseEvents.Enqueue(new TaskbarMouseEvent(msg, x, y, now));
                        if (_hwnd != 0) NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_APP_TASKBAR_MOUSE, 0, 0);
                    }
                    else
                    {
                        var down = Volatile.Read(ref _hookDown) ?? Volatile.Read(ref _hookDownFromMain);
                        Volatile.Write(ref _hookDown, null);
                        Volatile.Write(ref _hookDownFromMain, null);

                        if (_preCoverArmed && down is not null && IsShortClick(down.X, down.Y, down.At, x, y, now) && _hwnd != 0)
                        {
                            var gate = new PreCoverSyncGate();
                            Volatile.Write(ref _pendingGate, gate);
                            _mouseEvents.Enqueue(new TaskbarMouseEvent(msg, x, y, now, gate));
                            if (NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_APP_TASKBAR_MOUSE, 0, 0))
                            {
                                gate.Wait(PreCoverSyncGateMs);
                            }
                            gate.MarkReleased();
                            Volatile.Write(ref _pendingGate, null);
                        }
                        else
                        {
                            _mouseEvents.Enqueue(new TaskbarMouseEvent(msg, x, y, now));
                            if (_hwnd != 0) NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_APP_TASKBAR_MOUSE, 0, 0);
                        }
                    }
                }
            }
        }
        catch { }
        return NativeMethods.CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
    }

    private void ProcessTaskbarMouseEvents()
    {
        var batch = new List<TaskbarMouseEvent>();
        while (_mouseEvents.TryDequeue(out var ev))
        {
            batch.Add(ev);
        }
        if (batch.Count == 0) return;

        var shouldRefreshTaskbarRects = false;
        try
        {
            for (var i = 0; i < batch.Count; i++)
            {
                var ev = batch[i];
                if (ev.Message == NativeMethods.WM_LBUTTONDOWN)
                {
                    var isLatestDown = Volatile.Read(ref _hookLastDownAt) == ev.AtTicks;
                    if (IsTaskbarPoint(ev.X, ev.Y))
                    {
                        var pt = new HookDownPoint(ev.X, ev.Y, ev.AtTicks);
                        _taskbarDown = pt;
                        if (isLatestDown)
                        {
                            Volatile.Write(ref _hookDownFromMain, pt);
                        }
                        // 後続に未ゲート（Gate==null）または 30ms 切れ解放済みの押上がある場合は撮影汚染を防ぐ
                        var laterUp = batch.Skip(i + 1).FirstOrDefault(e => e.Message == NativeMethods.WM_LBUTTONUP);
                        if (laterUp is not null && (laterUp.Gate is null || laterUp.Gate.IsReleased))
                        {
                            CancelPreCover(keepCapture: false);
                        }
                        else
                        {
                            var cacheable = !IsTaskbarThumbnailVisible();
                            OnTaskbarMouseDown?.Invoke(cacheable);
                            if (laterUp is not null && (laterUp.Gate is null || laterUp.Gate.IsReleased))
                            {
                                CancelPreCover(keepCapture: false);
                            }
                        }
                        shouldRefreshTaskbarRects = true;
                    }
                    else
                    {
                        _taskbarDown = null;
                        if (isLatestDown) Volatile.Write(ref _hookDown, null);
                        OnOtherMouseDown?.Invoke();
                    }
                }
                else if (ev.Message == NativeMethods.WM_LBUTTONUP)
                {
                    var down = _taskbarDown;
                    _taskbarDown = null;
                    if (down is not null && IsShortClick(down.X, down.Y, down.At, ev.X, ev.Y, ev.AtTicks))
                    {
                        // ゲート待機中（30ms 以内）の押上のみ先行カバーを許可し、未ゲート/タイムアウト時はクリック時刻のみ記録する
                        var showPreCover = ev.Gate is not null && !ev.Gate.IsReleased;
                        OnTaskbarMouseUp?.Invoke(showPreCover);
                    }
                }
            }
        }
        finally
        {
            foreach (var ev in batch)
            {
                ev.Gate?.SignalDone();
            }
        }

        // タスクバー矩形再調査は全同期ゲート解放後に実行し、フック待機時間を伸ばさない
        if (shouldRefreshTaskbarRects)
        {
            RefreshTaskbarRects();
        }
    }

    private static bool IsShortClick(int x0, int y0, long t0, int x1, int y1, long t1)
    {
        if (Math.Abs(x1 - x0) > TaskbarClickMaxMovePx || Math.Abs(y1 - y0) > TaskbarClickMaxMovePx) return false;
        var dt = (t1 - t0) / (double)Stopwatch.Frequency;
        return dt >= 0 && dt <= TaskbarClickMaxSeconds;
    }

    private static bool PointInRect(PixelRect r, int x, int y) =>
        x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;

    private static bool PointInTaskbarRects((PixelRect Bar, PixelRect? Notify)[] rects, int x, int y)
    {
        for (var i = 0; i < rects.Length; i++)
        {
            var (bar, notify) = rects[i];
            if (!PointInRect(bar, x, y)) continue;
            if (notify is { } n && PointInRect(n, x, y)) return false;
            return true;
        }
        return false;
    }

    public void RefreshTaskbarRects()
    {
        var list = new List<(PixelRect Bar, PixelRect? Notify)>();
        uint primaryPid = 0;
        foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            nint cur = 0;
            for (var n = 0; n < MaxTaskbars; n++)
            {
                cur = NativeMethods.FindWindowExW(0, cur, cls, null);
                if (cur == 0) break;
                if (cls == "Shell_TrayWnd" && primaryPid == 0)
                {
                    NativeMethods.GetWindowThreadProcessId(cur, out primaryPid);
                }
                if (!NativeMethods.IsWindowVisible(cur)) continue;
                if (!NativeMethods.GetWindowRect(cur, out var r)) continue;
                var barRect = new PixelRect(r.Left, r.Top, r.Right, r.Bottom);
                if (barRect.Width <= 0 || barRect.Height <= 0) continue;

                PixelRect? notifyRect = null;
                var notifyHwnd = NativeMethods.FindWindowExW(cur, 0, "TrayNotifyWnd", null);
                if (notifyHwnd != 0 && NativeMethods.GetWindowRect(notifyHwnd, out var nr))
                {
                    var nRect = new PixelRect(nr.Left, nr.Top, nr.Right, nr.Bottom);
                    if (nRect.Width > 0 && nRect.Height > 0) notifyRect = nRect;
                }
                list.Add((barRect, notifyRect));
            }
        }
        _taskbarRects = list.ToArray();
        if (primaryPid != 0) _trayPid = primaryPid;
    }

    private void EnsureTaskbarInfo()
    {
        if (_taskbarRects.Length > 0 && _trayPid != 0) return;
        var now = Stopwatch.GetTimestamp();
        if ((now - _lastTaskbarRectRetryTicks) / (double)Stopwatch.Frequency < TaskbarRectRetrySeconds) return;
        _lastTaskbarRectRetryTicks = now;
        RefreshTaskbarRects();
    }

    private bool IsTaskbarPoint(int x, int y)
    {
        EnsureTaskbarInfo();
        var hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT(x, y));
        if (hwnd == 0) return PointInTaskbarRects(_taskbarRects, x, y);

        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == 0) root = hwnd;
        var cls = Win32WindowEnumerator.GetClassName(root);
        if (string.Equals(cls, "TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (bar, notify) in _taskbarRects)
            {
                if (notify is { } n && PointInRect(n, x, y)) return false;
            }
            return true;
        }
        if (ShellNonTaskbarClasses.Contains(cls)) return false;
        NativeMethods.GetWindowThreadProcessId(root, out var pid);
        if (pid != 0 && pid == _trayPid && PointInTaskbarRects(_taskbarRects, x, y))
        {
            return true;
        }
        return false;
    }

    private static readonly HashSet<string> TaskSwitcherClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame",
        "TaskSwitcherWnd",
        "TaskSwitcherOverlayWnd",
    };

    public bool IsTaskbarWindow(long hwnd)
    {
        if (hwnd <= 0) return false;
        EnsureTaskbarInfo();
        var root = NativeMethods.GetAncestor((nint)hwnd, NativeMethods.GA_ROOT);
        if (root == 0) root = (nint)hwnd;
        var cls = Win32WindowEnumerator.GetClassName(root);
        if (string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cls, "TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (ShellNonTaskbarClasses.Contains(cls)) return false;
        NativeMethods.GetWindowThreadProcessId(root, out var pid);
        return pid != 0 && pid == _trayPid;
    }

    public bool IsTaskSwitcherWindow(long hwnd)
    {
        if (hwnd <= 0) return false;
        var root = NativeMethods.GetAncestor((nint)hwnd, NativeMethods.GA_ROOT);
        if (root == 0) root = (nint)hwnd;
        var cls = Win32WindowEnumerator.GetClassName(root);
        if (!TaskSwitcherClasses.Contains(cls)) return false;
        if (string.Equals(cls, "XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase))
        {
            EnsureTaskbarInfo();
            NativeMethods.GetWindowThreadProcessId(root, out var pid);
            if (_trayPid == 0 || pid != _trayPid) return false;
            // タスクバー直上の小さな XAML フライアウト/オーバーフロー窓を除外し、Alt+Tab / Win+Tab 本体のみを対象にする
            if (!NativeMethods.GetWindowRect(root, out var r) ||
                (r.Right - r.Left) < 260 || (r.Bottom - r.Top) < 140)
            {
                return false;
            }
        }
        return true;
    }

    public bool IsForegroundStagingWindow(long hwnd)
    {
        if (hwnd <= 0) return false;
        var root = NativeMethods.GetAncestor((nint)hwnd, NativeMethods.GA_ROOT);
        if (root == 0) root = (nint)hwnd;
        return string.Equals(Win32WindowEnumerator.GetClassName(root), "ForegroundStaging", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsOwnProcessWindow(long hwnd)
    {
        if (hwnd <= 0) return false;
        NativeMethods.GetWindowThreadProcessId((nint)hwnd, out var pid);
        return pid != 0 && (int)pid == OwnPid;
    }

    public uint? GetLastInputTick()
    {
        var info = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>() };
        return NativeMethods.GetLastInputInfo(ref info) ? info.dwTime : null;
    }

    public uint? GetCurrentTickCount() => unchecked((uint)Environment.TickCount);

    /// <summary>
    /// キーがいま押されているか。GetAsyncKeyState は「前に読んだあとで押された」という印も返し、読むと消してしまう。
    /// Alt の印は Alt+Tab の見分けに使うので、ここで消したぶんを覚えておく。
    /// </summary>
    private bool IsKeyDown(int virtualKey)
    {
        var state = NativeMethods.GetAsyncKeyState(virtualKey);
        if (virtualKey == NativeMethods.VK_MENU && (state & 1) != 0) _altPressRead = true;
        return (state & 0x8000) != 0;
    }

    public void ClearWindowSwitchKeyLatch()
    {
        _altPressRead = false;
        _ = NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU);
        _ = NativeMethods.GetAsyncKeyState(NativeMethods.VK_TAB);
        _ = NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE);
    }

    public bool IsWindowSwitchKeyActiveOrPressed()
    {
        var alt = NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU);
        var tab = NativeMethods.GetAsyncKeyState(NativeMethods.VK_TAB);
        var esc = NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE);
        var altPressed = (alt & 0x8001) != 0 || _altPressRead;
        _altPressRead = false;
        return altPressed && ((tab & 0x8001) != 0 || (esc & 0x8001) != 0);
    }

    public long GetRootWindow(long hwnd)
    {
        if (hwnd <= 0) return 0;
        var root = (long)NativeMethods.GetAncestor((nint)hwnd, NativeMethods.GA_ROOT);
        return root > 0 ? root : hwnd;
    }

    public long GetRootOwnerWindow(long hwnd)
    {
        if (hwnd <= 0) return 0;
        var root = (long)NativeMethods.GetAncestor((nint)hwnd, NativeMethods.GA_ROOTOWNER);
        return root > 0 ? root : hwnd;
    }

    private static bool IsTaskbarThumbnailVisible()
    {
        var thumb = NativeMethods.FindWindowW("TaskListThumbnailWnd", null);
        return thumb != 0 && NativeMethods.IsWindowVisible(thumb);
    }

    public void SetPreCoverArmed(bool armed) => _preCoverArmed = armed;

    public void PreCaptureSpaceTransition(IReadOnlyList<PreCaptureTarget> targets, bool cacheable = true) =>
        _slide.PreCapture(targets, cacheable);

    public void ShowPreCover(int timeoutMs = TransitionTimings.PreCoverTimeoutMs) =>
        _slide.ShowPreCover(timeoutMs);

    public void CancelPreCover(bool keepCapture = false) =>
        _slide.CancelPreCover(keepCapture);

    // --- ITimerScheduler ---

    public void SetOnce(string name, int delayMs, Action callback)
    {
        Cancel(name);
        if (_hwnd == 0) return;
        var id = _nextTimerId++;
        var ms = (uint)Math.Max(10, delayMs);
        if (NativeMethods.SetTimer(_hwnd, id, ms, 0) != 0)
        {
            _timersByName[name] = (id, false, callback);
            _timerNamesById[id] = name;
        }
    }

    public void SetInterval(string name, int intervalMs, Action callback)
    {
        Cancel(name);
        if (_hwnd == 0) return;
        var id = _nextTimerId++;
        var ms = (uint)Math.Max(10, intervalMs);
        if (NativeMethods.SetTimer(_hwnd, id, ms, 0) != 0)
        {
            _timersByName[name] = (id, true, callback);
            _timerNamesById[id] = name;
        }
    }

    public void Cancel(string name)
    {
        if (!_timersByName.Remove(name, out var entry)) return;
        _timerNamesById.Remove(entry.Id);
        if (_hwnd != 0) NativeMethods.KillTimer(_hwnd, entry.Id);
    }

    public void CancelAll()
    {
        foreach (var entry in _timersByName.Values.ToList())
        {
            if (_hwnd != 0) NativeMethods.KillTimer(_hwnd, entry.Id);
        }
        _timersByName.Clear();
        _timerNamesById.Clear();
    }

    // --- IPlatformAdapter ---

    public IReadOnlyList<MonitorInfo> GetAllMonitors() => _monitors.GetAll();
    public MonitorInfo? MonitorFromCursor() => _monitors.FromCursor();
    public MonitorInfo? MonitorFromWindow(long hwnd) => _monitors.FromWindow(hwnd);

    public IReadOnlyList<VisibleWindow> GetManageableWindows(int ownPid, List<WindowRef> skipped) =>
        _enumerator.GetManageable(ownPid, skipped, _hider.IsParked);

    public bool IsSameWindowAlive(WindowRef window) => _enumerator.IsSameWindowAlive(window);
    public string GetWindowTitle(long hwnd) => _enumerator.GetTitle(hwnd);
    public string GetProcessDisplayName(int processId) => _enumerator.GetProcessDisplayName(processId);

    public PixelRect? GetWindowRect(long hwnd)
    {
        var rect = _windowControl.GetWindowRect(hwnd);
        if (!_windowControl.IsMinimized(hwnd))
        {
            var home = _hider.ParkedHomeRect(hwnd, rect);
            if (home is not null) return home;
        }
        return rect;
    }

    public PixelRect? GetWindowNormalRect(long hwnd)
    {
        var rect = _windowControl.GetWindowNormalRect(hwnd);
        return _hider.ParkedHomeRect(hwnd, rect) ?? rect;
    }

    public bool IsWindowMinimized(long hwnd) => _windowControl.IsMinimized(hwnd);
    public bool IsWindowZoomed(long hwnd) => _windowControl.IsZoomed(hwnd);

    public bool MoveWindowToMonitor(WindowRef window, MonitorInfo targetMonitor, PixelRect? savedRect, string? hideMode, bool? maximized)
    {
        if (hideMode is null && _hider.IsParked(window))
        {
            PixelRect targetRect;
            if (_hider.ParkedRestoresMaximized(window) || _windowControl.IsZoomed(window.Handle))
            {
                targetRect = targetMonitor.WorkArea;
            }
            else
            {
                var cur = GetWindowNormalRect(window.Handle);
                var (x, y, w, h) = Win32WindowControl.FitRectToWorkArea(cur, targetMonitor.WorkArea, savedRect);
                targetRect = new PixelRect(x, y, x + w, y + h);
            }
            if (_hider.RetargetParked(window, targetRect))
            {
                return true;
            }
            // パーク失敗後の最小化フォールバック（_parkFallback）時は最小化維持のまま移設する
            return _windowControl.MoveWindowToMonitor(window, targetMonitor, savedRect, AppSettings.HideModeMinimize, maximized);
        }
        return _windowControl.MoveWindowToMonitor(window, targetMonitor, savedRect, hideMode, maximized);
    }

    public long GetForegroundWindow() => _windowControl.Foreground();

    public IReadOnlyList<long> GetOwnerChain(long hwnd) => Win32WindowControl.OwnerChain(hwnd);

    public bool IsWindowEnabled(long hwnd) => hwnd > 0 && NativeMethods.IsWindowEnabled((nint)hwnd);

    public int GetWindowThreadId(long hwnd) =>
        hwnd > 0 ? (int)NativeMethods.GetWindowThreadProcessId((nint)hwnd, out _) : 0;

    public bool TryActivateWindow(long hwnd, bool restoreMinimized = true, bool behindOverlay = false)
    {
        _windowControl.LockForeground(false);
        return _windowControl.TryActivate(hwnd, restoreMinimized, behindOverlay);
    }

    public bool LockForeground(bool locked) => _windowControl.LockForeground(locked);

    public int RegisterHotkey(int hotkeyId, Hotkey hotkey)
    {
        if (_hwnd == 0) return -1;
        var ok = NativeMethods.RegisterHotKey(_hwnd, hotkeyId, (uint)hotkey.Modifiers | NativeMethods.MOD_NOREPEAT, hotkey.VirtualKey);
        if (ok)
        {
            _registeredHotkeys.Add(hotkeyId);
            return 0;
        }
        return Marshal.GetLastWin32Error();
    }

    public void UnregisterHotkey(int hotkeyId)
    {
        if (_hwnd != 0 && _registeredHotkeys.Remove(hotkeyId))
        {
            NativeMethods.UnregisterHotKey(_hwnd, hotkeyId);
        }
    }

    public void ShowOverlay(MonitorInfo monitor, SpaceStatus status, string? message = null) =>
        _hud.Show(monitor, status, message);

    public void BeginSpaceTransition(
        MonitorInfo monitor,
        int direction,
        int sourceSpaceId = 0,
        IEnumerable<long>? sourceWindowHandles = null,
        bool cacheSourceSnapshot = true,
        bool preferCachedSource = false)
    {
        // スワイプで切り替えた直後は、落ち着く前の画面を記録に残さない
        var landing = _swipeStage?.IsLandingOn(monitor.Id) == true;
        StopSwipe();
        _slideMonitorId = monitor.Id;
        _slide.Begin(monitor, direction, sourceSpaceId, sourceWindowHandles?.ToList(), cacheSourceSnapshot && !landing, preferCachedSource || landing);
    }

    public void AnimateSpaceTransition(
        int targetSpaceId = 0,
        IEnumerable<long>? targetWindowHandles = null,
        Action? onPanStarted = null,
        Action? onFinished = null,
        SlideLanding? landing = null) =>
        _slide.Animate(_slideMonitorId, targetSpaceId, targetWindowHandles?.ToList(), onPanStarted, onFinished, landing);

    public void CancelSpaceTransition()
    {
        StopSwipe();
        _slide.Cancel();
    }

    public void PruneSpaceSnapshots(HashSet<int> validSpaceIds, HashSet<long>? validWindowHandles = null) =>
        _snapshotCache.Prune(validSpaceIds, validWindowHandles);

    public void ClearFullSpaceSnapshots() => _snapshotCache.ClearFullSnapshots();

    public void InvalidateSpaceSnapshot(int spaceId) => _snapshotCache.Invalidate(spaceId);

    public void CaptureWindowPreview(long hwnd)
    {
        if (hwnd <= 0) return;
        var rect = GetWindowRect(hwnd);
        if (_overview.IsVisible)
        {
            if (_overview.TryGetFreshBackdropForWindow(hwnd, out var bgDc, out var wa))
            {
                _snapshotCache.CaptureWindowThumbnail(hwnd, rect, bgDc, wa);
                return;
            }
            if (!_overview.CanCaptureScreenBehind(hwnd))
            {
                _snapshotCache.CaptureWindowThumbnail(hwnd, rect);
                return;
            }
            // 一覧が WDA_EXCLUDEFROMCAPTURE で撮影除外済みなら一覧背後の実画面からクロップ代替できる
        }

        // 一覧非表示中は PrintWindow が黒フレームを返した場合の代替として実画面クロップを利用する
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0)
        {
            _snapshotCache.CaptureWindowThumbnail(hwnd, rect);
            return;
        }
        try
        {
            var mon = _monitors.FromWindow(hwnd);
            var cropWa = mon?.WorkArea ?? new PixelRect(0, 0, 1920, 1080);
            _snapshotCache.CaptureWindowThumbnail(hwnd, rect, sdc, cropWa, fallbackIsScreenDc: true);
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    public void EnsureWindowPreview(long hwnd)
    {
        if (hwnd <= 0 || _snapshotCache.HasFreshWindowThumbnail(hwnd, WindowPreviewReuseMs)) return;
        CaptureWindowPreview(hwnd);
    }

    public void RunAfterOverviewAnimations(Action action) => _overview.RunAfterFrameAnimations(action);

    public void OpenOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
    {
        _windowControl.LockForeground(true);
        _overview.Open(states, activeMonitorId);
    }

    public void UpdateOverview(IReadOnlyList<OverviewState> states, string? activeMonitorId = null)
    {
        if (states.Count == 0) _windowControl.LockForeground(false);
        _overview.Update(states, activeMonitorId);
    }

    public void CloseOverview(bool animate = false, long focusHwnd = 0, Action? onBeforeHide = null)
    {
        _overview.Close(animate, focusHwnd, () =>
        {
            _windowControl.LockForeground(false);
            onBeforeHide?.Invoke();
        });
    }

    public void CloseOverviewIntoSpace(IReadOnlyList<OverviewState> states, string monitorId, int spaceId, long focusHwnd, Action? onBeforeHide)
    {
        _overview.CloseIntoSpace(states, monitorId, spaceId, focusHwnd, () =>
        {
            _windowControl.LockForeground(false);
            onBeforeHide?.Invoke();
        });
    }

    public void RestoreOverviewFocus() => _overview.RestoreFocus();

    public void CancelOverviewCloseAnimation()
    {
        _overview.CancelCloseAnimation();
        _windowControl.LockForeground(false);
    }

    public bool ShowTutorial(TutorialView view, MonitorInfo monitor)
    {
        // ほとんどの人が一度しか見ないので、使うときに作る
        _tutorial ??= new TutorialCard(
            this,
            command => PostUiAction(() => OnTutorialCommand?.Invoke(command)),
            () => _slide.IsActive || _swipeStage?.IsActive == true || _overview.IsAnimating || _overview.IsInteracting,
            IsKeyDown,
            _themeId);
        return _tutorial.Show(view, monitor);
    }

    public void HideTutorial() => _tutorial?.Hide();

    public void OpenSettingsWindow(AppSettings settings, bool startupEnabled)
    {
        var mon = _monitors.FromCursor() ?? _monitors.GetAll().FirstOrDefault();
        _settingsWindow.Open(settings, startupEnabled, mon);
    }

    public void UpdateSettingsWindow(AppSettings settings, bool startupEnabled, string? statusMessage = null, bool statusIsError = false) =>
        _settingsWindow.Update(settings, startupEnabled, statusMessage, statusIsError);

    public void SetSettingsAppIdentity(string aumid, string relaunchCommand, string displayName, string? iconResource) =>
        _settingsWindow.SetAppIdentity(aumid, relaunchCommand, displayName, iconResource);

    public void SetSettingsIconResolver(Func<string, string?> resolver) =>
        _settingsWindow.SetIconResourceResolver(resolver);

    public void SetOverviewHotkeyLabel(string label) => _overviewShortcut = label;

    public void SetSpaceHotkeyLabels(string addLabel, string removeLabel)
    {
        _addSpaceShortcut = addLabel;
        _removeSpaceShortcut = removeLabel;
    }

    public void SetTheme(string themeId)
    {
        _themeId = ThemeCatalog.Normalize(themeId);
        _hud.SetTheme(_themeId);
        _overview.SetTheme(_themeId);
        _flyout.SetTheme(_themeId);
        _settingsWindow.SetTheme(_themeId);
        _tutorial?.SetTheme(_themeId);
        AddOrUpdateTrayIcon(add: false);
    }

    public void SetStartupEnabled(bool enabled) => _startupEnabled = enabled;

    public void SetUpdateState(UpdateUiState state)
    {
        _updateState = state;
        _settingsWindow.SetUpdateState(state);
    }

    public void SetLastUpdateCheckTime(DateTimeOffset? checkedAt) =>
        _settingsWindow.SetLastUpdateCheckTime(checkedAt);

    /// <summary>Store の確認画面などの親。設定画面が開いていればそれ、なければ常駐用の隠しウィンドウ。</summary>
    /// <summary>常駐用の隠しウィンドウ。アプリの終了まで破棄されない。</summary>
    public nint Hwnd => _hwnd;

    public void NotifyTray(string title, string text, bool warning = false)
    {
        if (!_trayAdded || _hwnd == 0) return;
        var nid = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_INFO,
            szInfoTitle = title.Length > 60 ? title[..60] : title,
            szInfo = text.Length > 250 ? text[..250] : text,
            dwInfoFlags = warning ? NativeMethods.NIIF_WARNING : NativeMethods.NIIF_INFO,
        };
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref nid);
    }

    public void ShowMessageBox(string title, string text, bool warning = false)
    {
        NativeMethods.MessageBoxW(0, text, title, NativeMethods.MB_OK | (warning ? NativeMethods.MB_ICONWARNING : NativeMethods.MB_ICONINFORMATION));
    }

    public void OpenFolder(string directory)
    {
        try { Win32WindowControl.OpenFolderInExplorer(directory); } catch { }
    }

    public void OpenTouchpadSettings()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"Windows のタッチパッド設定を開けませんでした: {ex.Message}");
        }
    }

    public void RequestQuit()
    {
        _quitRequested = true;
        if (_hwnd != 0)
        {
            NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_CLOSE, 0, 0);
        }
    }

    // --- トレイアイコン & フライアウトメニュー（Win11 純正コンパクト構成）---

    private nint EnsureTrayHicon()
    {
        if (_customHicon != 0 && string.Equals(_customHiconThemeId, _themeId, StringComparison.OrdinalIgnoreCase))
        {
            return _customHicon;
        }
        var size = Math.Clamp(NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON), 16, 64);
        var next = AppIconRenderer.CreateWin32HIcon(size, _themeId);
        if (next != 0)
        {
            if (_customHicon != 0) NativeMethods.DestroyIcon(_customHicon);
            _customHicon = next;
            _customHiconThemeId = _themeId;
            return _customHicon;
        }
        return _customHicon != 0 ? _customHicon : NativeMethods.LoadIconW(0, new nint(NativeMethods.IDI_APPLICATION));
    }

    private void AddOrUpdateTrayIcon(bool add)
    {
        if (_hwnd == 0) return;
        var icon = EnsureTrayHicon();
        var ver = typeof(Win32ResidentHost).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        var nid = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WM_TRAYICON,
            hIcon = icon,
            szTip = $"LiltSpace v{ver}（左クリック: スペース一覧 / 右クリック: メニュー）",
        };
        if (add || !_trayAdded)
        {
            _trayAdded = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref nid);
        }
        else
        {
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref nid);
        }
    }

    private IReadOnlyList<TrayMenuItem> BuildMenuItems()
    {
        var list = new List<TrayMenuItem>
        {
            new("action", CmdOverview, _overview.IsVisible ? "スペース一覧を閉じる" : "スペース一覧", _overviewShortcut),
            new("action", CmdAddSpace, "スペースを追加", _addSpaceShortcut),
            new("action", CmdRemoveSpace, "このスペースを削除", _removeSpaceShortcut),
            new("separator"),
            new("action", CmdRestoreAll, "すべてのウィンドウを戻す"),
            new("action", CmdSettings, "設定..."),
            new("action", CmdTutorial, "使い方を見る"),
            new("separator"),
        };

        var (apply, check) = UpdateUiText.TrayItems(_updateState);
        if (apply is not null)
        {
            list.Add(new("action", CmdApplyUpdate, apply));
        }
        list.Add(new("action", CmdCheckUpdates, check));
        list.Add(new("action", CmdQuit, "終了", Danger: true));
        return list;
    }

    private void ShowTrayMenu()
    {
        if (_menuOpen) return;
        var now = Stopwatch.GetTimestamp();
        if ((now - _lastTrayMenuTicks) * 1000.0 / Stopwatch.Frequency < 220.0)
        {
            return;
        }
        _lastTrayMenuTicks = now;

        if (_flyout.IsVisible)
        {
            _flyout.Hide();
            return;
        }

        _overview.CancelCloseAnimation();
        NativeMethods.GetCursorPos(out var pt);
        var mon = _monitors.FromCursor() ?? _monitors.GetAll().FirstOrDefault();
        var wa = mon?.WorkArea ?? new PixelRect(0, 0, 1920, 1080);
        var dpi = mon?.DpiScale ?? 1.0;

        var items = BuildMenuItems();
        if (_flyout.Show(pt.X, pt.Y, wa, dpi, items, _themeId, onClosed: () =>
        {
            if (_overview.IsVisible) _overview.RestoreFocus();
        }))
        {
            return;
        }
        ShowFallbackPopupMenu(pt.X, pt.Y);
    }

    private void ShowFallbackPopupMenu(int x, int y)
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == 0) return;
        _menuOpen = true;
        int cmd = 0;
        try
        {
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdOverview, $"{(_overview.IsVisible ? "スペース一覧を閉じる" : "スペース一覧")}\t{_overviewShortcut}");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdAddSpace, $"スペースを追加\t{_addSpaceShortcut}");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdRemoveSpace, $"このスペースを削除\t{_removeSpaceShortcut}");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdRestoreAll, "すべてのウィンドウを戻す");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdSettings, "設定...");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdTutorial, "使い方を見る");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, 0, null);
            var (apply, check) = UpdateUiText.TrayItems(_updateState);
            if (apply is not null)
            {
                NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdApplyUpdate, apply);
            }
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdCheckUpdates, check);
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, CmdQuit, "終了");

            NativeMethods.SetForegroundWindow(_hwnd);
            cmd = NativeMethods.TrackPopupMenuEx(menu, NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY, x, y, _hwnd, 0);
            NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_NULL, 0, 0);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
            _menuOpen = false;
        }

        if (cmd > 0)
        {
            DispatchMenuCommand(cmd);
        }
        else if (_overview.IsVisible)
        {
            _overview.RestoreFocus();
        }
    }

    private void DispatchMenuCommand(int cmd)
    {
        switch (cmd)
        {
            case CmdOverview: OnOpenOverview?.Invoke(); break;
            case CmdSettings: OnOpenSettings?.Invoke(); break;
            case CmdTutorial: OnOpenTutorial?.Invoke(); break;
            case CmdAddSpace: OnAddSpace?.Invoke(); break;
            case CmdRemoveSpace: OnRemoveSpace?.Invoke(); break;
            case CmdRestoreAll: OnRestoreAll?.Invoke(); break;
            case CmdApplyUpdate: OnApplyUpdate?.Invoke(); break;
            case CmdCheckUpdates: OnCheckUpdates?.Invoke(); break;
            case CmdQuit: OnQuitRequested?.Invoke(true); break;
        }
    }

    // --- タッチパッドの横スワイプ ---

    public Action<SwipeUpdate>? OnTouchpadSwipe { get; set; }

    public bool SetTouchpadSwipe(int fingers)
    {
        PublishSwipe(_swipe?.Cancel() ?? default);
        _swipe = null;
        if (fingers <= 0)
        {
            _touchpad.Disable();
            _swipeStage?.Dispose();
            _swipeStage = null;
            return false;
        }
        _touchpad.OnFrame = OnTouchpadFrame;
        _touchpad.OnLog = _onLog;
        if (!_touchpad.Enable(_hwnd))
        {
            _onLog?.Invoke($"タッチパッドの読み取りを始められませんでした（RegisterRawInputDevices {Marshal.GetLastPInvokeError()}）");
            return false;
        }
        _swipeStage ??= new SwipeStage(_snapshotCache, PostUiAction);
        _swipe = new SwipeRecognizer(fingers);
        return TouchpadRawInput.IsPresent();
    }

    public bool IsSwipeActive => _swipeStage?.IsActive == true;

    public bool BeginSwipe(SwipeScene scene, double startedMs, double travelMm)
    {
        var interruptsSlide = _slide.IsActiveOn(scene.Monitor.Id);
        var pending = _slide.CancelForHandover();
        _slide.CancelPreCover(keepCapture: false);
        // 切り替え先の前面化がこれから行われるかもしれない
        if (interruptsSlide) ClaimForegroundRight();
        return _swipeStage?.Begin(
            scene, startedMs, travelMm, liveWindows: _hider.ParksWindows(), interruptsSlide, onFinished: interruptsSlide ? pending : null) == true;
    }

    public void DragSwipe(double offsetMm, double timeMs) => _swipeStage?.Drag(offsetMm, timeMs);

    public int ReleaseSwipe(double offsetMm, double velocityMmPerSec) => _swipeStage?.Release(offsetMm, velocityMmPerSec) ?? 0;

    public void LandSwipe(int slot, SlideLanding? landing, Action? onFinished) => _swipeStage?.Land(slot, landing, onFinished);

    public void ReturnSwipe() => _swipeStage?.Return();

    /// <summary>ほかの方法での切り替えなどが始まるので、スワイプをやめる。続きの指の動きも、離すまで無視する。</summary>
    private void StopSwipe()
    {
        if (_swipe?.IsTracking == true) PublishSwipe(_swipe.Cancel());
        _swipeStage?.Cancel();
    }

    /// <summary>
    /// 次の前面化を Windows に認めてもらう。タッチパッドの指は裏で読んでいるだけなので、
    /// そのままでは「最後に入力を受けたアプリ」と見なされず、切り替え先のウィンドウを前面にできない。
    /// </summary>
    public unsafe void ClaimForegroundRight()
    {
        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE, mouseFlags = NativeMethods.MOUSEEVENTF_MOVE };
        if (NativeMethods.SendInput(1, &input, sizeof(NativeMethods.INPUT)) != 1)
        {
            _onLog?.Invoke("スワイプ後の前面化の準備に失敗しました");
        }
    }

    private void OnTouchpadFrame(nint device, TouchpadFrame frame)
    {
        if (_swipe is null) return;
        if (device != _swipeDevice)
        {
            // 別のタッチパッドの指を、いま動かしている指に混ぜない
            if (_swipe.IsTracking) return;
            _swipeDevice = device;
            _swipe = new SwipeRecognizer(_swipe.Fingers);
        }
        PublishSwipe(_swipe.Process(frame));
    }

    private void WatchSwipe()
    {
        if (_swipe is null) return;
        var now = TouchpadRawInput.NowMs();
        // 権限の高いアプリが前面に出ると、指を離した報告も届かなくなる。待たずに画面を返す
        var cutOff = _swipe.SilentMs(now) >= SwipeCutOffMs && IsForegroundOutOfReach();
        PublishSwipe(cutOff ? _swipe.Cancel() : _swipe.Tick(now));
    }

    private bool IsForegroundOutOfReach()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == 0) return false;
        NativeMethods.GetWindowThreadProcessId(fg, out var pid);
        return pid != 0 && !_processAccess.CanManage((int)pid);
    }

    private void PublishSwipe(SwipeUpdate update)
    {
        if (update.Phase == SwipePhase.Begin) SetInterval(TimerSwipeWatch, SwipeWatchMs, WatchSwipe);
        else if (update.Phase is SwipePhase.End or SwipePhase.Cancel) Cancel(TimerSwipeWatch);
        if (update.Phase != SwipePhase.None) OnTouchpadSwipe?.Invoke(update);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (msg == NativeMethods.WM_INPUT)
            {
                _touchpad.OnInput(lParam);
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
            }

            if (msg == NativeMethods.WM_INPUT_DEVICE_CHANGE)
            {
                if (wParam == NativeMethods.GIDC_REMOVAL)
                {
                    _touchpad.OnDeviceRemoved(lParam);
                    if (lParam == _swipeDevice) PublishSwipe(_swipe?.Cancel() ?? default);
                }
                return 0;
            }

            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                _trayAdded = false;
                _trayPid = 0;
                AddOrUpdateTrayIcon(add: true);
                RefreshTaskbarRects();
                return 0;
            }

            if (msg == NativeMethods.WM_APP_TASKBAR_MOUSE)
            {
                ProcessTaskbarMouseEvents();
                return 0;
            }

            if (msg == NativeMethods.WM_APP_INVOKE)
            {
                while (_uiActions.TryDequeue(out var act))
                {
                    act();
                }
                return 0;
            }

            if (msg == NativeMethods.WM_HOTKEY)
            {
                if (_menuOpen) return 0;
                if (_flyout.IsVisible) _flyout.Hide();
                OnHotkey?.Invoke((int)wParam);
                return 0;
            }

            if (msg == NativeMethods.WM_TIMER)
            {
                if (_timerNamesById.TryGetValue(wParam, out var name) && _timersByName.TryGetValue(name, out var entry))
                {
                    if (!entry.Repeat)
                    {
                        _timersByName.Remove(name);
                        _timerNamesById.Remove(wParam);
                        NativeMethods.KillTimer(_hwnd, wParam);
                    }
                    entry.Callback();
                }
                return 0;
            }

            if (msg == NativeMethods.WM_TRAYICON)
            {
                if (_menuOpen) return 0;
                var ev = (uint)((long)lParam & 0xFFFF);
                if (ev == NativeMethods.WM_RBUTTONUP || ev == NativeMethods.WM_CONTEXTMENU)
                {
                    ShowTrayMenu();
                }
                else if (ev == NativeMethods.WM_LBUTTONUP)
                {
                    if (_flyout.IsVisible) _flyout.Hide();
                    OnOpenOverview?.Invoke();
                }
                return 0;
            }

            if (msg == NativeMethods.WM_DISPLAYCHANGE)
            {
                _monitors.InvalidateStableIds();
                RefreshTaskbarRects();
                OnDisplayChange?.Invoke();
                return 0;
            }

            if (msg == NativeMethods.WM_POWERBROADCAST)
            {
                var evt = (uint)wParam;
                if (evt is NativeMethods.PBT_APMRESUMEAUTOMATIC or NativeMethods.PBT_APMRESUMESUSPEND)
                {
                    OnPowerResume?.Invoke();
                }
                return 1;
            }

            if (msg == NativeMethods.WM_QUERYENDSESSION)
            {
                var isAppUpdate = ((ulong)lParam & NativeMethods.ENDSESSION_CLOSEAPP) != 0;
                if (isAppUpdate)
                {
                    // Store / Restart Manager からの事前問い合わせ: 非破壊でスペース記憶だけ保存し、終了確定は WM_ENDSESSION で行う
                    try { OnQueryAppUpdateEndSession?.Invoke(); } catch { }
                }
                return 1;
            }

            if (msg == NativeMethods.WM_ENDSESSION)
            {
                if (wParam != 0)
                {
                    _quitRequested = true;
                    var isAppUpdate = ((ulong)lParam & NativeMethods.ENDSESSION_CLOSEAPP) != 0;
                    try { OnEndSession?.Invoke(isAppUpdate); } catch { }
                    NativeMethods.PostQuitMessage(0);
                }
                else
                {
                    try { OnEndSessionCanceled?.Invoke(); } catch { }
                }
                return 0;
            }

            if (msg == NativeMethods.WM_SHUTDOWN_SIGNAL)
            {
                OnQuitRequested?.Invoke(true);
                return 0;
            }

            if (msg == NativeMethods.WM_SHOW_SETTINGS_SIGNAL)
            {
                OnOpenSettings?.Invoke();
                return 0;
            }

            if (msg == NativeMethods.WM_CLOSE)
            {
                // MSI の util:CloseApplication 等から外部 WM_CLOSE が届いた場合も安全終了（全ウィンドウ復元＆レイアウト保存）を確実に実行
                if (!_quitRequested)
                {
                    _quitRequested = true;
                    try { OnQuitRequested?.Invoke(false); } catch { }
                }
                CleanupWindowResources();
                NativeMethods.DestroyWindow(hwnd);
                return 0;
            }

            if (msg == NativeMethods.WM_DESTROY)
            {
                CleanupWindowResources();
                _hwnd = 0;
                NativeMethods.PostQuitMessage(0);
                return 0;
            }

            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            RecordCallbackException(ex);
            return msg == NativeMethods.WM_QUERYENDSESSION ? 1 : 0;
        }
    }

    private void CleanupWindowResources()
    {
        if (_suspendResumeHandle != 0)
        {
            try { NativeMethods.UnregisterSuspendResumeNotification(_suspendResumeHandle); } catch { }
            _suspendResumeHandle = 0;
        }
        _touchpad.Disable();
        StopMouseWatch();
        StopForegroundWatch();
        _windowControl.LockForeground(false);
        CancelAll();
        foreach (var id in _registeredHotkeys.ToList())
        {
            UnregisterHotkey(id);
        }
        if (_trayAdded && _hwnd != 0)
        {
            var nid = new NativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId,
            };
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref nid);
            _trayAdded = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { CleanupWindowResources(); } catch { }
        try { _settingsWindow.Dispose(); } catch { }
        try { _tutorial?.Dispose(); } catch { }
        try { _flyout.Dispose(); } catch { }
        try { _overview.Dispose(); } catch { }
        try { _slide.Dispose(); } catch { }
        try { _swipeStage?.Dispose(); } catch { }
        try { _hud.Dispose(); } catch { }
        try { _snapshotCache.Dispose(); } catch { }

        if (_customHicon != 0)
        {
            NativeMethods.DestroyIcon(_customHicon);
            _customHicon = 0;
        }

        if (_hwnd != 0)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        if (_classRegistered)
        {
            NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null));
            _classRegistered = false;
        }
    }
}
