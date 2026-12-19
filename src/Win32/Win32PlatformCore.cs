using System.Diagnostics;
using System.Runtime.InteropServices;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Win32;

public sealed unsafe class Win32ProcessAccess
{
    private const double CacheTtlSeconds = 3.0;
    private const int MaxCacheEntries = 256;
    private readonly Dictionary<int, (bool Allowed, long ExpireTicks)> _cache = [];
    public bool IsCurrentProcessElevated { get; }

    public Win32ProcessAccess()
    {
        IsCurrentProcessElevated = QueryIsElevated(NativeMethods.GetCurrentProcess()) == true;
    }

    public bool CanManage(int processId)
    {
        if (processId <= 0) return false;
        if (IsCurrentProcessElevated) return true;

        var now = Stopwatch.GetTimestamp();
        if (_cache.TryGetValue(processId, out var entry) && now < entry.ExpireTicks)
        {
            return entry.Allowed;
        }

        var hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (hProc == 0)
        {
            // 終了直後などの一時失敗はネガティブキャッシュせず、明確な権限拒否 (ERROR_ACCESS_DENIED) のみキャッシュする
            if (Marshal.GetLastWin32Error() != NativeMethods.ERROR_ACCESS_DENIED)
            {
                return false;
            }
            Cache(processId, false, now);
            return false;
        }
        try
        {
            var elevated = QueryIsElevated(hProc);
            var allowed = elevated == false;
            Cache(processId, allowed, now);
            return allowed;
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    private void Cache(int pid, bool allowed, long now)
    {
        if (_cache.Count >= MaxCacheEntries)
        {
            foreach (var k in _cache.Where(kv => now >= kv.Value.ExpireTicks).Select(kv => kv.Key).ToList())
            {
                _cache.Remove(k);
            }
            if (_cache.Count >= MaxCacheEntries) _cache.Clear();
        }
        _cache[pid] = (allowed, now + (long)(CacheTtlSeconds * Stopwatch.Frequency));
    }

    private static bool? QueryIsElevated(nint processHandle)
    {
        if (!NativeMethods.OpenProcessToken(processHandle, NativeMethods.TOKEN_QUERY, out var token) || token == 0)
        {
            return null;
        }
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_ELEVATION_CLASS, out uint elevated, sizeof(uint), out _))
            {
                return null;
            }
            return elevated != 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    /// <summary>現在の Windows ログオンセッション固有の AuthenticationId LUID を取得する。</summary>
    public static string? GetCurrentLogonLuid()
    {
        try
        {
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_QUERY, out var token) || token == 0)
            {
                return null;
            }
            try
            {
                var size = (uint)Marshal.SizeOf<NativeMethods.TOKEN_STATISTICS>();
                if (!NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_STATISTICS_CLASS, out NativeMethods.TOKEN_STATISTICS stats, size, out _))
                {
                    return null;
                }
                return $"{stats.AuthenticationId.HighPart:x8}:{stats.AuthenticationId.LowPart:x8}";
            }
            finally
            {
                NativeMethods.CloseHandle(token);
            }
        }
        catch
        {
            return null;
        }
    }
}

public sealed unsafe class Win32Monitors
{
    private Dictionary<string, string>? _stableIds;

    /// <summary>モニター構成が変わったら安定 ID の対応表を作り直す。</summary>
    public void InvalidateStableIds() => _stableIds = null;

    public IReadOnlyList<MonitorInfo> GetAll()
    {
        var list = new List<MonitorInfo>();
        NativeMethods.EnumDisplayMonitors(0, 0, (hMon, _, ref _, _) =>
        {
            var info = Describe(hMon);
            if (info is not null) list.Add(info);
            return true;
        }, 0);
        return list;
    }

    public MonitorInfo? FromCursor()
    {
        if (!NativeMethods.GetCursorPos(out var pt)) return null;
        var hMon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return hMon == 0 ? null : Describe(hMon);
    }

