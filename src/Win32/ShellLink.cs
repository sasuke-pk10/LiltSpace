using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>
/// Trimming 完全互換の直接 COM vtable 呼び出しによる ShellLink (.lnk) ＆ ウィンドウ IPropertyStore 操作（v1.3.1 準拠）。
/// - System.AppUserModel.RelaunchCommand / RelaunchDisplayNameResource / RelaunchIconResource / ID を付与
/// - 設定ウィンドウ破棄前の VT_EMPTY クリア（Microsoft 仕様準拠）
/// - スタートメニューおよびタスクバーピン留め .lnk のテーマ連動アイコン差し替え＋SHChangeNotify
/// </summary>
public static unsafe class ShellLinkHelper
{
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint STGM_READWRITE = 0x00000002;
    private const ushort VT_EMPTY = 0;
    private const ushort VT_LPWSTR = 31;

    private static readonly Guid CLSID_ShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IID_IShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IID_IPersistFile = new("0000010B-0000-0000-C000-000000000046");
    private static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid CLSID_TaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");
    private static readonly Guid IID_ITaskbarList = new("56FDF342-FD6D-11d0-958A-006097C9A090");
    private static readonly Guid FMTID_AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchCommand = new(FMTID_AppUserModel, 2);
    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchIconResource = new(FMTID_AppUserModel, 3);
    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchDisplayNameResource = new(FMTID_AppUserModel, 4);
    private static readonly PROPERTYKEY PKEY_AppUserModel_ID = new(FMTID_AppUserModel, 5);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nint ptrValue;
        public nint padding;
    }

    private static void ReleaseCom(nint unk)
    {
        if (unk == 0) return;
        var vtbl = *(nint**)unk;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        release(unk);
    }

    private static int QueryInterface(nint unk, Guid iid, out nint ppv)
    {
        var vtbl = *(nint**)unk;
        var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[0];
        nint res = 0;
        var hr = qi(unk, &iid, &res);
        ppv = res;
        return hr;
    }

    private static int PropStoreSetString(nint store, PROPERTYKEY key, string? value)
    {
        var vtbl = *(nint**)store;
        var setValue = (delegate* unmanaged[Stdcall]<nint, PROPERTYKEY*, PROPVARIANT*, int>)vtbl[6];
        var pv = new PROPVARIANT();
        nint strPtr = 0;
        try
        {
            if (value is null)
            {
                pv.vt = VT_EMPTY;
            }
            else
            {
                strPtr = Marshal.StringToCoTaskMemUni(value);
                pv.vt = VT_LPWSTR;
                pv.ptrValue = strPtr;
            }
            return setValue(store, &key, &pv);
        }
        finally
        {
            if (strPtr != 0) Marshal.FreeCoTaskMem(strPtr);
        }
    }

    private static int PropStoreCommit(nint store)
    {
        var vtbl = *(nint**)store;
        var commit = (delegate* unmanaged[Stdcall]<nint, int>)vtbl[7];
        return commit(store);
    }

    /// <summary>設定ウィンドウ HWND へ AUMID と Relaunch* プロパティを設定する（ID は最後に設定）。</summary>
    public static bool SetWindowAppIdentity(
        nint hwnd,
        string aumid,
        string relaunchCommand,
        string displayName,
        string? iconResource)
    {
        if (hwnd == 0) return false;
        var iid = IID_IPropertyStore;
        if (NativeMethods.SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == 0)
        {
            return false;
        }
        try
        {
            if (PropStoreSetString(store, PKEY_AppUserModel_RelaunchCommand, relaunchCommand) != 0) return false;
            if (PropStoreSetString(store, PKEY_AppUserModel_RelaunchDisplayNameResource, displayName) != 0) return false;
            if (!string.IsNullOrWhiteSpace(iconResource))
            {
                if (PropStoreSetString(store, PKEY_AppUserModel_RelaunchIconResource, iconResource) != 0) return false;
            }
            // ID を最後に設定してシェルに再評価させる（SHGetPropertyStoreForWindow は SetValue で即時反映、Commit は E_NOTIMPL を返し得る）
            if (PropStoreSetString(store, PKEY_AppUserModel_ID, aumid) != 0) return false;
            PropStoreCommit(store);
            return true;
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    /// <summary>設定ウィンドウ HWND の RelaunchIconResource のみを更新する。</summary>
    public static bool UpdateWindowRelaunchIcon(nint hwnd, string? iconResource)
    {
        if (hwnd == 0 || string.IsNullOrWhiteSpace(iconResource)) return false;
        var iid = IID_IPropertyStore;
        if (NativeMethods.SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == 0)
        {
            return false;
        }
        try
        {
            if (PropStoreSetString(store, PKEY_AppUserModel_RelaunchIconResource, iconResource) != 0) return false;
            PropStoreCommit(store);
            return true;
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    /// <summary>ウィンドウ破棄前に IPropertyStore の 4 項目を VT_EMPTY でクリアする（Microsoft 仕様準拠）。</summary>
    public static void ClearWindowAppIdentity(nint hwnd)
    {
        if (hwnd == 0) return;
        try
        {
            var iid = IID_IPropertyStore;
            if (NativeMethods.SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == 0)
            {
                return;
            }
            try
            {
                PropStoreSetString(store, PKEY_AppUserModel_RelaunchCommand, null);
                PropStoreSetString(store, PKEY_AppUserModel_RelaunchDisplayNameResource, null);
                PropStoreSetString(store, PKEY_AppUserModel_RelaunchIconResource, null);
                PropStoreSetString(store, PKEY_AppUserModel_ID, null);
                PropStoreCommit(store);
            }
            finally
            {
                ReleaseCom(store);
            }
        }
        catch { }
    }

    /// <summary>COM IShellLinkW + IPropertyStore + IPersistFile で AUMID 付き .lnk を新規作成する。</summary>
    public static bool CreateShortcutWithIdentity(
        string lnkPath,
        string targetExe,
        string arguments,
        string workingDir,
        string description,
        string? iconFile,
        int iconIndex,
        string aumid,
        string relaunchCommand,
        string relaunchDisplayName,
        Action<string>? onLog = null)
    {
        var dir = Path.GetDirectoryName(lnkPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var coInitHr = NativeMethods.CoInitializeEx(0, COINIT_APARTMENTTHREADED);
        var needUninit = coInitHr == 0 || coInitHr == 1;
        nint shellLink = 0;
        nint propStore = 0;
        nint persistFile = 0;
        try
        {
            var clsid = CLSID_ShellLink;
            var iidLink = IID_IShellLinkW;
            var hr = NativeMethods.CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iidLink, out shellLink);
            if (hr != 0 || shellLink == 0)
            {
                onLog?.Invoke($"IShellLinkW 作成失敗 (hr=0x{hr:X8})");
                return false;
            }

            var vtbl = *(nint**)shellLink;
            var setDescription = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[7];
            var setWorkingDir = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[9];
            var setArguments = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[11];
            var setIconLoc = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)vtbl[17];
            var setPath = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[20];

            fixed (char* pTarget = targetExe)
            fixed (char* pArgs = arguments)
            fixed (char* pWork = workingDir)
            fixed (char* pDesc = description)
            {
                if (setPath(shellLink, pTarget) != 0) return false;
                if (!string.IsNullOrEmpty(arguments) && setArguments(shellLink, pArgs) != 0) return false;
                if (!string.IsNullOrEmpty(workingDir) && setWorkingDir(shellLink, pWork) != 0) return false;
                if (!string.IsNullOrEmpty(description)) setDescription(shellLink, pDesc);
            }
            if (!string.IsNullOrWhiteSpace(iconFile))
            {
                fixed (char* pIcon = iconFile)
                {
                    setIconLoc(shellLink, pIcon, iconIndex);
                }
            }

            if (QueryInterface(shellLink, IID_IPropertyStore, out propStore) == 0 && propStore != 0)
            {
                PropStoreSetString(propStore, PKEY_AppUserModel_RelaunchCommand, relaunchCommand);
                PropStoreSetString(propStore, PKEY_AppUserModel_RelaunchDisplayNameResource, relaunchDisplayName);
                if (!string.IsNullOrWhiteSpace(iconFile))
                {
                    PropStoreSetString(propStore, PKEY_AppUserModel_RelaunchIconResource, $"{iconFile},{iconIndex}");
                }
                PropStoreSetString(propStore, PKEY_AppUserModel_ID, aumid);
                PropStoreCommit(propStore);
            }

            if (QueryInterface(shellLink, IID_IPersistFile, out persistFile) != 0 || persistFile == 0)
            {
                return false;
            }
            var pfVtbl = *(nint**)persistFile;
            var save = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)pfVtbl[6];
            fixed (char* pLnk = lnkPath)
            {
                hr = save(persistFile, pLnk, 1);
                if (hr != 0)
                {
                    Thread.Sleep(50);
                    hr = save(persistFile, pLnk, 1);
                }
            }
            if (hr != 0)
            {
                onLog?.Invoke($"ショートカット保存失敗: {lnkPath} (hr=0x{hr:X8})");
                return false;
            }
            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW, lnkPath, 0);
            return true;
        }
        catch (Exception ex)
        {
            onLog?.Invoke($"ショートカット作成例外: {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(persistFile);
            ReleaseCom(propStore);
            ReleaseCom(shellLink);
            if (needUninit) NativeMethods.CoUninitialize();
        }
    }

    /// <summary>
    /// 既存 .lnk（スタートメニュー / タスクバーピン留め）のアイコン参照だけを差し替える。
    /// 既に同じ (iconFile, iconIndex) を指している場合は無書き込みで false を返す。
    /// </summary>
    public static bool UpdateShortcutIcon(string lnkPath, string iconFile, int iconIndex = 0, Action<string>? onLog = null)
    {
        if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath) || string.IsNullOrWhiteSpace(iconFile))
        {
            return false;
        }

        var coInitHr = NativeMethods.CoInitializeEx(0, COINIT_APARTMENTTHREADED);
        var needUninit = coInitHr == 0 || coInitHr == 1;
        nint shellLink = 0;
        nint persistFile = 0;
        nint propStore = 0;
        try
        {
            var clsid = CLSID_ShellLink;
            var iidLink = IID_IShellLinkW;
            if (NativeMethods.CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iidLink, out shellLink) != 0 || shellLink == 0)
            {
                return false;
            }
            if (QueryInterface(shellLink, IID_IPersistFile, out persistFile) != 0 || persistFile == 0)
            {
                return false;
            }

            var pfVtbl = *(nint**)persistFile;
            var load = (delegate* unmanaged[Stdcall]<nint, char*, uint, int>)pfVtbl[5];
            var save = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)pfVtbl[6];

            int hr;
            fixed (char* pLnk = lnkPath)
            {
                hr = load(persistFile, pLnk, STGM_READWRITE);
            }
            if (hr != 0) return false;

            var slVtbl = *(nint**)shellLink;
            var getIconLoc = (delegate* unmanaged[Stdcall]<nint, char*, int, int*, int>)slVtbl[16];
            var setIconLoc = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)slVtbl[17];

            var curBuf = stackalloc char[520];
            new Span<char>(curBuf, 520).Clear();
            var curIdx = 0;
            if (getIconLoc(shellLink, curBuf, 520, &curIdx) == 0)
            {
                curBuf[519] = '\0';
                var curPath = new string(curBuf);
                if (string.Equals(curPath, iconFile, StringComparison.OrdinalIgnoreCase) && curIdx == iconIndex)
                {
                    return false;
                }
            }

            fixed (char* pIcon = iconFile)
            {
                if (setIconLoc(shellLink, pIcon, iconIndex) != 0) return false;
            }

            if (QueryInterface(shellLink, IID_IPropertyStore, out propStore) == 0 && propStore != 0)
            {
                PropStoreSetString(propStore, PKEY_AppUserModel_RelaunchIconResource, $"{iconFile},{iconIndex}");
                PropStoreCommit(propStore);
            }

            fixed (char* pLnk = lnkPath)
            {
                hr = save(persistFile, pLnk, 1);
                if (hr != 0)
                {
                    Thread.Sleep(50);
                    hr = save(persistFile, pLnk, 1);
                }
            }
            if (hr != 0) return false;

            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW, lnkPath, 0);
            return true;
        }
        catch (Exception ex)
        {
            onLog?.Invoke($"ショートカットアイコン更新例外 ({lnkPath}): {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(propStore);
            ReleaseCom(persistFile);
            ReleaseCom(shellLink);
            if (needUninit) NativeMethods.CoUninitialize();
        }
    }

    /// <summary>
    /// タスクバーはボタン作成時に RelaunchIconResource を確定させ、同じ AUMID のまま値を変えても再評価しない。
    /// ITaskbarList でボタンだけを作り直し、ウィンドウを隠さずに新しいアイコンを拾わせる。
    /// </summary>
    public static bool RecreateTaskbarButton(nint hwnd)
    {
        if (hwnd == 0 || !NativeMethods.IsWindowVisible(hwnd)) return false;
        var clsid = CLSID_TaskbarList;
        var iid = IID_ITaskbarList;
        if (NativeMethods.CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out var list) != 0 || list == 0)
        {
            return false;
        }
        try
        {
            var vtbl = *(nint**)list;
            var hrInit = (delegate* unmanaged[Stdcall]<nint, int>)vtbl[3];
            var addTab = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[4];
            var deleteTab = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[5];
            if (hrInit(list) != 0 || deleteTab(list, hwnd) != 0) return false;
            return addTab(list, hwnd) == 0;
        }
        finally
        {
            ReleaseCom(list);
        }
    }

    public static void NotifyShellAssocChanged()
    {
        try
        {
            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_ASSOCCHANGED, NativeMethods.SHCNF_IDLIST, null, 0);
        }
        catch { }
    }
}
