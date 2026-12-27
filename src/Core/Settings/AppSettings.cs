using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiltSpace.Core.Settings;

public enum HotkeyAction
{
    SwitchLeft,
    SwitchRight,
    MoveWindowLeft,
    MoveWindowRight,
    AddSpace,
    RemoveSpace,
    ToggleMissionControl,
}

public sealed record AutoUpdateSettings(
    bool Enabled = true,
    int IntervalHours = AutoUpdateSettings.DefaultIntervalHours,
    string Repo = AutoUpdateSettings.DefaultRepo)
{
    public const int DefaultIntervalHours = 6;
    public const int MaxIntervalHours = 168;
    public const string DefaultRepo = "sasuke-pk10/LiltSpace";

    public static AutoUpdateSettings Default { get; } = new();

    public static bool IsValidRepoSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        var parts = slug.Trim().Split('/');
        if (parts.Length != 2) return false;
        foreach (var p in parts)
        {
            if (p.Length is < 1 or > 100) return false;
            if (p is "." or ".." || p.StartsWith('.') || p.EndsWith('.')) return false;
            foreach (var c in p)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
            }
        }
        return true;
    }
}

public sealed record AppSettings(
    IReadOnlyDictionary<HotkeyAction, Hotkey> Hotkeys,
    string Theme = AppSettings.DefaultTheme,
    bool RestoreLayoutOnRestart = true,
    string TargetMonitorMode = AppSettings.MonitorModeCursor,
    string HideMode = AppSettings.DefaultHideMode,
    IReadOnlyList<string>? RecentThemes = null,
    AutoUpdateSettings? AutoUpdate = null,
    int TouchpadSwipeFingers = 0,
    string TouchpadSwipeTravel = AppSettings.SwipeTravelStandard)
{
    public const string DefaultTheme = "cobalt";
    public const string MonitorModeCursor = "cursor";
    public const string MonitorModeActiveWindow = "active_window";
    public const string HideModeMinimize = "minimize";
    public const string HideModeHide = "hide";
    public const string DefaultHideMode = HideModeMinimize;
    public const int RecentThemesLimit = 8;

    /// <summary>スペースを切り替える横スワイプの指の本数として選べる値。0 はオフ。</summary>
    public static readonly IReadOnlyList<int> ValidTouchpadSwipeFingers = [0, 3, 4];

    /// <summary>隣のスペースまで動かすのに必要な、指の移動量。</summary>
    public const string SwipeTravelShort = "short";
    public const string SwipeTravelStandard = "standard";
    public const string SwipeTravelLong = "long";
    public static readonly IReadOnlyList<string> ValidTouchpadSwipeTravels = [SwipeTravelShort, SwipeTravelStandard, SwipeTravelLong];

    public static readonly IReadOnlyList<string> ValidThemes =
        ["cobalt", "forest", "matcha", "violet", "plum", "slate"];

    public static readonly IReadOnlyList<string> ValidHideModes =
        [HideModeMinimize, HideModeHide];

    /// <summary>
    /// v1.2 までの 12 テーマ ID → v1.3+ の精選 6 テーマへの無警告マイグレーション表。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyThemeAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["paint"] = "cobalt",
            ["nord"] = "cobalt",
            ["ai"] = "cobalt",
            ["terminal"] = "forest",
            ["pao"] = "matcha",
            ["citrus"] = "matcha",
            ["nebula"] = "violet",
            ["pastel"] = "violet",
            ["sakura"] = "plum",
            ["sunset"] = "plum",
            ["mono"] = "slate",
        };

    public IReadOnlyList<string> EffectiveRecentThemes => RecentThemes ?? [];

    public AutoUpdateSettings EffectiveAutoUpdate => AutoUpdate ?? AutoUpdateSettings.Default;

    public static string NormalizeTargetMonitorMode(string? mode) =>
        string.Equals(mode?.Trim(), MonitorModeActiveWindow, StringComparison.OrdinalIgnoreCase)
            ? MonitorModeActiveWindow
            : MonitorModeCursor;

    public static string NormalizeHideMode(string? mode) =>
        string.Equals(mode?.Trim(), HideModeHide, StringComparison.OrdinalIgnoreCase)
            ? HideModeHide
            : DefaultHideMode;

    public static int NormalizeTouchpadSwipeFingers(int fingers) =>
        ValidTouchpadSwipeFingers.Contains(fingers) ? fingers : 0;

    public static string NormalizeTouchpadSwipeTravel(string? travel) =>
        ValidTouchpadSwipeTravels.FirstOrDefault(v => string.Equals(v, travel?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? SwipeTravelStandard;

    public static double TouchpadSwipeTravelMm(string travel) => travel switch
    {
        SwipeTravelShort => 60,
        SwipeTravelLong => 100,
        _ => 80,
    };

    public static string? CanonicalThemeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var key = raw.Trim().ToLowerInvariant();
        if (LegacyThemeAliases.TryGetValue(key, out var mapped))
        {
            key = mapped;
        }
        return ValidThemes.Contains(key, StringComparer.Ordinal) ? key : null;
    }

    public static string NormalizeTheme(string? theme) =>
        CanonicalThemeId(theme) ?? DefaultTheme;

    public static IReadOnlyList<string> NormalizeRecentThemes(IEnumerable<string?>? raw)
    {
        if (raw is null)
        {
            return [];
        }
        var list = new List<string>(RecentThemesLimit);
        foreach (var item in raw)
        {
            var key = CanonicalThemeId(item);
            if (key is not null && !list.Contains(key, StringComparer.Ordinal))
            {
                list.Add(key);
                if (list.Count >= RecentThemesLimit)
                {
                    break;
                }
            }
        }
        return list;
    }

    public static IReadOnlyList<string> PushRecentTheme(IEnumerable<string>? recent, string theme)
    {
        var key = CanonicalThemeId(theme);
        var combined = new List<string?>();
        if (key is not null)
        {
            combined.Add(key);
        }
        if (recent is not null)
        {
            foreach (var r in recent)
            {
                combined.Add(r);
            }
        }
        return NormalizeRecentThemes(combined);
    }

    public static readonly IReadOnlyDictionary<HotkeyAction, string> DefaultHotkeyTexts =
        new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.SwitchLeft] = "Ctrl+Alt+Left",
            [HotkeyAction.SwitchRight] = "Ctrl+Alt+Right",
            [HotkeyAction.MoveWindowLeft] = "Ctrl+Alt+Shift+Left",
            [HotkeyAction.MoveWindowRight] = "Ctrl+Alt+Shift+Right",
            [HotkeyAction.AddSpace] = "Ctrl+Alt+N",
            [HotkeyAction.RemoveSpace] = "Ctrl+Alt+W",
            [HotkeyAction.ToggleMissionControl] = "Ctrl+Alt+Up",
        };

    public static AppSettings Defaults()
    {
        var map = new Dictionary<HotkeyAction, Hotkey>();
        foreach (var (action, text) in DefaultHotkeyTexts)
        {
            if (Hotkey.TryParse(text, out var hk, out _) && hk is not null)
            {
                map[action] = hk;
            }
        }
        return new AppSettings(
            map,
            DefaultTheme,
            RestoreLayoutOnRestart: true,
            TargetMonitorMode: MonitorModeCursor,
            HideMode: DefaultHideMode,
            RecentThemes: [],
            AutoUpdate: AutoUpdateSettings.Default);
    }
}