    public MonitorInfo? FromWindow(long hwnd)
    {
        if (hwnd <= 0) return null;
        var hMon = NativeMethods.MonitorFromWindow((nint)hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return hMon == 0 ? null : Describe(hMon);
    }

    private MonitorInfo? Describe(nint hMonitor)
    {
        var info = new NativeMethods.MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFOEXW>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref info)) return null;
        var dpiScale = 1.0;
        try
        {
            if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX >= 72)
            {
                dpiScale = Math.Clamp(dpiX / 96.0, 0.75, 4.0);
            }
        }
        catch { }

        var device = info.szDevice ?? "";
        return new MonitorInfo(
            device,
            new PixelRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
            new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom),
            IsPrimary: (info.dwFlags & 1) != 0,
            DpiScale: dpiScale,
            StableId: ResolveStableId(device));
    }

    private string? ResolveStableId(string device)
    {
        if (string.IsNullOrEmpty(device)) return null;
        _stableIds ??= QueryStableIds();
        if (_stableIds.TryGetValue(device, out var id)) return id.Length == 0 ? null : id;
        var fallback = QueryInterfaceName(device);
        _stableIds[device] = fallback ?? "";
        return fallback;
    }

    /// <summary>QueryDisplayConfig で GDI デバイス名（\\.\DISPLAYn）→ モニターのデバイスパスの対応を作る。</summary>
    private static Dictionary<string, string> QueryStableIds()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (NativeMethods.GetDisplayConfigBufferSizes(NativeMethods.QDC_ONLY_ACTIVE_PATHS, out var pathCount, out var modeCount) != 0 || pathCount == 0)
            {
                return map;
            }
            var paths = new NativeMethods.DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new NativeMethods.DISPLAYCONFIG_MODE_INFO[Math.Max(1u, modeCount)];
            fixed (NativeMethods.DISPLAYCONFIG_PATH_INFO* pPaths = paths)
            fixed (NativeMethods.DISPLAYCONFIG_MODE_INFO* pModes = modes)
            {
                if (NativeMethods.QueryDisplayConfig(NativeMethods.QDC_ONLY_ACTIVE_PATHS, ref pathCount, pPaths, ref modeCount, pModes, 0) != 0)
                {
                    return map;
                }
            }
            for (var i = 0; i < pathCount; i++)
            {
                var path = paths[i];
                var source = new NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                source.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                source.header.size = (uint)sizeof(NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME);
                source.header.adapterId = path.sourceInfo.adapterId;
                source.header.id = path.sourceInfo.id;
                if (NativeMethods.DisplayConfigGetDeviceInfo(&source.header) != 0) continue;

                var target = new NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME();
                target.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                target.header.size = (uint)sizeof(NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME);
                target.header.adapterId = path.targetInfo.adapterId;
                target.header.id = path.targetInfo.id;
                if (NativeMethods.DisplayConfigGetDeviceInfo(&target.header) != 0) continue;

                var gdiName = new string(source.viewGdiDeviceName);
                var devicePath = new string(target.monitorDevicePath);
                if (!string.IsNullOrEmpty(gdiName) && !string.IsNullOrEmpty(devicePath))
                {
                    map.TryAdd(gdiName, devicePath.ToLowerInvariant());
                }
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
        return map;
    }

    /// <summary>QueryDisplayConfig で取れないときの予備: 接続中モニターのデバイスインターフェイス名。</summary>
    private static string? QueryInterfaceName(string device)
    {
        try
        {
            var dd = new NativeMethods.DISPLAY_DEVICEW { cb = (uint)sizeof(NativeMethods.DISPLAY_DEVICEW) };
            for (uint i = 0; NativeMethods.EnumDisplayDevicesW(device, i, &dd, NativeMethods.EDD_GET_DEVICE_INTERFACE_NAME); i++)
            {
                var id = new string(dd.DeviceID);
                if ((dd.StateFlags & NativeMethods.DISPLAY_DEVICE_ACTIVE) != 0 && !string.IsNullOrEmpty(id))
                {
                    return id.ToLowerInvariant();
                }
                dd = new NativeMethods.DISPLAY_DEVICEW { cb = (uint)sizeof(NativeMethods.DISPLAY_DEVICEW) };
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
        return null;
    }
}

public sealed unsafe class Win32WindowEnumerator(Win32Monitors monitors, Win32ProcessAccess access)
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow",
        "TaskListThumbnailWnd",
    };

    private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Code"] = "VS Code",
        ["msedge"] = "Edge",
        ["chrome"] = "Chrome",
        ["firefox"] = "Firefox",
        ["WindowsTerminal"] = "Terminal",
        ["explorer"] = "エクスプローラー",
        ["notepad"] = "メモ帳",
        ["slack"] = "Slack",
        ["Teams"] = "Teams",
        ["ms-teams"] = "Teams",
        ["EXCEL"] = "Excel",
        ["WINWORD"] = "Word",
        ["POWERPNT"] = "PowerPoint",
        ["OUTLOOK"] = "Outlook",
        ["olk"] = "Outlook",
        ["powershell"] = "PowerShell",
        ["pwsh"] = "PowerShell",
        ["cmd"] = "Command Prompt",
        ["applicationframehost"] = "Windows App",
    };

    public IReadOnlyList<VisibleWindow> GetManageable(int ownPid, List<WindowRef> skipped, Func<WindowRef, bool>? isParked = null)
    {
        var result = new List<VisibleWindow>();
        var accessCache = new Dictionary<int, bool>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != 0) return true;

            var style = (uint)NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_STYLE);
            if ((style & NativeMethods.WS_CHILD) != 0) return true;

            var exStyle = (uint)NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0 && (exStyle & NativeMethods.WS_EX_APPWINDOW) == 0) return true;
            if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0 && (exStyle & NativeMethods.WS_EX_APPWINDOW) == 0) return true;

            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out var cloaked, sizeof(uint)) == 0 && cloaked != 0)
            {
                return true;
            }
            if (NativeMethods.GetWindowTextLengthW(hwnd) <= 0) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || (int)pid == ownPid) return true;

            var cls = GetClassName(hwnd);
            if (cls.Length == 0 || IgnoredClasses.Contains(cls)) return true;

            var wref = new WindowRef((long)hwnd, (int)pid, cls);
            if (!accessCache.TryGetValue((int)pid, out var canManage))
            {
                canManage = access.CanManage((int)pid);
                accessCache[(int)pid] = canManage;
            }
            if (!canManage)
            {
                skipped.Add(wref);
                return true;
            }

            var mon = monitors.FromWindow((long)hwnd);
            if (mon is null) return true;
            var isMinimized = NativeMethods.IsIconic(hwnd);
            var parked = isParked?.Invoke(wref) == true;
            result.Add(new VisibleWindow(wref, mon.Id, isMinimized, parked));
            return true;
        }, 0);
        return result;
    }

    public bool IsSameWindowAlive(WindowRef window)
    {
        if (window.Handle <= 0) return false;
        var hwnd = (nint)window.Handle;
        if (!NativeMethods.IsWindow(hwnd)) return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if ((int)pid != window.ProcessId) return false;
        return string.Equals(GetClassName(hwnd), window.ClassName, StringComparison.Ordinal);
    }

    public string GetTitle(long handle)
    {
        if (handle <= 0) return "";
        var hwnd = (nint)handle;
        if (!NativeMethods.IsWindow(hwnd) || NativeMethods.IsHungAppWindow(hwnd)) return "";
        var len = NativeMethods.GetWindowTextLengthW(hwnd);
        if (len <= 0) return "";
        var cap = Math.Min(len + 1, 512);
        var buf = stackalloc char[cap];
        var copied = NativeMethods.GetWindowTextW(hwnd, buf, cap);
        return copied > 0 ? new string(buf, 0, copied) : "";
    }

    public string GetProcessDisplayName(int processId)
    {
        if (processId <= 0) return "";
        var hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (hProc == 0) return "";
        try
        {
            uint size = 512;
            var buf = stackalloc char[(int)size];
            if (!NativeMethods.QueryFullProcessImageNameW(hProc, 0, buf, ref size) || size == 0) return "";
            var fullPath = new string(buf, 0, (int)size);
            var stem = Path.GetFileNameWithoutExtension(fullPath);
            return FriendlyNames.TryGetValue(stem, out var friendly) ? friendly : stem;
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    public static string GetClassName(nint hwnd)
    {
        var buf = stackalloc char[256];
        var len = NativeMethods.GetClassNameW(hwnd, buf, 256);
        return len > 0 ? new string(buf, 0, len) : "";
    }
}

public sealed class Win32WindowControl(Win32WindowEnumerator enumerator, Win32ProcessAccess access)
{
    public PixelRect? GetWindowRect(long handle)
    {
        if (handle <= 0) return null;
        var hwnd = (nint)handle;
        if (!NativeMethods.IsWindow(hwnd)) return null;
        if (!NativeMethods.GetWindowRect(hwnd, out var r)) return null;
        return new PixelRect(r.Left, r.Top, r.Right, r.Bottom);
    }

    public PixelRect? GetWindowNormalRect(long handle)
    {
        if (handle <= 0) return null;
        var hwnd = (nint)handle;
        if (!NativeMethods.IsWindow(hwnd)) return null;
        if (NativeMethods.IsIconic(hwnd))
        {
            var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
            if (!NativeMethods.GetWindowPlacement(hwnd, ref wp)) return null;
            var r = new PixelRect(wp.rcNormalPosition.Left, wp.rcNormalPosition.Top, wp.rcNormalPosition.Right, wp.rcNormalPosition.Bottom);
            return r.Width > 0 && r.Height > 0 ? r : null;
        }
        return GetWindowRect(handle);
    }

    public bool IsMinimized(long handle) => handle > 0 && NativeMethods.IsIconic((nint)handle);

    public bool IsZoomed(long handle) => handle > 0 && NativeMethods.IsZoomed((nint)handle);

    public bool LockForeground(bool locked)
    {
        try
        {
            return NativeMethods.LockSetForegroundWindow(locked ? NativeMethods.LSFW_LOCK : NativeMethods.LSFW_UNLOCK);
        }
        catch
        {
            return false;
        }
    }

    public long Foreground() => (long)NativeMethods.GetForegroundWindow();

    public bool TryActivate(long handle, bool restoreMinimized = true, bool behindOverlay = false)
    {
        if (handle <= 0) return false;
        var hwnd = (nint)handle;
        if (!NativeMethods.IsWindow(hwnd)) return false;
        if (NativeMethods.IsIconic(hwnd))
        {
            if (!restoreMinimized) return false;
            NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_RESTORE);
            return NativeMethods.SetForegroundWindow(ActivationTarget(hwnd));
        }
        if (behindOverlay && !NativeMethods.IsWindowVisible(hwnd)) return false;

        // 操作不能な窓の代わりに前面化するダイアログにも、同じ除外を掛ける
        var target = ActivationTarget(hwnd);
        if (NativeMethods.IsHungAppWindow(target)) return false;
        if (behindOverlay)
        {
            // スライド背後の先行アクティブ化専用: SW_SHOWNA 未反映・応答なし・WS_EX_TOPMOST を除外
            var exStyle = (uint)NativeMethods.GetWindowLongW(target, NativeMethods.GWL_EXSTYLE);
            if ((exStyle & NativeMethods.WS_EX_TOPMOST) != 0) return false;
        }
        return NativeMethods.SetForegroundWindow(target);
    }

    /// <summary>
    /// モーダルなダイアログ待ちで入力を受け付けない窓は、タスクバーのクリックと同じくそのダイアログを前面にする。
    /// 操作できない窓を前面にすると、ダイアログを開いたまま戻ったときにキー入力がどこにも届かない。
    /// </summary>
    private static nint ActivationTarget(nint hwnd)
    {
        if (NativeMethods.IsWindowEnabled(hwnd)) return hwnd;
        var popup = NativeMethods.GetLastActivePopup(hwnd);
        if (popup != 0 && popup != hwnd && NativeMethods.IsWindowVisible(popup) && NativeMethods.IsWindowEnabled(popup))
        {
            return popup;
        }
        // 最小化から戻した直後などは持ち主自身が「最後に前面だった窓」になるので、手前にある操作可能な所有窓を探す
        var owned = FrontmostEnabledOwnedWindow(hwnd);
        if (owned != 0) return owned;
        // 持ち主のないダイアログで止まっている窓なら、同じスレッドの前面ダイアログを奪わない
        var fg = NativeMethods.GetForegroundWindow();
        if (fg != 0 && fg != hwnd && NativeMethods.IsWindowEnabled(fg) &&
            NativeMethods.GetWindowThreadProcessId(fg, out _) == NativeMethods.GetWindowThreadProcessId(hwnd, out _))
        {
            return fg;
        }
        return hwnd;
    }

    /// <summary>持ち主チェーンに <paramref name="owner"/> を含む、表示中で操作可能な窓のうち最も手前のもの。</summary>
    private static nint FrontmostEnabledOwnedWindow(nint owner)
    {
        nint found = 0;
        try
        {
            NativeMethods.EnumWindows((w, _) =>
            {
                if (w == owner || !NativeMethods.IsWindowVisible(w) || !NativeMethods.IsWindowEnabled(w)) return true;
                // ツールチップなど前面にならない窓は除く
                if (((uint)NativeMethods.GetWindowLongW(w, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_NOACTIVATE) != 0) return true;
                if (!OwnerChain(w).Contains(owner)) return true;
                found = w;
                return false;
            }, 0);
        }
        catch
        {
            return 0;
        }
        return found;
    }

    public static IReadOnlyList<long> OwnerChain(long hwnd)
    {
        var chain = new List<long>();
        if (hwnd <= 0) return chain;
        var cur = (nint)hwnd;
        for (var i = 0; i < 8; i++)
        {
            cur = NativeMethods.GetWindow(cur, NativeMethods.GW_OWNER);
            if (cur == 0 || chain.Contains(cur)) break;
            chain.Add(cur);
        }
        return chain;
    }

    public static (int x, int y, int w, int h) FitRectToWorkArea(PixelRect? current, PixelRect wa, PixelRect? saved)
    {
        var waW = Math.Max(1, wa.Width);
        var waH = Math.Max(1, wa.Height);

        if (saved is { Width: > 0, Height: > 0 })
        {
            var sw = Math.Min(saved.Value.Width, waW);
            var sh = Math.Min(saved.Value.Height, waH);
            var sx = Math.Clamp(saved.Value.Left, wa.Left, wa.Right - sw);
            var sy = Math.Clamp(saved.Value.Top, wa.Top, wa.Bottom - sh);
            return (sx, sy, sw, sh);
        }

        int w, h;
        if (current is { Width: > 0, Height: > 0 })
        {
            w = Math.Min(current.Value.Width, waW);
            h = Math.Min(current.Value.Height, waH);
        }
        else
        {
            w = waW >= 280 ? Math.Min(960, Math.Max(200, waW - 80)) : waW;
            h = waH >= 280 ? Math.Min(640, Math.Max(200, waH - 80)) : waH;
        }
        var x = wa.Left + Math.Max(0, (waW - w) / 2);
        var y = wa.Top + Math.Max(0, (waH - h) / 2);
        return (x, y, w, h);
    }

    public bool MoveWindowToMonitor(
        WindowRef window,
        MonitorInfo targetMonitor,
        PixelRect? savedRect = null,
        string? hideMode = null,
        bool? maximized = null)
    {
        if (!enumerator.IsSameWindowAlive(window)) return false;
        var hwnd = (nint)window.Handle;
        if (NativeMethods.IsHungAppWindow(hwnd) || !access.CanManage(window.ProcessId)) return false;

        var wa = targetMonitor.WorkArea;
        var isIconic = NativeMethods.IsIconic(hwnd);
        var isZoomed = NativeMethods.IsZoomed(hwnd);
        var hiding = hideMode is not null;
        var restoreNormal = maximized == false && isZoomed && !hiding && !isIconic && NativeMethods.IsWindowVisible(hwnd);
        var usePlacement = isIconic || isZoomed || hiding;

        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        var hasWp = usePlacement && NativeMethods.GetWindowPlacement(hwnd, ref wp);
        if (!hasWp && (isIconic || hiding))
        {
            return false;
        }

        PixelRect? currentRect;
        if (hasWp && (isIconic || isZoomed))
        {
            var r = new PixelRect(wp.rcNormalPosition.Left, wp.rcNormalPosition.Top, wp.rcNormalPosition.Right, wp.rcNormalPosition.Bottom);
            currentRect = r.Width > 0 && r.Height > 0 ? r : null;
        }
        else
        {
            currentRect = GetWindowRect(window.Handle);
        }

        var (nx, ny, nw, nh) = FitRectToWorkArea(currentRect, wa, savedRect);
        var hideBySwHide = hiding && AppSettings.NormalizeHideMode(hideMode) == AppSettings.HideModeHide;

        if (hasWp)
        {
            wp.rcNormalPosition = new NativeMethods.RECT(nx, ny, nx + nw, ny + nh);
            wp.flags |= NativeMethods.WPF_ASYNCWINDOWPLACEMENT;
            if (hiding)
            {
                wp.showCmd = (uint)(hideBySwHide ? NativeMethods.SW_HIDE : NativeMethods.SW_SHOWMINNOACTIVE);
                if ((maximized ?? isZoomed) && !hideBySwHide)
                {
                    wp.flags |= NativeMethods.WPF_RESTORETOMAXIMIZED;
                }
                else if (maximized == false)
                {
                    wp.flags &= ~NativeMethods.WPF_RESTORETOMAXIMIZED;
                }
            }
            else if (restoreNormal)
            {
                wp.showCmd = NativeMethods.SW_SHOWNOACTIVATE;
            }
            else if (!NativeMethods.IsWindowVisible(hwnd))
            {
                wp.showCmd = NativeMethods.SW_HIDE;
            }
            else if (isIconic)
            {
                wp.showCmd = NativeMethods.SW_SHOWMINNOACTIVE;
                if (maximized == true) wp.flags |= NativeMethods.WPF_RESTORETOMAXIMIZED;
                else if (maximized == false) wp.flags &= ~NativeMethods.WPF_RESTORETOMAXIMIZED;
            }

            var placed = NativeMethods.SetWindowPlacement(hwnd, ref wp);
            if (hideBySwHide && isZoomed && placed)
            {
                const uint hideFlags =
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE |
                    NativeMethods.SWP_ASYNCWINDOWPOS | NativeMethods.SWP_HIDEWINDOW;
                return NativeMethods.SetWindowPos(
                    hwnd, 0, wa.Left, wa.Top, Math.Max(1, wa.Width), Math.Max(1, wa.Height), hideFlags);
            }
            if (isIconic || hiding || restoreNormal)
            {
                return placed;
            }
            return NativeMethods.SetWindowPos(
                hwnd, 0, wa.Left, wa.Top, Math.Max(1, wa.Width), Math.Max(1, wa.Height),
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
        }

        var (x, y, w, h) = isZoomed
            ? (wa.Left, wa.Top, Math.Max(1, wa.Width), Math.Max(1, wa.Height))
            : (nx, ny, nw, nh);
        var moved = NativeMethods.SetWindowPos(
            hwnd, 0, x, y, w, h,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
        if (moved && maximized == true && !isZoomed && NativeMethods.IsWindowVisible(hwnd))
        {
            // 最大化には非アクティブ化の表示コマンドがないため、移動後に最大化だけを依頼する
            NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWMAXIMIZED);
        }
        return moved;
    }

    public int RegisterHotkey(nint hostHwnd, int hotkeyId, Hotkey hotkey)
    {
        var ok = NativeMethods.RegisterHotKey(hostHwnd, hotkeyId, (uint)hotkey.Modifiers | NativeMethods.MOD_NOREPEAT, hotkey.VirtualKey);
        return ok ? 0 : Marshal.GetLastWin32Error();
    }

    public void UnregisterHotkey(nint hostHwnd, int hotkeyId) => NativeMethods.UnregisterHotKey(hostHwnd, hotkeyId);

    public void ShowMessageBox(string title, string text, bool warning = false)
    {
        var flags = NativeMethods.MB_OK | (warning ? NativeMethods.MB_ICONWARNING : NativeMethods.MB_ICONINFORMATION);
        NativeMethods.MessageBoxW(0, text, title, flags);
    }

    public static void OpenFolderInExplorer(string directory)
    {
        Directory.CreateDirectory(directory);
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (!File.Exists(explorer)) explorer = "explorer.exe";
        var psi = new ProcessStartInfo
        {
            FileName = explorer,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(Path.GetFullPath(directory));
        using var _ = Process.Start(psi);
    }
}

/// <summary>
/// v1.4.1 準拠のウィンドウ隠蔽・復元（画面外退避 Parking + 最大化正規化退避 + フォールバック最小化 + Cloak 非接触 + 詳細ログ）。
/// </summary>
public sealed unsafe class ShowWindowHider : IWindowHider
{
    private const uint ParkSwpFlags =
        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE |
        NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_ASYNCWINDOWPOS;

    public const int MaxRemembered = 256;
    public static readonly TimeSpan RestoreGrace = TimeSpan.FromSeconds(2.0);
    public static readonly TimeSpan ParkCheckGrace = TimeSpan.FromSeconds(1.0);
    public const int ParkRetries = 1;
    public static readonly TimeSpan OwnerCacheDuration = TimeSpan.FromSeconds(0.25);

    private sealed class ParkedEntry(WindowRef window, int homeLeft, int homeTop, long at)
    {
        public WindowRef Window { get; } = window;
        public int HomeLeft { get; set; } = homeLeft;
        public int HomeTop { get; set; } = homeTop;
        public long At { get; set; } = at;
        public int Retries { get; set; }
        public int? HomeWidth { get; set; }
        public int? HomeHeight { get; set; }
        public bool RestoreMaximized { get; set; }
        public PixelRect? NormalRect { get; set; }
        public PixelRect? ShownRect { get; set; }
    }

    private readonly Win32WindowEnumerator _enumerator;
    private readonly Win32ProcessAccess _access;
    private readonly Func<IReadOnlyList<MonitorInfo>> _monitorsProvider;
    private readonly bool _parkOffscreen;
    private readonly TimeProvider _time;

    private string _hideMode;
    private Action<string>? _log;

    private readonly Dictionary<long, WindowRef> _userMinimized = [];
    private readonly Dictionary<long, WindowRef> _minimizedByUs = [];
    private readonly Dictionary<long, WindowRef> _hiddenByUs = [];
    private readonly Dictionary<long, WindowRef> _wasMaximized = [];
    private readonly Dictionary<long, WindowRef> _keptMinimized = [];
    private readonly Dictionary<long, WindowRef> _shownInPlace = [];
    private readonly Dictionary<long, ParkedEntry> _parked = [];
    private readonly Dictionary<long, (WindowRef Window, PixelRect Rect, long At)> _recentUnpark = [];
    private readonly Dictionary<long, ParkedEntry> _recentMaxUnpark = [];
    private readonly Dictionary<long, (WindowRef Window, long At)> _parkFallback = [];
    private readonly Dictionary<long, (WindowRef Window, long At, bool Maximized)> _restoringByUs = [];
    private readonly Dictionary<long, (WindowRef Window, string Key)> _fallbackLogged = [];
    private readonly Dictionary<long, (WindowRef Window, string Key)> _failureLogged = [];
    private readonly Dictionary<long, (WindowRef Window, string Key)> _cloakLogged = [];
    private bool _parkingLogged;
    private (long At, Dictionary<long, long> Owners)? _ownersCache;

    public ShowWindowHider(
        Win32WindowEnumerator enumerator,
        Win32ProcessAccess access,
        Func<IReadOnlyList<MonitorInfo>>? monitorsProvider = null,
        string hideMode = AppSettings.DefaultHideMode,
        bool parkOffscreen = false,
        TimeProvider? time = null)
    {
        _enumerator = enumerator;
        _access = access;
        _monitorsProvider = monitorsProvider ?? (() => new Win32Monitors().GetAll());
        _hideMode = AppSettings.NormalizeHideMode(hideMode);
        _parkOffscreen = parkOffscreen;
        _time = time ?? TimeProvider.System;
    }

    public string HideMode => _hideMode;

    public void SetHideMode(string mode) => _hideMode = AppSettings.NormalizeHideMode(mode);

    public void SetLog(Action<string>? log) => _log = log;

    public bool IsKeptMinimized(WindowRef window) => Remembers(_keptMinimized, window);

    public void ClearUserMinimized(long handle)
    {
        _userMinimized.Remove(handle);
        _keptMinimized.Remove(handle);
    }

    public bool WasShownInPlace(WindowRef window) => Remembers(_shownInPlace, window);

    public bool ParksWindows()
    {
        if (_hideMode != AppSettings.HideModeMinimize || !_parkOffscreen) return false;
        foreach (var (h, r) in _minimizedByUs.ToList())
        {
            if (!_enumerator.IsSameWindowAlive(r)) _minimizedByUs.Remove(h);
        }
        return _minimizedByUs.Count == 0;
    }

    public bool HasMinimizedHidden()
    {
        if (_hideMode != AppSettings.HideModeMinimize) return false;
        foreach (var table in new[] { _minimizedByUs, _userMinimized })
        {
            foreach (var (h, r) in table.ToList())
            {
                if (!_enumerator.IsSameWindowAlive(r)) table.Remove(h);
            }
        }
        return _minimizedByUs.Count > 0 || _userMinimized.Count > 0;
    }

    public bool ParkedRestoresMaximized(WindowRef window) =>
        _parked.TryGetValue(window.Handle, out var e) && e.Window == window && e.RestoreMaximized;

    public bool IsParked(WindowRef window)
    {
        if (_parked.TryGetValue(window.Handle, out var e) && e.Window == window) return true;
        if (!_parkFallback.TryGetValue(window.Handle, out var fb) || fb.Window != window) return false;
        if (_time.GetElapsedTime(fb.At) >= RestoreGrace)
        {
            _parkFallback.Remove(window.Handle);
            return false;
        }
        return true;
    }

    public PixelRect? ParkedHomeRect(long hwnd, PixelRect? rect)
    {
        if (rect is null || rect.Value.Width <= 0 || rect.Value.Height <= 0) return null;
        if (_parked.TryGetValue(hwnd, out var entry))
        {
            if (!_enumerator.IsSameWindowAlive(entry.Window)) return null;
            if (entry.RestoreMaximized && entry.HomeWidth is null && entry.ShownRect is not null)
            {
                return entry.ShownRect;
            }
            var w = entry.HomeWidth ?? rect.Value.Width;
            var h = entry.HomeHeight ?? rect.Value.Height;
            return new PixelRect(entry.HomeLeft, entry.HomeTop, entry.HomeLeft + w, entry.HomeTop + h);
        }

        if (_recentMaxUnpark.TryGetValue(hwnd, out var pending) &&
            _time.GetElapsedTime(pending.At) < RestoreGrace &&
            _enumerator.IsSameWindowAlive(pending.Window))
        {
            var monitors = GetMonitorBounds();
            if (monitors.Count > 0 && !ParkingGeometry.IsOnAnyMonitor(rect.Value, monitors))
            {
                return pending.ShownRect ?? pending.NormalRect;
            }
        }

        if (_recentUnpark.TryGetValue(hwnd, out var recentEntry) &&
            _enumerator.IsSameWindowAlive(recentEntry.Window))
        {
            var recent = GetRecentUnparkRect(hwnd);
            if (recent is not null)
            {
                var monitors = GetMonitorBounds();
                if (monitors.Count > 0 && !ParkingGeometry.IsOnAnyMonitor(rect.Value, monitors))
                {
                    return new PixelRect(recent.Value.Left, recent.Value.Top, recent.Value.Left + rect.Value.Width, recent.Value.Top + rect.Value.Height);
                }
            }
        }
        return null;
    }

    public bool RetargetParked(WindowRef window, PixelRect rect)
    {
        if (!_parked.TryGetValue(window.Handle, out var entry) || entry.Window != window) return false;
        entry.HomeLeft = rect.Left;
        entry.HomeTop = rect.Top;
        entry.HomeWidth = rect.Width;
        entry.HomeHeight = rect.Height;
        return true;
    }

    public void CheckParked()
    {
        if (_hideMode != AppSettings.HideModeMinimize || _parked.Count == 0) return;
        var monitors = GetMonitorBounds();
        if (monitors.Count == 0) return;

        foreach (var (handle, entry) in _parked.ToList())
        {
            if (_time.GetElapsedTime(entry.At) < ParkCheckGrace) continue;
            if (_hiddenByUs.ContainsKey(handle)) continue;
            var window = entry.Window;
            var hwnd = (nint)handle;
            if (!_enumerator.IsSameWindowAlive(window))
            {
                _parked.Remove(handle);
                continue;
            }
            if (!CanTouch(window, hwnd) || !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) continue;
            var rect = ReadRect(hwnd);
            if (rect is null) continue;

            var width = entry.HomeWidth ?? rect.Value.Width;
            var height = entry.HomeHeight ?? rect.Value.Height;
            var home = new PixelRect(entry.HomeLeft, entry.HomeTop, entry.HomeLeft + width, entry.HomeTop + height);

            var owned = VisibleOwnedWindow(handle);
            if (owned != 0)
            {
                // 前面のダイアログの持ち主は最小化しない。最小化するとダイアログごと隠れて前面が他スペースの窓へ移り、
                // 前面化の追従でこの窓のスペースへ切り替わる前にダイアログが消える
                if (OwnsForeground(handle)) continue;
                MinimizeUnparkable(window, hwnd, home, entry, OwnedReason(owned));
                continue;
            }
            if (!ParkingGeometry.IsOnAnyMonitor(rect.Value, monitors)) continue;

            if (!entry.RestoreMaximized && NativeMethods.IsZoomed(hwnd))
            {
                if (ParkNormalized(window, hwnd, entry, monitors)) continue;
            }
            else if (entry.Retries < ParkRetries)
            {
                var homeIdx = ParkingGeometry.NearestMonitorIndex(home, monitors) ?? 0;
                var pos = ParkingGeometry.ParkPosition(home, monitors, homeIdx);
                if (pos is not null && NativeMethods.SetWindowPos(hwnd, 0, pos.Value.X, pos.Value.Y, 0, 0, ParkSwpFlags))
                {
                    entry.Retries++;
                    entry.At = _time.GetTimestamp();
                    continue;
                }
            }

            var reason = entry.RestoreMaximized
                ? "最大化を解いて画面の外へ置いても、アプリが画面へ戻します"
                : "画面の外へ移しても、アプリが画面へ戻します";
            MinimizeUnparkable(window, hwnd, home, entry, reason);
        }
    }

    public bool Hide(WindowRef window) => HideInternal(window, move: null);

    public bool HideWhileMoving(WindowRef window, Func<string, bool> move) => HideInternal(window, move);

    public bool Show(WindowRef window)
    {
        var ok = ShowInternal(window);
        if (ok) _failureLogged.Remove(window.Handle);
        return ok;
    }

    private bool HideInternal(WindowRef window, Func<string, bool>? move)
    {
        var hwnd = (nint)window.Handle;
        if (!CanTouch(window, hwnd)) return false;

        var iconic = NativeMethods.IsIconic(hwnd);
        var oursMin = Remembers(_minimizedByUs, window);
        var oursHidden = Remembers(_hiddenByUs, window);
        var restoring = GetRestoring(window);
        _keptMinimized.Remove(window.Handle);

        if (iconic && restoring is not null)
        {
            _userMinimized.Remove(window.Handle);
            if (restoring.Value) _wasMaximized[window.Handle] = window;
            else _wasMaximized.Remove(window.Handle);
        }
        else if (iconic)
        {
            if (!oursMin) _userMinimized[window.Handle] = window;
        }
        else if (!oursMin)
        {
            _userMinimized.Remove(window.Handle);
            if (NativeMethods.IsZoomed(hwnd) || restoring == true)
                _wasMaximized[window.Handle] = window;
            else
                _wasMaximized.Remove(window.Handle);
        }

        Prune();
        _shownInPlace.Remove(window.Handle);
        _parkFallback.Remove(window.Handle);

        _parked.TryGetValue(window.Handle, out var parked);
        if (parked is not null && parked.Window != window)
        {
            _parked.Remove(window.Handle);
            parked = null;
        }

        if (parked is not null && move is not null)
        {
            if (parked.RestoreMaximized) _wasMaximized[window.Handle] = window;
            if (move(_hideMode))
            {
                _parked.Remove(window.Handle);
                NoteHiddenByUs(window);
                return true;
            }
            return true;
        }

        if (_hideMode == AppSettings.HideModeMinimize && move is null)
        {
            if (parked is not null)
            {
                if (oursHidden && NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNA))
                {
                    _hiddenByUs.Remove(window.Handle);
                }
                return true;
            }
            if (_parkOffscreen && !iconic && !oursMin)
            {
                var reason = Park(window, hwnd, oursHidden);
                if (reason is null) return true;
                NoteMinimizeFallback(window, reason);
            }
        }
        else if (_parkOffscreen && _hideMode == AppSettings.HideModeMinimize && parked is null && !iconic)
        {
            LogOnce(
                _fallbackLogged,
                window,
                "moving",
                $"別モニターの隠れたスペースへ移すため、最小化しながら移しました（画面の外へは退避しません）: {Describe(window)}");
        }

        if (move is not null && move(_hideMode))
        {
            NoteHiddenByUs(window);
            return true;
        }

        bool ok;
        if (_hideMode == AppSettings.HideModeHide)
        {
            ok = NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_HIDE);
        }
        else if (iconic && !oursHidden && restoring is null && NativeMethods.IsWindowVisible(hwnd))
        {
            return true;
        }
        else
        {
            ok = NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWMINNOACTIVE);
        }
        if (ok) NoteHiddenByUs(window);
        return ok;
    }

    private string? Park(WindowRef window, nint hwnd, bool oursHidden)
    {
        var rectOpt = ReadRect(hwnd);
        if (rectOpt is null) return $"位置を読めません（err={Marshal.GetLastWin32Error()}）";
        var rect = rectOpt.Value;
        if (rect.Width <= 0 || rect.Height <= 0) return "大きさがありません";

        var monitors = GetMonitorBounds();
        if (monitors.Count == 0) return "モニターの情報を読めません";

        var owned = VisibleOwnedWindow(window.Handle);
        if (owned != 0) return OwnedReason(owned);

        if (_recentMaxUnpark.Remove(window.Handle, out var pendingMax) &&
            pendingMax.Window == window &&
            _time.GetElapsedTime(pendingMax.At) < RestoreGrace &&
            !NativeMethods.IsZoomed(hwnd) &&
            !ParkingGeometry.IsOnAnyMonitor(rect, monitors))
        {
            return ReparkPendingMaximize(window, hwnd, pendingMax, monitors, oursHidden);
        }

        if (_recentUnpark.TryGetValue(window.Handle, out var recent) &&
            recent.Window == window &&
            !ParkingGeometry.IsOnAnyMonitor(rect, monitors))
        {
            var back = GetRecentUnparkRect(window.Handle);
            if (back is not null)
            {
                rect = new PixelRect(back.Value.Left, back.Value.Top, back.Value.Left + rect.Width, back.Value.Top + rect.Height);
            }
        }
        _recentUnpark.Remove(window.Handle);

        var home = ParkingGeometry.NearestMonitorIndex(rect, monitors) ?? 0;
        var pos = ParkingGeometry.ParkPosition(rect, monitors, home);
        if (pos is null) return "退避先が見つかりません";

        var wasForeground = (long)NativeMethods.GetForegroundWindow() == window.Handle;
        if (!NativeMethods.SetWindowPos(hwnd, 0, pos.Value.X, pos.Value.Y, 0, 0, ParkSwpFlags))
        {
            return $"移動できません（SetWindowPos err={Marshal.GetLastWin32Error()}）";
        }

        _parked[window.Handle] = new ParkedEntry(window, rect.Left, rect.Top, _time.GetTimestamp());
        _restoringByUs.Remove(window.Handle);
        if (oursHidden && NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNA))
        {
            _hiddenByUs.Remove(window.Handle);
        }
        if (wasForeground)
        {
            HandFocusToTaskbar(window.Handle);
        }
        if (!_parkingLogged)
        {
            _parkingLogged = true;
            WriteLog("隠し方: 他スペースのウィンドウを画面の外へ退避して隠します（タスクバーにボタンが残ります）");
        }
        return null;
    }

    private string? ReparkPendingMaximize(
        WindowRef window,
        nint hwnd,
        ParkedEntry pending,
        IReadOnlyList<PixelRect> monitors,
        bool oursHidden)
    {
        if (pending.NormalRect is not { Width: > 0, Height: > 0 } normal)
        {
            return "最大化し直す途中で、元のサイズが分かりません";
        }
        var index = ParkingGeometry.NearestMonitorIndex(pending.ShownRect ?? normal, monitors) ?? 0;
        var pos = ParkingGeometry.ParkPosition(normal, monitors, index);
        if (pos is null) return "退避先が見つかりません";

        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(hwnd, ref wp))
        {
            return $"状態を読めません（GetWindowPlacement err={Marshal.GetLastWin32Error()}）";
        }
        wp.rcNormalPosition = new NativeMethods.RECT(pos.Value.X, pos.Value.Y, pos.Value.X + normal.Width, pos.Value.Y + normal.Height);
        wp.flags = (wp.flags & ~NativeMethods.WPF_RESTORETOMAXIMIZED) | NativeMethods.WPF_ASYNCWINDOWPLACEMENT;
        wp.showCmd = NativeMethods.SW_SHOWNOACTIVATE;
        if (!NativeMethods.SetWindowPlacement(hwnd, ref wp))
        {
            return $"移動できません（SetWindowPlacement err={Marshal.GetLastWin32Error()}）";
        }

        _parked[window.Handle] = new ParkedEntry(window, pending.HomeLeft, pending.HomeTop, _time.GetTimestamp())
        {
            Retries = ParkRetries,
            RestoreMaximized = true,
            NormalRect = normal,
            ShownRect = pending.ShownRect,
        };
        _restoringByUs.Remove(window.Handle);
        _wasMaximized.Remove(window.Handle);
        if (oursHidden && NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNA))
        {
            _hiddenByUs.Remove(window.Handle);
        }
        HandFocusToTaskbar(window.Handle);
        return null;
    }

    private bool ParkNormalized(WindowRef window, nint hwnd, ParkedEntry entry, IReadOnlyList<PixelRect> monitors)
    {
        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(hwnd, ref wp)) return false;
        var normal = new PixelRect(wp.rcNormalPosition.Left, wp.rcNormalPosition.Top, wp.rcNormalPosition.Right, wp.rcNormalPosition.Bottom);
        if (normal.Width <= 0 || normal.Height <= 0) return false;

        var shown = ReadRect(hwnd);
        var index = ParkingGeometry.NearestMonitorIndex(shown ?? normal, monitors) ?? 0;
        var pos = ParkingGeometry.ParkPosition(normal, monitors, index);
        if (pos is null) return false;

        wp.rcNormalPosition = new NativeMethods.RECT(pos.Value.X, pos.Value.Y, pos.Value.X + normal.Width, pos.Value.Y + normal.Height);
        wp.flags = (wp.flags & ~NativeMethods.WPF_RESTORETOMAXIMIZED) | NativeMethods.WPF_ASYNCWINDOWPLACEMENT;
        wp.showCmd = NativeMethods.SW_SHOWNOACTIVATE;
        if (!NativeMethods.SetWindowPlacement(hwnd, ref wp)) return false;

        entry.RestoreMaximized = true;
        entry.NormalRect = normal;
        if (shown is not null && entry.HomeWidth is null)
        {
            entry.ShownRect = shown;
            entry.HomeLeft = shown.Value.Left;
            entry.HomeTop = shown.Value.Top;
        }
        entry.Retries = ParkRetries;
        entry.At = _time.GetTimestamp();
        LogOnce(
            _fallbackLogged,
            window,
            "normalized",
            $"最大化のまま画面の外へ移せないため、元のサイズにして画面の外へ置きました（戻すときに最大化し直します）: {Describe(window)}");
        return true;
    }

    private void MinimizeUnparkable(WindowRef window, nint hwnd, PixelRect home, ParkedEntry entry, string reason)
    {
        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        var zoomed = NativeMethods.IsZoomed(hwnd);
        if (!NativeMethods.GetWindowPlacement(hwnd, ref wp)) return;

        var restoreMax = zoomed || entry.RestoreMaximized;
        if (entry.RestoreMaximized && entry.NormalRect is not null)
        {
            var normal = NormalizedHome(entry);
            wp.rcNormalPosition = new NativeMethods.RECT(normal.Left, normal.Top, normal.Right, normal.Bottom);
        }
        else if (!zoomed)
        {
            wp.rcNormalPosition = new NativeMethods.RECT(home.Left, home.Top, home.Right, home.Bottom);
        }
        wp.flags |= NativeMethods.WPF_ASYNCWINDOWPLACEMENT;
        if (restoreMax) wp.flags |= NativeMethods.WPF_RESTORETOMAXIMIZED;
        wp.showCmd = NativeMethods.SW_SHOWMINNOACTIVE;
        if (!NativeMethods.SetWindowPlacement(hwnd, ref wp)) return;

        _parked.Remove(window.Handle);
        _minimizedByUs[window.Handle] = window;
        if (restoreMax) _wasMaximized[window.Handle] = window;
        _parkFallback[window.Handle] = (window, _time.GetTimestamp());
        NoteMinimizeFallback(window, reason);
    }

    private bool ShowInternal(WindowRef window)
    {
        var hwnd = (nint)window.Handle;
        if (!_enumerator.IsSameWindowAlive(window)) return false;
        if (NativeMethods.IsHungAppWindow(hwnd)) return Fail(window, "応答がありません");
        if (!_access.CanManage(window.ProcessId)) return Fail(window, "管理者権限で動いているアプリで、操作する権限がありません");

        if (IsCloaked(hwnd))
        {
            LogOnce(
                _cloakLogged,
                window,
                "cloaked",
                $"Windows 自身が隠しているウィンドウです（別の仮想デスクトップ・中断中のアプリなど）。Cloak には触れずに戻します: {Describe(window)}");
        }

        _shownInPlace.Remove(window.Handle);
        _parkFallback.Remove(window.Handle);

        if (_parked.TryGetValue(window.Handle, out var parked))
        {
            if (parked.Window == window) return Unpark(window, hwnd, parked);
            _parked.Remove(window.Handle);
        }

        var userMinimized = Remembers(_userMinimized, window) || Remembers(_keptMinimized, window);
        var oursMin = Remembers(_minimizedByUs, window);
        var oursHidden = Remembers(_hiddenByUs, window);
        var wasMaximized = Remembers(_wasMaximized, window) || GetRestoring(window) == true;
        var iconic = NativeMethods.IsIconic(hwnd);

        if (iconic)
        {
            var normErr = BringBackNormalPosition(hwnd);
            if (normErr is not null) return Fail(window, normErr);
        }

        if (oursMin || (iconic && !userMinimized))
        {
            var toMax = wasMaximized ||
                        (iconic && RestoresToMaximized(hwnd)) ||
                        (!iconic && NativeMethods.IsZoomed(hwnd));
            var cmd = toMax ? NativeMethods.SW_SHOWMAXIMIZED : NativeMethods.SW_SHOWNOACTIVATE;
            if (!NativeMethods.ShowWindowAsync(hwnd, cmd))
            {
                return Fail(window, $"元に戻す指示を送れません（ShowWindowAsync err={Marshal.GetLastWin32Error()}）");
            }
            Forget(window);
            _restoringByUs[window.Handle] = (window, _time.GetTimestamp(), toMax);
            return true;
        }

        if (userMinimized && iconic)
        {
            var visible = NativeMethods.IsWindowVisible(hwnd);
            if (!(visible && !oursHidden) && !NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNA))
            {
                return Fail(window, $"表示できません（ShowWindowAsync err={Marshal.GetLastWin32Error()}）");
            }
            Forget(window);
            _keptMinimized[window.Handle] = window;
            return true;
        }

        var (broughtBack, offErr) = BringBackIfOffscreen(hwnd);
        if (offErr is not null) return Fail(window, offErr);
        if (!NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNA))
        {
            return Fail(window, $"表示できません（ShowWindowAsync err={Marshal.GetLastWin32Error()}）");
        }
        Forget(window);
        if (broughtBack) _shownInPlace[window.Handle] = window;
        return true;
    }

    private bool Unpark(WindowRef window, nint hwnd, ParkedEntry entry)
    {
        if (NativeMethods.IsIconic(hwnd))
        {
            var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
            if (!NativeMethods.GetWindowPlacement(hwnd, ref wp))
            {
                return Fail(window, $"状態を読めません（GetWindowPlacement err={Marshal.GetLastWin32Error()}）");
            }
            var normal = new PixelRect(wp.rcNormalPosition.Left, wp.rcNormalPosition.Top, wp.rcNormalPosition.Right, wp.rcNormalPosition.Bottom);
            var monitors = GetMonitorBounds();
            if (monitors.Count > 0 && !ParkingGeometry.IsOnAnyMonitor(normal, monitors))
            {
                wp.rcNormalPosition = new NativeMethods.RECT(
                    entry.HomeLeft, entry.HomeTop,
                    entry.HomeLeft + Math.Max(1, normal.Width),
                    entry.HomeTop + Math.Max(1, normal.Height));
            }
            if (entry.HomeWidth is int hw && entry.HomeHeight is int hh)
            {
                wp.rcNormalPosition = new NativeMethods.RECT(entry.HomeLeft, entry.HomeTop, entry.HomeLeft + hw, entry.HomeTop + hh);
            }
            if (entry.RestoreMaximized && entry.NormalRect is not null)
            {
                var nh = NormalizedHome(entry);
                wp.rcNormalPosition = new NativeMethods.RECT(nh.Left, nh.Top, nh.Right, nh.Bottom);
                wp.flags |= NativeMethods.WPF_RESTORETOMAXIMIZED;
            }
            var targetRect = new PixelRect(wp.rcNormalPosition.Left, wp.rcNormalPosition.Top, wp.rcNormalPosition.Right, wp.rcNormalPosition.Bottom);
            var fixedRect = OntoConnectedMonitor(targetRect);
            if (fixedRect is not null)
            {
                wp.rcNormalPosition = new NativeMethods.RECT(fixedRect.Value.Left, fixedRect.Value.Top, fixedRect.Value.Right, fixedRect.Value.Bottom);
            }
            var maximized = (wp.flags & NativeMethods.WPF_RESTORETOMAXIMIZED) != 0;
            wp.showCmd = (uint)(maximized ? NativeMethods.SW_SHOWMAXIMIZED : NativeMethods.SW_SHOWNOACTIVATE);
            var err = SetPlacementWithRetry(hwnd, ref wp);
            if (err is not null) return Fail(window, $"元に戻せません（SetWindowPlacement {err}）");
            Forget(window);
            _restoringByUs[window.Handle] = (window, _time.GetTimestamp(), maximized);
            return true;
        }

        if (entry.RestoreMaximized && entry.NormalRect is not null)
        {
            return UnparkMaximized(window, hwnd, entry);
        }

        var targetOpt = UnparkTarget(hwnd, entry);
        if (targetOpt is null) return Fail(window, $"位置を読めません（GetWindowRect err={Marshal.GetLastWin32Error()}）");
        var target = targetOpt.Value;
        var flags = ParkSwpFlags;
        if (entry.HomeWidth is not null && entry.HomeHeight is not null)
        {
            flags &= ~NativeMethods.SWP_NOSIZE;
        }

        if (!NativeMethods.SetWindowPos(hwnd, 0, target.Left, target.Top, target.Width, target.Height, flags))
        {
            var firstErr = Marshal.GetLastWin32Error();
            if (NativeMethods.IsHungAppWindow(hwnd)) return Fail(window, $"応答がありません（SetWindowPos err={firstErr}）");
            if (!NativeMethods.SetWindowPos(hwnd, 0, target.Left, target.Top, target.Width, target.Height, flags & ~NativeMethods.SWP_ASYNCWINDOWPOS))
            {
                var secondErr = Marshal.GetLastWin32Error();
                var current = ReadRect(hwnd);
                var monitors = GetMonitorBounds();
                if (current is null || monitors.Count == 0 || !ParkingGeometry.IsOnAnyMonitor(current.Value, monitors))
                {
                    return Fail(window, $"元の位置へ戻せません（SetWindowPos err={firstErr}, 再試行 err={secondErr}）");
                }
                target = current.Value;
            }
        }

        _parked.Remove(window.Handle);
        if (!NativeMethods.IsWindowVisible(hwnd) && !NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNA))
        {
            return Fail(window, $"表示できません（ShowWindowAsync err={Marshal.GetLastWin32Error()}）");
        }
        Forget(window);
        _shownInPlace[window.Handle] = window;
        _recentUnpark[window.Handle] = (window, target, _time.GetTimestamp());
        return true;
    }

    private bool UnparkMaximized(WindowRef window, nint hwnd, ParkedEntry entry)
    {
        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(hwnd, ref wp))
        {
            return Fail(window, $"状態を読めません（GetWindowPlacement err={Marshal.GetLastWin32Error()}）");
        }
        var normal = NormalizedHome(entry);
        var fixedRect = OntoConnectedMonitor(normal);
        if (fixedRect is not null) normal = fixedRect.Value;

        wp.rcNormalPosition = new NativeMethods.RECT(normal.Left, normal.Top, normal.Right, normal.Bottom);
        wp.showCmd = NativeMethods.SW_SHOWMAXIMIZED;
        var err = SetPlacementWithRetry(hwnd, ref wp);
        if (err is not null) return Fail(window, $"最大化して戻せません（SetWindowPlacement {err}）");

        Forget(window);
        _shownInPlace[window.Handle] = window;
        _restoringByUs[window.Handle] = (window, _time.GetTimestamp(), true);
        var retargeted = entry.HomeWidth is not null;
        _recentMaxUnpark[window.Handle] = new ParkedEntry(
            window,
            retargeted || entry.ShownRect is null ? normal.Left : entry.ShownRect.Value.Left,
            retargeted || entry.ShownRect is null ? normal.Top : entry.ShownRect.Value.Top,
            _time.GetTimestamp())
        {
            RestoreMaximized = true,
            NormalRect = normal,
            ShownRect = retargeted ? null : entry.ShownRect,
        };
        return true;
    }

    private static string? SetPlacementWithRetry(nint hwnd, ref NativeMethods.WINDOWPLACEMENT wp)
    {
        wp.flags |= NativeMethods.WPF_ASYNCWINDOWPLACEMENT;
        if (NativeMethods.SetWindowPlacement(hwnd, ref wp)) return null;
        var firstErr = Marshal.GetLastWin32Error();
        if (NativeMethods.IsHungAppWindow(hwnd)) return $"err={firstErr}、応答がありません";
        wp.flags &= ~NativeMethods.WPF_ASYNCWINDOWPLACEMENT;
        if (NativeMethods.SetWindowPlacement(hwnd, ref wp)) return null;
        return $"err={firstErr}, 再試行 err={Marshal.GetLastWin32Error()}";
    }

    private static PixelRect NormalizedHome(ParkedEntry entry)
    {
        if (entry.NormalRect is not { } normal)
        {
            return new PixelRect(entry.HomeLeft, entry.HomeTop, entry.HomeLeft + 1, entry.HomeTop + 1);
        }
        if (entry.HomeWidth is int hw && entry.HomeHeight is int hh)
        {
            var area = new PixelRect(entry.HomeLeft, entry.HomeTop, entry.HomeLeft + hw, entry.HomeTop + hh);
            return ParkingGeometry.BringBackRect(normal, area);
        }
        return normal;
    }

    private PixelRect? OntoConnectedMonitor(PixelRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return null;
        IReadOnlyList<MonitorInfo> monitors;
        try { monitors = _monitorsProvider(); }
        catch { return null; }
        if (monitors.Count == 0) return null;
        var bounds = monitors.Select(m => m.Bounds).ToList();
        if (ParkingGeometry.IsOnAnyMonitor(rect, bounds)) return null;
        var idx = ParkingGeometry.NearestMonitorIndex(rect, bounds) ?? 0;
        return ParkingGeometry.BringBackRect(rect, monitors[idx].WorkArea);
    }

    private PixelRect? UnparkTarget(nint hwnd, ParkedEntry entry)
    {
        var rect = ReadRect(hwnd);
        if (rect is null) return null;
        var w = entry.HomeWidth ?? rect.Value.Width;
        var h = entry.HomeHeight ?? rect.Value.Height;
        var home = new PixelRect(entry.HomeLeft, entry.HomeTop, entry.HomeLeft + w, entry.HomeTop + h);
        return OntoConnectedMonitor(home) ?? home;
    }

    private (bool BroughtBack, string? Error) BringBackIfOffscreen(nint hwnd)
    {
        var rectOpt = ReadRect(hwnd);
        if (rectOpt is not { Width: > 0, Height: > 0 } rect) return (false, null);
        IReadOnlyList<MonitorInfo> monitors;
        try { monitors = _monitorsProvider(); }
        catch { return (false, null); }
        if (monitors.Count == 0) return (false, null);
        var bounds = monitors.Select(m => m.Bounds).ToList();
        if (ParkingGeometry.IsOnAnyMonitor(rect, bounds)) return (false, null);

        var idx = ParkingGeometry.NearestMonitorIndex(rect, bounds) ?? 0;
        var target = ParkingGeometry.BringBackRect(rect, monitors[idx].WorkArea);
        const uint flags = NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE |
                           NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_ASYNCWINDOWPOS;
        if (NativeMethods.SetWindowPos(hwnd, 0, target.Left, target.Top, target.Width, target.Height, flags))
        {
            return (true, null);
        }
        var firstErr = Marshal.GetLastWin32Error();
        if (!NativeMethods.IsHungAppWindow(hwnd) &&
            NativeMethods.SetWindowPos(hwnd, 0, target.Left, target.Top, target.Width, target.Height, flags & ~NativeMethods.SWP_ASYNCWINDOWPOS))
        {
            return (true, null);
        }
        return (false, $"画面の外から戻せません（SetWindowPos err={firstErr}）");
    }

    private string? BringBackNormalPosition(nint hwnd)
    {
        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(hwnd, ref wp)) return null;
        var normal = new PixelRect(wp.rcNormalPosition.Left, wp.rcNormalPosition.Top, wp.rcNormalPosition.Right, wp.rcNormalPosition.Bottom);
        if (normal.Width <= 0 || normal.Height <= 0) return null;

        IReadOnlyList<MonitorInfo> monitors;
        try { monitors = _monitorsProvider(); }
        catch { return null; }
        if (monitors.Count == 0) return null;
        var bounds = monitors.Select(m => m.Bounds).ToList();
        if (ParkingGeometry.IsOnAnyMonitor(normal, bounds)) return null;

        var idx = ParkingGeometry.NearestMonitorIndex(normal, bounds) ?? 0;
        var target = ParkingGeometry.BringBackRect(normal, monitors[idx].WorkArea);
        wp.rcNormalPosition = new NativeMethods.RECT(target.Left, target.Top, target.Right, target.Bottom);
        wp.showCmd = NativeMethods.SW_SHOWMINNOACTIVE;
        var err = SetPlacementWithRetry(hwnd, ref wp);
        return err is null ? null : $"戻る位置を画面の中へ直せません（SetWindowPlacement {err}）";
    }

    private void HandFocusToTaskbar(long handle)
    {
        try
        {
            if ((long)NativeMethods.GetForegroundWindow() != handle) return;
            var tray = NativeMethods.FindWindowW("Shell_TrayWnd", null);
            if (tray == 0 || !NativeMethods.SetForegroundWindow(tray))
            {
                WriteLog($"隠したウィンドウ hwnd=0x{handle:X} から前面をタスクバーへ移せませんでした");
            }
        }
        catch (Exception ex)
        {
            WriteLog($"隠したウィンドウから前面をタスクバーへ移せませんでした: {ex.Message}");
        }
    }

    private static bool OwnsForeground(long handle)
    {
        var fg = (long)NativeMethods.GetForegroundWindow();
        return fg > 0 && fg != handle && Win32WindowControl.OwnerChain(fg).Contains(handle);
    }

    private long VisibleOwnedWindow(long handle) =>
        GetVisibleOwners().TryGetValue(handle, out var child) ? child : 0;

    private Dictionary<long, long> GetVisibleOwners()
    {
        var now = _time.GetTimestamp();
        if (_ownersCache is { } cached && _time.GetElapsedTime(cached.At) < OwnerCacheDuration)
        {
            return cached.Owners;
        }
        var monitors = GetMonitorBounds();
        var owners = new Dictionary<long, long>();
        try
        {
            NativeMethods.EnumWindows((child, _) =>
            {
                if (child == 0) return true;
                var owner = (long)NativeMethods.GetWindow(child, NativeMethods.GW_OWNER);
                if (owner == 0 || owners.ContainsKey(owner) || !NativeMethods.IsWindowVisible(child)) return true;
                var rect = ReadRect(child);
                if (rect is not { Width: > 0, Height: > 0 }) return true;
                if (monitors.Count > 0 && !ParkingGeometry.IsOnAnyMonitor(rect.Value, monitors)) return true;
                if (IsCloaked(child)) return true;
                owners[owner] = (long)child;
                return true;
            }, 0);
        }
        catch
        {
            return [];
        }
        _ownersCache = (now, owners);
        return owners;
    }

    private static string OwnedReason(long ownedHwnd) =>
        $"ダイアログなど所有するウィンドウ（class={Win32WindowEnumerator.GetClassName((nint)ownedHwnd)}）が開いています";

    private static bool IsCloaked(nint hwnd)
    {
        try
        {
            return NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out var cloaked, sizeof(uint)) == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool RestoresToMaximized(nint hwnd)
    {
        var wp = new NativeMethods.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        return NativeMethods.GetWindowPlacement(hwnd, ref wp) && (wp.flags & NativeMethods.WPF_RESTORETOMAXIMIZED) != 0;
    }

    private static PixelRect? ReadRect(nint hwnd)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var r)) return null;
        return new PixelRect(r.Left, r.Top, r.Right, r.Bottom);
    }

    private List<PixelRect> GetMonitorBounds()
    {
        try { return _monitorsProvider().Select(m => m.Bounds).ToList(); }
        catch { return []; }
    }

    private PixelRect? GetRecentUnparkRect(long hwnd)
    {
        if (!_recentUnpark.TryGetValue(hwnd, out var entry)) return null;
        if (_time.GetElapsedTime(entry.At) >= RestoreGrace)
        {
            _recentUnpark.Remove(hwnd);
            return null;
        }
        return entry.Rect;
    }

    private bool? GetRestoring(WindowRef window)
    {
        if (!_restoringByUs.TryGetValue(window.Handle, out var entry) || entry.Window != window) return null;
        if (_time.GetElapsedTime(entry.At) >= RestoreGrace)
        {
            _restoringByUs.Remove(window.Handle);
            return null;
        }
        return entry.Maximized;
    }

    private bool CanTouch(WindowRef window, nint hwnd) =>
        _enumerator.IsSameWindowAlive(window) &&
        !NativeMethods.IsHungAppWindow(hwnd) &&
        _access.CanManage(window.ProcessId);

    private void NoteHiddenByUs(WindowRef window)
    {
        _restoringByUs.Remove(window.Handle);
        if (_hideMode == AppSettings.HideModeHide)
        {
            _hiddenByUs[window.Handle] = window;
            return;
        }
        _hiddenByUs.Remove(window.Handle);
        if (!Remembers(_userMinimized, window))
        {
            _minimizedByUs[window.Handle] = window;
        }
    }

    private void NoteMinimizeFallback(WindowRef window, string reason) =>
        LogOnce(_fallbackLogged, window, reason, $"画面の外へ退避できないため最小化で隠しました（{reason}）: {Describe(window)}");

    private bool Fail(WindowRef window, string reason)
    {
        LogOnce(_failureLogged, window, reason, $"ウィンドウを戻せませんでした（{reason}）: {Describe(window)}");
        return false;
    }

    private string Describe(WindowRef window)
    {
        var name = "";
        try { name = _enumerator.GetProcessDisplayName(window.ProcessId); } catch { }
        var app = string.IsNullOrEmpty(name) ? "" : $" app={name}";
        return $"hwnd=0x{window.Handle:X} pid={window.ProcessId} class={window.ClassName}{app}";
    }

    private void LogOnce(Dictionary<long, (WindowRef Window, string Key)> table, WindowRef window, string key, string message)
    {
        if (table.TryGetValue(window.Handle, out var prev) && prev.Window == window && prev.Key == key) return;
        if (table.Count >= MaxRemembered)
        {
            foreach (var (h, v) in table.ToList())
            {
                if (!_enumerator.IsSameWindowAlive(v.Window)) table.Remove(h);
            }
        }
        table[window.Handle] = (window, key);
        WriteLog(message);
    }

    private void WriteLog(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }

    private static bool Remembers(Dictionary<long, WindowRef> table, WindowRef window) =>
        table.TryGetValue(window.Handle, out var stored) && stored == window;

    private void Forget(WindowRef window)
    {
        _userMinimized.Remove(window.Handle);
        _minimizedByUs.Remove(window.Handle);
        _hiddenByUs.Remove(window.Handle);
        _wasMaximized.Remove(window.Handle);
        _keptMinimized.Remove(window.Handle);
        _shownInPlace.Remove(window.Handle);
        _restoringByUs.Remove(window.Handle);
        _parked.Remove(window.Handle);
        _parkFallback.Remove(window.Handle);
        _recentMaxUnpark.Remove(window.Handle);
    }

    private void Prune()
    {
        foreach (var (h, e) in _restoringByUs.ToList())
        {
            if (_time.GetElapsedTime(e.At) >= RestoreGrace) _restoringByUs.Remove(h);
        }
        foreach (var table in new[] { _userMinimized, _minimizedByUs, _hiddenByUs, _wasMaximized, _keptMinimized, _shownInPlace })
        {
            if (table.Count > MaxRemembered)
            {
                foreach (var (h, r) in table.ToList())
                {
                    if (!_enumerator.IsSameWindowAlive(r)) table.Remove(h);
                }
            }
        }
        if (_parked.Count > MaxRemembered)
        {
            foreach (var (h, e) in _parked.ToList())
            {
                if (!_enumerator.IsSameWindowAlive(e.Window)) _parked.Remove(h);
            }
        }
        foreach (var (h, e) in _parkFallback.ToList())
        {
            if (_time.GetElapsedTime(e.At) >= RestoreGrace) _parkFallback.Remove(h);
        }
        foreach (var (h, e) in _recentUnpark.ToList())
        {
            if (_time.GetElapsedTime(e.At) >= RestoreGrace) _recentUnpark.Remove(h);
        }
        foreach (var (h, e) in _recentMaxUnpark.ToList())
        {
            if (_time.GetElapsedTime(e.At) >= RestoreGrace) _recentMaxUnpark.Remove(h);
        }
    }
}

