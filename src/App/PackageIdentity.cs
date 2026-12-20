using System.Runtime.InteropServices;

namespace LiltSpace.App;

/// <summary>
/// MSIX パッケージ実行環境（Microsoft Store 等）の検出と StartupTask 制御。
/// WinRT / CsWinRT / Microsoft.Win32.Registry に依存せず純 Win32 P/Invoke のみで完結するため、
/// .NET 10 の PublishTrimmed=true 環境やクロスビルドでも警告ゼロで動作する。
/// </summary>
public static class PackageIdentity
{
    public const string StartupTaskId = "LiltSpaceStartup";

    internal const int ErrorSuccess = 0;
    internal const int ErrorInsufficientBuffer = 122;
    internal const int AppModelErrorNoPackage = 15700;

    // Windows.ApplicationModel.StartupTaskState 列挙値
    public const int StartupStateDisabled = 0;
    public const int StartupStateDisabledByUser = 1;
    public const int StartupStateEnabled = 2;
    public const int StartupStateDisabledByPolicy = 3;
    public const int StartupStateEnabledByPolicy = 4;

    // Windows 64bit では事前定義 HKEY は 32bit 符号付き値を符号拡張した 0xFFFFFFFF80000001
    internal static readonly nint HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_READ = 0x20019;
    private const uint KEY_READ_WRITE = 0x2001F;
    private const uint REG_DWORD = 4;

    private static readonly Lazy<bool> CachedIsPackaged = new(DetectIsPackaged);
    private static readonly Lazy<string?> CachedPackageFamilyName = new(DetectPackageFamilyName);

    /// <summary>単体テスト用のパッケージ実行判定上書き（通常は null）。</summary>
    internal static bool? IsPackagedOverride { get; set; }

    public static bool IsPackaged => IsPackagedOverride ?? CachedIsPackaged.Value;

    public static string? PackageFamilyName => IsPackaged ? CachedPackageFamilyName.Value : null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, char[]? packageFullName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint packageFullNameLength, char[]? packageFamilyName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyExW(
        nint hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        nint lpSecurityAttributes,
        out nint phkResult,
        out uint lpdwDisposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(
        nint hKey,
        string lpValueName,
        nint lpReserved,
        out uint lpType,
        out uint lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegSetValueExW(
        nint hKey,
        string lpValueName,
        uint reserved,
        uint dwType,
        ref uint lpData,
        uint cbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(nint hKey);

    private static bool DetectIsPackaged()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            uint len = 0;
            var rc = GetCurrentPackageFullName(ref len, null);
            return rc == ErrorInsufficientBuffer || rc == ErrorSuccess;
        }
        catch
        {
            return false;
        }
    }

    private static string? DetectPackageFamilyName()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            uint len = 0;
            var rc = GetCurrentPackageFamilyName(ref len, null);
            if (rc != ErrorInsufficientBuffer || len == 0) return null;
            var buf = new char[len];
            rc = GetCurrentPackageFamilyName(ref len, buf);
            if (rc != ErrorSuccess) return null;
            var pfn = new string(buf).TrimEnd('\0');
            return string.IsNullOrWhiteSpace(pfn) ? null : pfn;
        }
        catch
        {
            return null;
        }
    }

    public static string GetStartupTaskRegistryPath(string packageFamilyName, string taskId = StartupTaskId)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
            throw new ArgumentException("packageFamilyName must not be empty.", nameof(packageFamilyName));
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException("taskId must not be empty.", nameof(taskId));

        return $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{packageFamilyName}\{taskId}";
    }

    public static bool IsStateEnabled(int state) =>
        state == StartupStateEnabled || state == StartupStateEnabledByPolicy;

    public static bool IsStartupTaskEnabled(string taskId = StartupTaskId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var pfn = PackageFamilyName;
        if (string.IsNullOrWhiteSpace(pfn)) return false;

        if (RegOpenKeyExW(HKEY_CURRENT_USER, GetStartupTaskRegistryPath(pfn, taskId), 0, KEY_READ, out var hKey) != ErrorSuccess)
        {
            return false;
        }
        try
        {
            uint size = sizeof(uint);
            if (RegQueryValueExW(hKey, "State", 0, out var type, out var data, ref size) == ErrorSuccess && type == REG_DWORD)
            {
                return IsStateEnabled((int)data);
            }
            return false;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    public static bool SetStartupTaskEnabled(bool enabled, string taskId = StartupTaskId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var pfn = PackageFamilyName;
        if (string.IsNullOrWhiteSpace(pfn)) return false;

        if (RegCreateKeyExW(HKEY_CURRENT_USER, GetStartupTaskRegistryPath(pfn, taskId), 0, null, 0, KEY_READ_WRITE, 0, out var hKey, out _) != ErrorSuccess)
        {
            return false;
        }
        try
        {
            uint size = sizeof(uint);
            if (RegQueryValueExW(hKey, "State", 0, out var type, out var existing, ref size) == ErrorSuccess && type == REG_DWORD)
            {
                // グループポリシー強制状態は変更せず尊重する
                if ((int)existing == StartupStateDisabledByPolicy) return !enabled;
                if ((int)existing == StartupStateEnabledByPolicy) return enabled;
            }

            if (enabled)
            {
                uint stateVal = StartupStateEnabled;
                uint onceVal = 1;
                var rc1 = RegSetValueExW(hKey, "State", 0, REG_DWORD, ref stateVal, sizeof(uint));
                var rc2 = RegSetValueExW(hKey, "UserEnabledStartupOnce", 0, REG_DWORD, ref onceVal, sizeof(uint));
                return rc1 == ErrorSuccess && rc2 == ErrorSuccess;
            }
            else
            {
                uint stateVal = StartupStateDisabled;
                return RegSetValueExW(hKey, "State", 0, REG_DWORD, ref stateVal, sizeof(uint)) == ErrorSuccess;
            }
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }
}