/// <param name="IsFirstRun">設定ファイルがなく、いま既定値で作った。書き込めない環境では、起動のたびに初回とみなさないよう false。</param>
public sealed record SettingsLoadResult(AppSettings Settings, IReadOnlyList<string> Problems, bool IsFirstRun = false);

public static class SettingsStore
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static SettingsLoadResult Load(string path)
    {
        if (!File.Exists(path))
        {
            var created = false;
            try
            {
                WriteDefaults(path);
                created = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new SettingsLoadResult(AppSettings.Defaults(), [], IsFirstRun: created);
        }

        var problems = new List<string>();
        JsonDocument doc;
        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
            doc = JsonDocument.Parse(raw, ReadOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            problems.Add($"設定ファイルを読めなかったため既定値を使います: {ex.Message}");
            return new SettingsLoadResult(AppSettings.Defaults(), problems);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                problems.Add("設定ファイルのルートがオブジェクトではないため既定値を使います");
                return new SettingsLoadResult(AppSettings.Defaults(), problems);
            }

            var defaults = AppSettings.Defaults();
            var hotkeys = new Dictionary<HotkeyAction, Hotkey>(defaults.Hotkeys);
            var theme = AppSettings.DefaultTheme;
            var restoreLayout = true;
            var targetMonitorMode = AppSettings.MonitorModeCursor;
            var hideMode = AppSettings.DefaultHideMode;
            IReadOnlyList<string> recentThemes = [];
            var autoUpdate = AutoUpdateSettings.Default;
            var touchpadSwipeFingers = 0;
            var touchpadSwipeTravel = AppSettings.SwipeTravelStandard;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var nameLower = prop.Name.ToLowerInvariant();
                if (nameLower == "theme")
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var canonical = AppSettings.CanonicalThemeId(prop.Value.GetString());
                        if (canonical is not null)
                        {
                            theme = canonical;
                        }
                        else
                        {
                            problems.Add(
                                $"theme は {string.Join(" / ", AppSettings.ValidThemes)} のいずれかである必要があります。既定値（{AppSettings.DefaultTheme}）を使います");
                        }
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        problems.Add(
                            $"theme は {string.Join(" / ", AppSettings.ValidThemes)} のいずれかである必要があります。既定値（{AppSettings.DefaultTheme}）を使います");
                    }
                }
                else if (nameLower is "restore_layout_on_restart" or "restorelayoutonrestart")
                {
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        restoreLayout = prop.Value.GetBoolean();
                    }
                }
                else if (nameLower is "target_monitor_mode" or "targetmonitormode")
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        targetMonitorMode = AppSettings.NormalizeTargetMonitorMode(prop.Value.GetString());
                    }
                }
                else if (nameLower is "touchpad_swipe_fingers" or "touchpadswipefingers")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var fingers) &&
                        AppSettings.ValidTouchpadSwipeFingers.Contains(fingers))
                    {
                        touchpadSwipeFingers = fingers;
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        problems.Add(
                            $"touchpad_swipe_fingers は {string.Join(" / ", AppSettings.ValidTouchpadSwipeFingers)} のいずれかである必要があります。既定値（0: オフ）を使います");
                    }
                }
                else if (nameLower is "touchpad_swipe_travel" or "touchpadswipetravel")
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        touchpadSwipeTravel = AppSettings.NormalizeTouchpadSwipeTravel(prop.Value.GetString());
                    }
                }
                else if (nameLower is "hide_mode" or "hidemode")
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var v = prop.Value.GetString()?.Trim().ToLowerInvariant() ?? "";
                        if (AppSettings.ValidHideModes.Contains(v, StringComparer.Ordinal))
                        {
                            hideMode = AppSettings.NormalizeHideMode(v);
                        }
                        else
                        {
                            problems.Add(
                                $"hide_mode は {string.Join(" / ", AppSettings.ValidHideModes)} のいずれかである必要があります。既定値（{AppSettings.DefaultHideMode}）を使います");
                        }
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        problems.Add(
                            $"hide_mode は {string.Join(" / ", AppSettings.ValidHideModes)} のいずれかである必要があります。既定値（{AppSettings.DefaultHideMode}）を使います");
                    }
                }
                else if (nameLower is "recent_themes" or "recentthemes")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        var items = new List<string?>();
                        foreach (var el in prop.Value.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.String)
                            {
                                items.Add(el.GetString());
                            }
                        }
                        recentThemes = AppSettings.NormalizeRecentThemes(items);
                    }
                }
                else if (nameLower is "auto_update" or "autoupdate")
                {
                    autoUpdate = ParseAutoUpdate(prop.Value, problems);
                }
                else if (nameLower == "hotkeys" && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    var parsedCustom = new Dictionary<HotkeyAction, Hotkey>();

                    foreach (var hkProp in prop.Value.EnumerateObject())
                    {
                        if (!Enum.TryParse<HotkeyAction>(hkProp.Name, ignoreCase: true, out var action))
                        {
                            problems.Add($"不明なホットキー項目 \"{hkProp.Name}\" を無視しました");
                            continue;
                        }
                        if (hkProp.Value.ValueKind != JsonValueKind.String)
                        {
                            problems.Add($"{action} の値が文字列ではないため既定値を使います");
                            continue;
                        }
                        var rawText = hkProp.Value.GetString();
                        if (!Hotkey.TryParse(rawText, out var parsed, out var err) || parsed is null)
                        {
                            problems.Add($"{action}: {err}");
                            continue;
                        }
                        parsedCustom[action] = parsed;
                    }

                    var candidate = new Dictionary<HotkeyAction, Hotkey>(hotkeys);
                    foreach (var (action, hk) in parsedCustom)
                    {
                        candidate[action] = hk;
                    }

                    var usedKeys = new Dictionary<(HotkeyModifiers, uint), HotkeyAction>();
                    foreach (var (action, hk) in candidate)
                    {
                        if (!parsedCustom.ContainsKey(action))
                        {
                            usedKeys[(hk.Modifiers, hk.VirtualKey)] = action;
                        }
                    }
                    foreach (var (action, hk) in parsedCustom)
                    {
                        var sig = (hk.Modifiers, hk.VirtualKey);
                        if (usedKeys.TryGetValue(sig, out var dup))
                        {
                            problems.Add($"{action} のホットキー {hk.DisplayText} が {dup} と重複しているため既定値を使います");
                        }
                        else
                        {
                            usedKeys[sig] = action;
                            hotkeys[action] = hk;
                        }
                    }
                }
                else if (nameLower == "hotkeys" && prop.Value.ValueKind != JsonValueKind.Null)
                {
                    problems.Add("hotkeys はオブジェクトである必要があります。既定値を使います");
                }
            }

            return new SettingsLoadResult(
                new AppSettings(hotkeys, theme, restoreLayout, targetMonitorMode, hideMode, recentThemes, autoUpdate, touchpadSwipeFingers, touchpadSwipeTravel),
                problems);
        }
    }

    private static AutoUpdateSettings ParseAutoUpdate(JsonElement el, List<string> problems)
    {
        if (el.ValueKind == JsonValueKind.Null)
        {
            return AutoUpdateSettings.Default;
        }
        if (el.ValueKind != JsonValueKind.Object)
        {
            problems.Add("auto_update はオブジェクトである必要があります。既定値を使います");
            return AutoUpdateSettings.Default;
        }

        var enabled = true;
        var intervalHours = AutoUpdateSettings.DefaultIntervalHours;
        var repo = AutoUpdateSettings.DefaultRepo;

        foreach (var p in el.EnumerateObject())
        {
            var k = p.Name.ToLowerInvariant();
            if (k == "enabled")
            {
                if (p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    enabled = p.Value.GetBoolean();
                }
                else
                {
                    problems.Add("auto_update.enabled は真偽値である必要があります。既定値を使います");
                }
            }
            else if (k is "interval_hours" or "intervalhours")
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var iv) && iv >= 1)
                {
                    intervalHours = Math.Min(AutoUpdateSettings.MaxIntervalHours, iv);
                }
                else
                {
                    problems.Add("auto_update.interval_hours は 1 以上の整数である必要があります。既定値を使います");
                }
            }
            else if (k == "repo")
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    var s = p.Value.GetString()?.Trim() ?? "";
                    if (IsValidRepoSlug(s))
                    {
                        repo = s;
                    }
                }
            }
        }

        return new AutoUpdateSettings(enabled, intervalHours, repo);
    }

    public static bool IsValidRepoSlug(string? slug) => AutoUpdateSettings.IsValidRepoSlug(slug);

    public static void WriteDefaults(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var root = new JsonObject
        {
            ["theme"] = AppSettings.DefaultTheme,
            ["restore_layout_on_restart"] = true,
            ["target_monitor_mode"] = AppSettings.MonitorModeCursor,
            ["hide_mode"] = AppSettings.DefaultHideMode,
            ["touchpad_swipe_fingers"] = 0,
            ["hotkeys"] = BuildDefaultHotkeysNode(),
            ["auto_update"] = BuildAutoUpdateNode(AutoUpdateSettings.Default),
        };
        WriteAtomicJson(path, root);
    }

    public static bool SaveAll(string path, AppSettings settings)
    {
        var hkObj = new JsonObject();
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            if (settings.Hotkeys.TryGetValue(action, out var hk))
            {
                hkObj[action.ToString()] = hk.Text;
            }
            else if (AppSettings.DefaultHotkeyTexts.TryGetValue(action, out var defTxt))
            {
                hkObj[action.ToString()] = defTxt;
            }
        }

        var recentArr = new JsonArray();
        foreach (var r in AppSettings.NormalizeRecentThemes(settings.EffectiveRecentThemes))
        {
            recentArr.Add((JsonNode?)JsonValue.Create(r));
        }

        var root = new JsonObject
        {
            ["theme"] = AppSettings.NormalizeTheme(settings.Theme),
            ["restore_layout_on_restart"] = settings.RestoreLayoutOnRestart,
            ["target_monitor_mode"] = AppSettings.NormalizeTargetMonitorMode(settings.TargetMonitorMode),
            ["hide_mode"] = AppSettings.NormalizeHideMode(settings.HideMode),
            ["touchpad_swipe_fingers"] = AppSettings.NormalizeTouchpadSwipeFingers(settings.TouchpadSwipeFingers),
            ["touchpad_swipe_travel"] = AppSettings.NormalizeTouchpadSwipeTravel(settings.TouchpadSwipeTravel),
            ["recent_themes"] = recentArr,
            ["hotkeys"] = hkObj,
            ["auto_update"] = BuildAutoUpdateNode(settings.EffectiveAutoUpdate),
        };

        try
        {
            WriteAtomicJson(path, root);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool SaveTheme(string path, string theme, IEnumerable<string>? recentThemes = null)
    {
        var canonical = AppSettings.CanonicalThemeId(theme);
        if (canonical is null)
        {
            return false;
        }

        JsonObject root;
        if (File.Exists(path))
        {
            try
            {
                var raw = File.ReadAllText(path, Encoding.UTF8);
                var parsed = JsonNode.Parse(raw, documentOptions: ReadOptions);
                if (parsed is not JsonObject obj)
                {
                    return false;
                }
                root = obj;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
        else
        {
            root = new JsonObject
            {
                ["restore_layout_on_restart"] = true,
                ["hide_mode"] = AppSettings.DefaultHideMode,
                ["hotkeys"] = BuildDefaultHotkeysNode(),
                ["auto_update"] = BuildAutoUpdateNode(AutoUpdateSettings.Default),
            };
        }

        foreach (var k in root.Select(kv => kv.Key).Where(k => k.Equals("theme", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            root.Remove(k);
        }
        root["theme"] = canonical;

        if (recentThemes is not null)
        {
            foreach (var k in root.Select(kv => kv.Key)
                .Where(k => k.Equals("recent_themes", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("recentThemes", StringComparison.OrdinalIgnoreCase))
                .ToList())
            {
                root.Remove(k);
            }
            var arr = new JsonArray();
            foreach (var r in AppSettings.NormalizeRecentThemes(recentThemes))
            {
                arr.Add((JsonNode?)JsonValue.Create(r));
            }
            root["recent_themes"] = arr;
        }

        try
        {
            WriteAtomicJson(path, root);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static JsonObject BuildAutoUpdateNode(AutoUpdateSettings au) => new()
    {
        ["enabled"] = au.Enabled,
        ["interval_hours"] = Math.Clamp(au.IntervalHours, 1, AutoUpdateSettings.MaxIntervalHours),
        ["repo"] = IsValidRepoSlug(au.Repo) ? au.Repo : AutoUpdateSettings.DefaultRepo,
    };

    private static JsonObject BuildDefaultHotkeysNode()
    {
        var obj = new JsonObject();
        foreach (var (action, text) in AppSettings.DefaultHotkeyTexts)
        {
            obj[action.ToString()] = text;
        }
        return obj;
    }

    private static void WriteAtomicJson(string path, JsonObject root)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
                {
                    root.WriteTo(writer);
                }
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch { }
            throw;
        }
    }
}