public sealed class SingleInstanceMutex(string name) : IDisposable
{
    private nint _handle;

    public (bool Acquired, bool AccessDenied) Acquire()
    {
        _handle = NativeMethods.CreateMutexW(0, true, name);
        var err = Marshal.GetLastWin32Error();
        if (_handle == 0)
        {
            return (false, err == NativeMethods.ERROR_ACCESS_DENIED);
        }
        if (err == NativeMethods.ERROR_ALREADY_EXISTS)
        {
            Release();
            return (false, false);
        }
        return (true, false);
    }

    public void Release()
    {
        if (_handle != 0)
        {
            NativeMethods.CloseHandle(_handle);
            _handle = 0;
        }
    }

    public void Dispose() => Release();

    public static bool IsHeldByOther(string mutexName)
    {
        var h = NativeMethods.OpenMutexW(NativeMethods.SYNCHRONIZE, false, mutexName);
        if (h != 0)
        {
            NativeMethods.CloseHandle(h);
            return true;
        }
        return Marshal.GetLastWin32Error() == NativeMethods.ERROR_ACCESS_DENIED;
    }
}

public static class ProcessWaitHelper
{
    public static int CurrentSessionId() =>
        NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var sid) ? (int)sid : 0;

    public static string? WaitForProcessExit(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.SYNCHRONIZE, false, (uint)pid);
        if (h == 0)
        {
            var err = Marshal.GetLastWin32Error();
            return err == 87 ? null : $"OpenProcess 失敗 (err={err})";
        }
        try
        {
            var res = NativeMethods.WaitForSingleObject(h, NativeMethods.INFINITE);
            return res == NativeMethods.WAIT_FAILED ? $"WaitForSingleObject 失敗 (err={Marshal.GetLastWin32Error()})" : null;
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }
}
