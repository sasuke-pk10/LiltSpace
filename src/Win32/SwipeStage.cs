using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>
/// スワイプ中に、いまのスペースと左右のスペースを指の位置に合わせて動かして見せる表示。
/// 隣のスペースには最後に見えていた画面の記録を使う。DWM のライブ表示は絵より 1 コマ遅れて動き、重ねると二重に見えるので、記録がないときの代わりにだけ使う。
/// 実際のウィンドウは指を離して切り替えが決まってから、この表示の裏で入れ替える。入れ替えは他のアプリの応答を待つので、
/// その間も止まらないよう、描画は専用スレッドで行う。
/// 画像とサムネイルの用意と解放は UI スレッドが（切り替え先の撮り直しだけは描画スレッドが）、表示用ウィンドウの出し入れは描画スレッドだけが行い、
/// 共有する状態はすべて <see cref="_sync"/> で守る（別スレッドのウィンドウを直接隠すと、互いに待ち合って止まる）。
/// </summary>
internal sealed class SwipeStage : IDisposable
{
    /// <summary>動きが止まってからウィンドウの着地を待つ上限。</summary>
    private const double MaxLandingWaitMs = SlideCaptureGate.MaxWaitMs;
    /// <summary>ライブ表示の元画像は、ウィンドウの矩形より右と下が見えない枠のぶんだけ小さい。その差と見なす上限。</summary>
    private const int MaxInvisibleBorder = 24;
    /// <summary>表示が画面に出るまで待つ上限。</summary>
    private const int CoverWaitMs = 150;

    private enum Mode
    {
        Idle,
        /// <summary>指がつかんでいる。</summary>
        Held,
        /// <summary>切り替えが決まり、ウィンドウの入れ替えが済むのを待っている。</summary>
        Switching,
        /// <summary>落ち着くのを待って、表示を外す。</summary>
        Settling,
    }

    private sealed class Face
    {
        public int SpaceId;
        public nint Dc, Bitmap, OldBitmap;
        /// <summary>代わりの絵なので、切り替え先のウィンドウが出そろったら撮り直す。</summary>
        public bool Provisional;
        /// <summary>奥から順。</summary>
        public readonly List<(nint Thumb, LayoutRect Dest, int SourceWidth, int SourceHeight)> Thumbs = [];
    }

    private readonly SpaceSnapshotCache _cache;
    private readonly Action<Action> _post;
    private readonly NativeMethods.WndProc _wndProc;
    private readonly string _className;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _covered = new(false);
    private readonly object _sync = new();

    // --- 以下は _sync で守る ---
    private readonly SwipeCamera _camera = new();
    private readonly Dictionary<int, Face> _faces = [];
    private Mode _mode;
    private string _monitorId = "";
    private PixelRect _workArea;
    private int _gap;
    private bool _shown;
    private bool _redraw;
    private int _shownX;
    private SlideLanding? _landing;
    private SlideCaptureGate? _landingGate;
    private double? _restingSinceMs;
    private double _landingStartedMs;
    private Action? _onFinished;
    private int _generation;

    private volatile nint _hwnd;
    /// <summary>この表示が画面の撮影に写り込まないか。</summary>
    private bool _hiddenFromCapture;
    private volatile bool _closing;
    /// <summary>描画スレッドだけが使う。</summary>
    private bool _windowVisible;

    /// <param name="post">処理を UI スレッドへ回す。</param>
    public SwipeStage(SpaceSnapshotCache cache, Action<Action> post)
    {
        _cache = cache;
        _post = post;
        _wndProc = WndProc;
        _className = $"LiltSpace.Swipe.{GetHashCode():x}";
        _thread = new Thread(Run) { IsBackground = true, Name = "LiltSpace.SwipeStage" };
        _thread.Start();
        _ready.Wait(1000);
    }

    public bool IsActive
    {
        get { lock (_sync) return _mode != Mode.Idle; }
    }

    private static double NowMs() => TouchpadRawInput.NowMs();

    // --- UI スレッドから呼ぶ操作 ---

    /// <summary>
    /// 切り替えた先へ落ち着くまでの間か。切り替え先のウィンドウが出そろっていないことも、
    /// 隠したウィンドウが薄れて消える途中のこともあるので、この間の画面は記録に残せない。
    /// </summary>
    public bool IsLandingOn(string monitorId)
    {
        lock (_sync) return _mode is Mode.Held or Mode.Settling && _landing is not null && _monitorId == monitorId;
    }

