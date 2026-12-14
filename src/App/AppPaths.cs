using LiltSpace.Core.Settings;
using LiltSpace.Win32;

namespace LiltSpace.App;

public static class AppPaths
{
    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiltSpace");

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string LogPath => Path.Combine(DataDir, "log.txt");
    public static string SessionLayoutPath => Path.Combine(DataDir, "session-layout.json");
    public static string UpdatesDir => Path.Combine(DataDir, "updates");

    public static string JournalPath(int sessionId) =>
        Path.Combine(DataDir, $"recovery-session{sessionId}.json");

    public static string ThemedIconPath(string themeId) =>
        Path.Combine(DataDir, $"app-{AppSettings.NormalizeTheme(themeId)}.ico");

    public static string CompatIconPath => Path.Combine(DataDir, "app.ico");

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiltSpace");

    public static string InstalledExePath => Path.Combine(InstallDir, "LiltSpace.exe");

    public static string StartMenuShortcutPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs", "LiltSpace.lnk");

    public static string TaskbarPinnedShortcutPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar", "LiltSpace.lnk");

    public static int GetCurrentSessionId()
    {
        try
        {
            if (NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var sid))
            {
                return (int)sid;
            }
        }
        catch { }
        return 0;
    }

    public static string? GetCurrentLogonLuid() => Win32ProcessAccess.GetCurrentLogonLuid();

    public static string GetCurrentExePath() => Environment.ProcessPath ?? "";
}
