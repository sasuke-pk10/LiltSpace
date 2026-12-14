using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;
using LiltSpace.Core.Settings;
using LiltSpace.Win32;

namespace LiltSpace.App;

/// <summary>
/// Windows ネイティブ統合ユーティリティ（MSI Per-User 配布前提・Python v1.4.1 準拠）。
/// - AUMID 登録 / スタートメニュー＆タスクバーピン留めショートカットの COM 管理
/// - テーマ別 .ico 生成（app-&lt;theme&gt;.ico + app.ico）と .lnk アイコン即時差し替え＋SHChangeNotify
/// - 自動起動（HKCU\Software\Microsoft\Windows\CurrentVersion\Run + StartupApproved\Run 連携・旧パス自動修復）
/// - 単一インスタンス間シグナル（設定画面前面表示）
/// </summary>
public static class WindowsInstaller
{
    public const string AppUserModelId = "LiltSpace.App";
    public const string AppDisplayName = "LiltSpace";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunValueName = "LiltSpace";

    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";

    public static void RegisterProcessAppUserModelId()
    {
        // MSIX パッケージ実行時は OS が自動で <PackageFamilyName>!App を割り当てるため上書きしない
        if (PackageIdentity.IsPackaged) return;
        try
        {
            NativeMethods.SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch { }
    }

    public static string ExtractExePathFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "";
        var s = commandLine.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : s.Trim('"');
        }
        var sp = s.IndexOf(' ');
        return sp > 0 ? s[..sp] : s;
    }

    public static bool IsRunningFromInstallDir()
    {
        // MSIX / Microsoft Store 配布時はストア管理の更新のみを使用する（Store ポリシー 10.2.5 準拠）
        if (PackageIdentity.IsPackaged) return false;
        try
        {
            var cur = AppPaths.GetCurrentExePath();
            if (string.IsNullOrWhiteSpace(cur)) return false;
            return string.Equals(Path.GetFullPath(cur), Path.GetFullPath(AppPaths.InstalledExePath), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string ResolvePreferredExePath()
    {
        var cur = AppPaths.GetCurrentExePath();
        if (!string.IsNullOrWhiteSpace(cur) && File.Exists(cur))
        {
            return Path.GetFullPath(cur);
        }
        if (File.Exists(AppPaths.InstalledExePath))
        {
            return Path.GetFullPath(AppPaths.InstalledExePath);
        }
        return cur;
    }

    public static bool IsStartupEnabled()
    {
        if (PackageIdentity.IsPackaged)
        {
            return PackageIdentity.IsStartupTaskEnabled();
        }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var raw = key?.GetValue(RunValueName) as string;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var exe = ExtractExePathFromCommandLine(raw);
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;

            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: false);
            if (approvedKey?.GetValue(RunValueName) is byte[] bytes && bytes.Length > 0)
            {
                if ((bytes[0] & 1) != 0) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// MSI 導入先（%LOCALAPPDATA%\Programs\LiltSpace\LiltSpace.exe）から起動された際、
    /// 旧ポータブル版や旧バージョンで登録されていた Run パスが別パスを指していれば最新インストール先へ自動修復する。
    /// </summary>
    public static void RepairStartupPathIfInstalled(FileLog? log = null)
    {
        if (PackageIdentity.IsPackaged || !IsRunningFromInstallDir()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            var raw = key?.GetValue(RunValueName) as string;
            if (string.IsNullOrWhiteSpace(raw)) return;

            // タスクマネージャーで明示的に無効化されている場合は触らない
            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: false);
            if (approvedKey?.GetValue(RunValueName) is byte[] bytes && bytes.Length > 0 && (bytes[0] & 1) != 0)
            {
                return;
            }

            var currentTarget = Path.GetFullPath(AppPaths.InstalledExePath);
            var registeredExe = ExtractExePathFromCommandLine(raw);
            if (!string.Equals(registeredExe, currentTarget, StringComparison.OrdinalIgnoreCase))
            {
                key!.SetValue(RunValueName, $"\"{currentTarget}\" --background", RegistryValueKind.String);
                log?.Info($"自動起動パスを MSI インストール先へ更新しました: {registeredExe} -> {currentTarget}");
            }
        }
        catch (Exception ex)
        {
            log?.Warn($"自動起動パスの修復に失敗しました: {ex.Message}");
        }
    }

    public static bool SetStartupEnabled(bool enabled, string? exePathOverride = null)
    {
        if (PackageIdentity.IsPackaged)
        {
            return PackageIdentity.SetStartupTaskEnabled(enabled);
        }
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key is null) return false;

            if (enabled)
            {
                var target = exePathOverride
                    ?? (File.Exists(AppPaths.InstalledExePath) ? AppPaths.InstalledExePath : AppPaths.GetCurrentExePath());
                if (string.IsNullOrWhiteSpace(target) || !File.Exists(target)) return false;

                key.SetValue(RunValueName, $"\"{Path.GetFullPath(target)}\" --background", RegistryValueKind.String);

                try
                {
                    using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
                    approvedKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                catch { }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                try
                {
                    using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
                    approvedKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                catch { }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// テーマ別 .ico（app-&lt;theme&gt;.ico + 互換 app.ico）を書き出し、スタートメニューおよびタスクバーピン留め .lnk のアイコンを同期する。
    /// </summary>
    public static string? ApplyThemeIcons(string themeId, FileLog? log = null)
    {
        var norm = AppSettings.NormalizeTheme(themeId);
        var themedIco = AppIconRenderer.WriteThemeIcons(AppPaths.DataDir, norm);
        if (string.IsNullOrWhiteSpace(themedIco))
        {
            log?.Warn($"テーマ別アイコンファイルの書き出しに失敗しました (theme={norm})");
            return null;
        }

        // MSIX パッケージではスタートメニューショートカットは OS 管理のため書き換えない
        if (PackageIdentity.IsPackaged)
        {
            return themedIco;
        }

        var updated = false;
        if (File.Exists(AppPaths.StartMenuShortcutPath))
        {
            if (ShellLinkHelper.UpdateShortcutIcon(AppPaths.StartMenuShortcutPath, themedIco, 0, msg => log?.Warn(msg)))
            {
                updated = true;
            }
        }
        if (File.Exists(AppPaths.TaskbarPinnedShortcutPath))
        {
            if (ShellLinkHelper.UpdateShortcutIcon(AppPaths.TaskbarPinnedShortcutPath, themedIco, 0, msg => log?.Warn(msg)))
            {
                updated = true;
            }
        }
        if (updated)
        {
            ShellLinkHelper.NotifyShellAssocChanged();
        }
        return themedIco;
    }

    public static string? GetThemeIconResource(string themeId)
    {
        var norm = AppSettings.NormalizeTheme(themeId);
        var themed = AppPaths.ThemedIconPath(norm);
        if (File.Exists(themed)) return $"{themed},0";
        if (File.Exists(AppPaths.CompatIconPath)) return $"{AppPaths.CompatIconPath},0";
        var exe = ResolvePreferredExePath();
        return string.IsNullOrWhiteSpace(exe) ? null : $"{exe},0";
    }

    public static (string Aumid, string RelaunchCommand, string DisplayName, string? IconResource) GetWindowRelaunchIdentity(string themeId)
    {
        var exe = ResolvePreferredExePath();
        var cmd = string.IsNullOrWhiteSpace(exe) ? "" : $"\"{exe}\" --settings";
        return (AppUserModelId, cmd, AppDisplayName, GetThemeIconResource(themeId));
    }

    /// <summary>
    /// スタートメニューの LiltSpace.lnk を管理する。
    /// 通常起動時は MSI インストール先から実行中（または既存 .lnk あり）の場合のみ同期し、ポータブル試用時の無断作成を防ぐ。
    /// forceCreate=true（ユーザーが「ショートカットの場所を開く」を押した時）は未作成でも作成する。
    /// </summary>
    public static bool EnsureStartMenuShortcut(string themeId, FileLog? log = null, bool forceCreate = false)
    {
        var themedIco = AppIconRenderer.WriteThemeIcons(AppPaths.DataDir, themeId);
        if (PackageIdentity.IsPackaged)
        {
            return !string.IsNullOrWhiteSpace(themedIco);
        }

        var lnkPath = AppPaths.StartMenuShortcutPath;

        if (File.Exists(lnkPath))
        {
            if (!string.IsNullOrWhiteSpace(themedIco))
            {
                ShellLinkHelper.UpdateShortcutIcon(lnkPath, themedIco, 0, msg => log?.Warn(msg));
            }
            return true;
        }

        if (!forceCreate && !IsRunningFromInstallDir())
        {
            return false;
        }

        var exe = ResolvePreferredExePath();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;

        return ShellLinkHelper.CreateShortcutWithIdentity(
            lnkPath,
            exe,
            arguments: "--settings",
            workingDir: Path.GetDirectoryName(exe) ?? "",
            description: "LiltSpace - モニター独立仮想スペース",
            iconFile: themedIco ?? exe,
            iconIndex: 0,
            aumid: AppUserModelId,
            relaunchCommand: $"\"{exe}\" --settings",
            relaunchDisplayName: AppDisplayName,
            onLog: msg => log?.Warn(msg));
    }

    public static (bool Ok, string Message) RevealStartMenuShortcut(string themeId, FileLog? log = null)
    {
        if (PackageIdentity.IsPackaged)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "shell:AppsFolder",
                    UseShellExecute = true,
                });
                return (true, "アプリ一覧を開きました（LiltSpace を右クリック → タスクバーにピン留め）");
            }
            catch (Exception ex)
            {
                log?.Warn($"アプリ一覧の表示に失敗しました: {ex.Message}");
                return (false, "アプリ一覧を開けませんでした");
            }
        }

        if (!EnsureStartMenuShortcut(themeId, log, forceCreate: true) || !File.Exists(AppPaths.StartMenuShortcutPath))
        {
            return (false, "スタートメニューショートカットを作成できませんでした");
        }
        try
        {
            Win32WindowControl.RevealInExplorer(AppPaths.StartMenuShortcutPath);
            return (true, "エクスプローラーでショートカットを表示しました（右クリック → タスクバーにピン留め）");
        }
        catch (Exception ex)
        {
            log?.Warn($"ショートカット表示に失敗しました: {ex.Message}");
            return (false, "エクスプローラーを開けませんでした");
        }
    }

    /// <summary>稼働中の LiltSpace へ設定画面を前面表示するようシグナルを送る（タスクバーアイコン再クリック用）。</summary>
    public static bool SignalRunningInstanceShowSettings()
    {
        var hwnd = NativeMethods.FindWindowW(null, Win32ResidentHost.ControlWindowTitle);
        if (hwnd == 0) return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || (int)pid == Environment.ProcessId) return false;
        try { NativeMethods.AllowSetForegroundWindow(pid); } catch { }
        return NativeMethods.PostMessageW(hwnd, NativeMethods.WM_SHOW_SETTINGS_SIGNAL, 0, 0);
    }

    public static void LaunchExecutable(string exePath, IReadOnlyList<string>? args = null, FileLog? log = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                UseShellExecute = false,
            };
            if (args is not null)
            {
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            log?.Warn($"実行ファイルの起動に失敗しました: {ex.Message}");
        }
    }
}