    /// <param name="liveWindows">隠れているウィンドウの今の内容を映せるか。隠し方が「タスクバーからも隠す」なら映せない。</param>
    /// <param name="interruptsSlide">キーでの切り替えの動きに割り込んだか。いまのスペースのウィンドウが出そろっていないかもしれない。</param>
    /// <param name="onFinished">割り込んだ動きが、終わったあとに行うはずだった処理。切り替えずに終わったら代わりに行う。</param>
    public bool Begin(SwipeScene scene, double startedMs, double travelMm, bool liveWindows, bool interruptsSlide, Action? onFinished)
    {
        if (_hwnd == 0 || scene.Monitor.WorkArea.Width <= 0 || scene.Monitor.WorkArea.Height <= 0) return false;

        // 前のスワイプがまだ動いていれば、見えている面をそのまま使い、その位置からつかみ直す
        var reusable = new Dictionary<int, Face>();
        lock (_sync)
        {
            if (_mode == Mode.Settling && _monitorId == scene.Monitor.Id && _workArea == scene.Monitor.WorkArea &&
                _faces.TryGetValue(0, out var shown) && shown.SpaceId == scene.Current.SpaceId)
            {
                foreach (var face in _faces.Values) reusable[face.SpaceId] = face;
            }
        }
        if (reusable.Count == 0) Cancel();

        var current = reusable.GetValueOrDefault(scene.Current.SpaceId) ?? CaptureCurrent(scene, interruptsSlide);
        if (current is null) return false;
        var left = scene.Left is null ? null : reusable.GetValueOrDefault(scene.Left.SpaceId) ?? BuildHidden(scene.Left, scene.Monitor, liveWindows);
        var right = scene.Right is null ? null : reusable.GetValueOrDefault(scene.Right.SpaceId) ?? BuildHidden(scene.Right, scene.Monitor, liveWindows);
        if ((scene.Left is not null && left is null) || (scene.Right is not null && right is null))
        {
            // 隣があるのに端のように見せるより、通常の切り替えに任せる
            Cancel();
            foreach (var face in new[] { current, left, right })
            {
                if (face is not null) Free(face);
            }
            return false;
        }

        lock (_sync)
        {
            foreach (var old in _faces.Values)
            {
                if (old != current && old != left && old != right) Free(old);
            }
            _faces.Clear();
            _faces[0] = current;
            if (left is not null) _faces[-1] = left;
            if (right is not null) _faces[1] = right;
            _monitorId = scene.Monitor.Id;
            _workArea = scene.Monitor.WorkArea;
            _gap = SpaceGutter.Width(Math.Clamp(scene.Monitor.DpiScale, 0.75, 3.0));
            _camera.Grab(startedMs, NowMs(), travelMm, left is not null, right is not null);
            _restingSinceMs = null;
            _onFinished = onFinished ?? _onFinished;
            _redraw = true;
            _mode = Mode.Held;
        }
        NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_SWIPE_WAKE, 0, 0);
        return true;
    }

    public void Drag(double offsetMm, double timeMs)
    {
        lock (_sync)
        {
            if (_mode == Mode.Held) _camera.Drag(offsetMm, timeMs, NowMs());
        }
    }

    /// <summary>指を離す。返すのは行き先の枠。0 以外なら、実際のウィンドウを隠しきれる状態になってから返る。</summary>
    public int Release(double offsetMm, double velocityMmPerSec)
    {
        int slot;
        lock (_sync)
        {
            if (_mode != Mode.Held) return 0;
            slot = _camera.Release(offsetMm, velocityMmPerSec, NowMs());
            _mode = slot == 0 ? Mode.Settling : Mode.Switching;
        }
        if (slot != 0) _covered.Wait(CoverWaitMs);
        return slot;
    }

    public void Land(int slot, SlideLanding? landing, Action? onFinished)
    {
        lock (_sync)
        {
            if (_mode != Mode.Switching) return;
            _camera.Rebase(slot);
            var moved = _faces.ToDictionary(f => f.Key - slot, f => f.Value);
            _faces.Clear();
            foreach (var (key, face) in moved) _faces[key] = face;
            _landing = landing;
            _landingGate = landing is null ? null : new SlideCaptureGate(
                landing.WindowHandles.Count == 0 ? Win32SlideTransition.EmptyCaptureSettleMs : Win32SlideTransition.CaptureSettleMs, landing.RestoresMinimized);
            _landingStartedMs = NowMs();
            _onFinished = onFinished;
            _redraw = true;
            _mode = Mode.Settling;
        }
    }

    public void Return()
    {
        lock (_sync)
        {
            if (_mode is Mode.Idle or Mode.Settling) return;
            _camera.Return(NowMs());
            _mode = Mode.Settling;
        }
    }

    /// <summary>すぐに表示を外す。</summary>
    public void Cancel()
    {
        lock (_sync)
        {
            Stop();
            _onFinished = null;
            FreeFaces();
        }
    }

    // --- 面の用意（UI スレッド）---

    /// <param name="interruptsSlide">着地の途中かもしれないので、記録があればそれを使い、撮った画面は記録に残さない。</param>
    private Face? CaptureCurrent(SwipeScene scene, bool interruptsSlide)
    {
        var wa = scene.Monitor.WorkArea;
        var face = CreateFace(scene.Current.SpaceId, wa);
        if (face is null) return null;
        var recorded = interruptsSlide ? _cache.GetFreshFullDc(face.SpaceId, scene.Monitor.Id, wa, scene.Current.WindowHandles) : 0;
        if (recorded != 0 && NativeMethods.BitBlt(face.Dc, 0, 0, wa.Width, wa.Height, recorded, 0, 0, NativeMethods.SRCCOPY)) return face;
        if (!CaptureScreen(face.Dc, wa))
        {
            Free(face);
            return null;
        }
        if (!interruptsSlide) _cache.StoreFromDc(face.SpaceId, scene.Monitor.Id, wa, scene.Current.WindowHandles, face.Dc, 0, 0, storeFull: true);
        return face;
    }

    private static bool CaptureScreen(nint dc, PixelRect wa)
    {
        var screen = NativeMethods.GetDC(0);
        if (screen == 0) return false;
        try { return NativeMethods.BitBlt(dc, 0, 0, wa.Width, wa.Height, screen, wa.Left, wa.Top, NativeMethods.SRCCOPY); }
        finally { NativeMethods.ReleaseDC(0, screen); }
    }

    /// <summary>
    /// 隠れているスペースの面。最後に見えていた画面の記録を使う。
    /// 記録がない、またはウィンドウの顔ぶれが変わっていたら、代わりにデスクトップと各ウィンドウの今の内容を映す。
    /// </summary>
    private Face? BuildHidden(SwipeFace content, MonitorInfo monitor, bool liveWindows)
    {
        var wa = monitor.WorkArea;
        var face = CreateFace(content.SpaceId, wa);
        if (face is null) return null;

        var recorded = _cache.GetFreshFullDc(content.SpaceId, monitor.Id, wa, content.WindowHandles);
        if (recorded != 0)
        {
            NativeMethods.BitBlt(face.Dc, 0, 0, wa.Width, wa.Height, recorded, 0, 0, NativeMethods.SRCCOPY);
            return face;
        }

        face.Provisional = true;
        NativeMethods.PatBlt(face.Dc, 0, 0, wa.Width, wa.Height, NativeMethods.BLACKNESS);
        AddDesktop(face, wa);
        if (!liveWindows) return face;

        foreach (var (hwnd, rect) in BackToFront(content.Windows))
        {
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) continue;
            AddThumbnail(face, hwnd, new LayoutRect(rect.Left - wa.Left, rect.Top - wa.Top, rect.Width, rect.Height));
        }
        return face;
    }

    private void AddDesktop(Face face, PixelRect wa)
    {
        var desktop = NativeMethods.GetShellWindow();
        if (desktop == 0 || !NativeMethods.GetWindowRect(desktop, out var r)) return;
        AddThumbnail(face, desktop, new LayoutRect(r.Left - wa.Left, r.Top - wa.Top, r.Right - r.Left, r.Bottom - r.Top));
    }

    private void AddThumbnail(Face face, nint hwnd, LayoutRect dest)
    {
        if (NativeMethods.DwmRegisterThumbnail(_hwnd, hwnd, out var thumb) != 0 || thumb == 0) return;
        var size = NativeMethods.DwmQueryThumbnailSourceSize(thumb, out var s) == 0 ? s : default;
        var (missingW, missingH) = (dest.Width - size.cx, dest.Height - size.cy);
        if (missingW is >= 0 and <= MaxInvisibleBorder && missingH is >= 0 and <= MaxInvisibleBorder)
        {
            dest = dest with { Width = size.cx, Height = size.cy };
        }
        face.Thumbs.Add((thumb, dest, size.cx, size.cy));
    }

    /// <summary>実際の重なり順で、奥から手前へ並べる。切り替えると前面に出るウィンドウ（先頭）は最後にする。</summary>
    private static List<(nint Hwnd, PixelRect Rect)> BackToFront(IReadOnlyList<(long Hwnd, PixelRect Rect)> windows)
    {
        var depth = new Dictionary<nint, int>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            depth[hwnd] = depth.Count;
            return true;
        }, 0);
        return windows
            .Select((w, i) => (Hwnd: (nint)w.Hwnd, w.Rect, Depth: i == 0 ? -1 : depth.GetValueOrDefault((nint)w.Hwnd, int.MaxValue)))
            .OrderByDescending(w => w.Depth)
            .Select(w => (w.Hwnd, w.Rect))
            .ToList();
    }

    private static Face? CreateFace(int spaceId, PixelRect wa)
    {
        var screen = NativeMethods.GetDC(0);
        if (screen == 0) return null;
        try
        {
            var dc = NativeMethods.CreateCompatibleDC(screen);
            if (dc == 0) return null;
            var bitmap = NativeMethods.CreateCompatibleBitmap(screen, wa.Width, wa.Height);
            if (bitmap == 0)
            {
                NativeMethods.DeleteDC(dc);
                return null;
            }
            return new Face { SpaceId = spaceId, Dc = dc, Bitmap = bitmap, OldBitmap = NativeMethods.SelectObject(dc, bitmap) };
        }
        finally
        {
            NativeMethods.ReleaseDC(0, screen);
        }
    }

    private void FreeFaces()
    {
        foreach (var face in _faces.Values) Free(face);
        _faces.Clear();
    }

    private static void Free(Face face)
    {
        foreach (var t in face.Thumbs) NativeMethods.DwmUnregisterThumbnail(t.Thumb);
        face.Thumbs.Clear();
        if (face.Dc == 0) return;
        NativeMethods.SelectObject(face.Dc, face.OldBitmap);
        NativeMethods.DeleteObject(face.Bitmap);
        NativeMethods.DeleteDC(face.Dc);
        face.Dc = 0;
    }

    // --- 描画スレッド ---

    private void Run()
    {
        CreateWindow();
        _ready.Set();
        if (_hwnd == 0) return;
        while (!_closing)
        {
            if (!IsActive && !_windowVisible)
            {
                // 合図か、Windows からの知らせが来るまで眠る
                if (NativeMethods.GetMessageW(out var first, 0, 0, 0) <= 0) break;
                NativeMethods.DispatchMessageW(ref first);
                continue;
            }
            while (NativeMethods.PeekMessageW(out var msg, 0, 0, 0, NativeMethods.PM_REMOVE)) NativeMethods.DispatchMessageW(ref msg);
            if (NativeMethods.DwmFlush() != 0) Thread.Sleep(8);
            Frame();
        }
        NativeMethods.DestroyWindow(_hwnd);
        NativeMethods.UnregisterClassW(_className, NativeMethods.GetModuleHandleW(null));
    }

    private void CreateWindow()
    {
        var hinst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hinst,
            lpszClassName = _className,
        };
        if (NativeMethods.RegisterClassExW(ref wc) == 0) return;
        const uint ex = NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE;
        _hwnd = NativeMethods.CreateWindowExW(ex, _className, "LiltSpace Swipe", NativeMethods.WS_POPUP, -10000, -10000, 100, 100, 0, 0, hinst, 0);
        if (_hwnd != 0) _hiddenFromCapture = NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        FrontCard.StayBehind(msg, lParam);
        if (msg == NativeMethods.WM_ERASEBKGND) return 1;
        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void Frame()
    {
        lock (_sync)
        {
            if (_mode == Mode.Idle)
            {
                if (_windowVisible) NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
                _windowVisible = false;
                return;
            }
            // 前のフレームで描いた内容が、いま画面に出た
            if (_shown) _covered.Set();

            var now = NowMs();
            var camera = _camera.At(now);
            if (!_shown)
            {
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, _workArea.Left, _workArea.Top, _workArea.Width, _workArea.Height,
                    NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
                _windowVisible = true;
                _shown = true;
                _redraw = true;
            }
            if (_mode == Mode.Settling)
            {
                var landed = HasLanded(now);
                if (landed) RetakeProvisional();
                if (_camera.IsSettled(now))
                {
                    _restingSinceMs ??= now;
                    if (landed || now - _restingSinceMs >= MaxLandingWaitMs)
                    {
                        if (!landed) ReportNotLanded();
                        Finish();
                        return;
                    }
                }
            }
            Draw(camera);
        }
    }

    /// <summary>代わりの絵で見せていた切り替え先を、出そろった本物の画面に差し替える。</summary>
    private void RetakeProvisional()
    {
        if (!_hiddenFromCapture || !_faces.TryGetValue(0, out var face) || !face.Provisional) return;
        face.Provisional = false;
        if (!CaptureScreen(face.Dc, _workArea)) return;
        foreach (var t in face.Thumbs) NativeMethods.DwmUnregisterThumbnail(t.Thumb);
        face.Thumbs.Clear();
        _redraw = true;
    }

    private void Draw(double camera)
    {
        var travel = _workArea.Width + _gap;
        var x = (int)Math.Round(-camera * travel);
        if (x == _shownX && !_redraw) return;
        _shownX = x;
        _redraw = false;

        var (w, h) = (_workArea.Width, _workArea.Height);
        var hdc = NativeMethods.GetDC(_hwnd);
        if (hdc == 0) return;
        try
        {
            // 重ね塗りをすると合成の途中が見えることがあるので、どの画素も 1 回だけ塗る
            for (var slot = -2; slot <= 2; slot++)
            {
                var left = x + slot * travel;
                Fill(hdc, left + w, left + travel, h);
                if (left >= w || left + w <= 0) continue;
                if (_faces.TryGetValue(slot, out var face)) NativeMethods.BitBlt(hdc, left, 0, w, h, face.Dc, 0, 0, NativeMethods.SRCCOPY);
                else Fill(hdc, left, left + w, h);
            }
            NativeMethods.GdiFlush();
        }
        finally
        {
            NativeMethods.ReleaseDC(_hwnd, hdc);
        }

        foreach (var (slot, face) in _faces)
        {
            var left = x + slot * travel;
            // 隣の面へはみ出さないよう、面の見えている範囲だけに映す
            var visible = new LayoutRect(Math.Max(0, left), 0, Math.Min(w, left + w) - Math.Max(0, left), h);
            foreach (var t in face.Thumbs)
            {
                Win32MonitorOverviewOverlay.PlaceClippedThumbnail(t.Thumb, new LayoutRect(t.Dest.X + left, t.Dest.Y, t.Dest.Width, t.Dest.Height), t.SourceWidth, t.SourceHeight, visible);
            }
        }
    }

    private void Fill(nint hdc, int left, int right, int height)
    {
        left = Math.Max(left, 0);
        right = Math.Min(right, _workArea.Width);
        if (right > left) NativeMethods.PatBlt(hdc, left, 0, right - left, height, NativeMethods.BLACKNESS);
    }

    /// <summary>切り替え先のウィンドウがすべて画面に出て、描き終わる時間も取れたか。</summary>
    private bool HasLanded(double now) =>
        _landing is null || _landingGate is null || _landingGate.IsSettled(now - _landingStartedMs, !NotLanded(_landing).Any());

    private IEnumerable<long> NotLanded(SlideLanding landing)
    {
        var center = new NativeMethods.POINT(_workArea.Left + _workArea.Width / 2, _workArea.Top + _workArea.Height / 2);
        var monitor = NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONULL);
        return landing.WindowHandles.Where(h => !Win32SlideTransition.HasLanded((nint)h, monitor));
    }

    private void ReportNotLanded()
    {
        if (_landing is not { OnTimedOut: { } report } landing) return;
        var notLanded = NotLanded(landing).ToList();
        _post(() => report(notLanded));
    }

    private void Finish()
    {
        Stop();
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        _windowVisible = false;
        var generation = _generation;
        _post(() =>
        {
            Action? done;
            lock (_sync)
            {
                if (_generation != generation || _mode != Mode.Idle) return;
                FreeFaces();
                done = _onFinished;
                _onFinished = null;
            }
            done?.Invoke();
        });
    }

    private void Stop()
    {
        _mode = Mode.Idle;
        _landing = null;
        _landingGate = null;
        _restingSinceMs = null;
        _shown = false;
        _covered.Reset();
        _generation++;
    }

    public void Dispose()
    {
        Cancel();
        _closing = true;
        if (_hwnd != 0) NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_SWIPE_WAKE, 0, 0);
        _thread.Join(1000);
        lock (_sync) FreeFaces();
    }
}
