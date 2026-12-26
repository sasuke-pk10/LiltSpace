using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Core.Tests;

public sealed class SettingsAndRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public SettingsAndRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ws-exe-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void Hotkey_Parses_And_Formats_Arrows_Cleanly()
    {
        Assert.True(Hotkey.TryParse("Ctrl+Alt+Up", out var up, out var err));
        Assert.Null(err);
        Assert.Equal("Ctrl+Alt+↑", up!.DisplayText);
        Assert.Equal("Ctrl+Alt+Shift+←", Hotkey.FormatDisplay("Ctrl+Alt+Shift+Left"));
        Assert.Equal("Ctrl+Alt+→", Hotkey.FormatDisplay("Ctrl+Alt+right"));
        Assert.Equal("Ctrl+Alt+↓", Hotkey.FormatDisplay("Ctrl+Alt+Down"));
        Assert.Equal("Ctrl+Alt+N", Hotkey.FormatDisplay("Ctrl+Alt+N"));
        Assert.Equal("", Hotkey.FormatDisplay("   "));

        Assert.False(Hotkey.TryParse("Ctrl+F12", out _, out var f12Err));
        Assert.Contains("F12", f12Err);
    }

    [Fact]
    public void Only_The_Launch_That_Creates_The_Settings_File_Counts_As_The_First_Run()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        Assert.True(SettingsStore.Load(path).IsFirstRun);
        Assert.False(SettingsStore.Load(path).IsFirstRun);

        File.WriteAllText(path, "{ broken");
        Assert.False(SettingsStore.Load(path).IsFirstRun);

        // 設定を書けない環境で、起動のたびに案内を出さない
        var file = Path.Combine(_tempDir, "not-a-folder");
        File.WriteAllText(file, "");
        Assert.False(SettingsStore.Load(Path.Combine(file, "settings.json")).IsFirstRun);
    }

    [Fact]
    public void SettingsStore_Loads_6Themes_Migrates_Legacy_Aliases_And_Saves_HideMode_And_RecentThemes()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        var first = SettingsStore.Load(path);
        Assert.Empty(first.Problems);
        Assert.Equal("cobalt", first.Settings.Theme);
        Assert.True(first.Settings.RestoreLayoutOnRestart);
        Assert.Equal("minimize", first.Settings.HideMode);
        Assert.Equal((0, "standard"), (first.Settings.TouchpadSwipeFingers, first.Settings.TouchpadSwipeTravel));
        Assert.Equal(6, AppSettings.ValidThemes.Count);
        Assert.True(first.Settings.EffectiveAutoUpdate.Enabled);
        Assert.Equal(6, first.Settings.EffectiveAutoUpdate.IntervalHours);
        Assert.True(File.Exists(path));

        foreach (var tid in AppSettings.ValidThemes)
        {
            Assert.True(SettingsStore.SaveTheme(path, tid, AppSettings.PushRecentTheme([], tid)));
            var reloaded = SettingsStore.Load(path);
            Assert.Empty(reloaded.Problems);
            Assert.Equal(tid, reloaded.Settings.Theme);
            Assert.Equal([tid], reloaded.Settings.EffectiveRecentThemes);
            Assert.Equal("Ctrl+Alt+Up", reloaded.Settings.Hotkeys[HotkeyAction.ToggleMissionControl].Text);
        }

        // 旧 11 テーマ ID の無警告マイグレーション検証
        foreach (var (legacy, expected) in AppSettings.LegacyThemeAliases)
        {
            File.WriteAllText(path, $$"""{"theme": "{{legacy}}", "HideMode": "HIDE", "recentThemes": ["sakura", "paint", "unknown", "sakura"]}""");
            var migrated = SettingsStore.Load(path);
            Assert.Empty(migrated.Problems);
            Assert.Equal(expected, migrated.Settings.Theme);
            Assert.Equal("hide", migrated.Settings.HideMode);
            Assert.Equal(["plum", "cobalt"], migrated.Settings.EffectiveRecentThemes);
        }

        // 不正 hide_mode と不正テーマ
        File.WriteAllText(path, """{"theme": "not_a_theme", "hide_mode": "cloak", "touchpad_swipe_fingers": 5, "auto_update": {"enabled": false, "interval_hours": 12}}""");
        var badVals = SettingsStore.Load(path);
        Assert.Equal(3, badVals.Problems.Count);
        Assert.Equal(0, badVals.Settings.TouchpadSwipeFingers);
        Assert.Equal("cobalt", badVals.Settings.Theme);
        Assert.Equal("minimize", badVals.Settings.HideMode);
        Assert.False(badVals.Settings.EffectiveAutoUpdate.Enabled);
        Assert.Equal(12, badVals.Settings.EffectiveAutoUpdate.IntervalHours);

        // SaveAll で全設定を往復保存できること
        var toSave = badVals.Settings with
        {
            Theme = "violet",
            HideMode = AppSettings.HideModeHide,
            TouchpadSwipeFingers = 4,
            TouchpadSwipeTravel = AppSettings.SwipeTravelLong,
            RecentThemes = ["violet", "forest"],
            AutoUpdate = new AutoUpdateSettings(Enabled: true, IntervalHours: 24, Repo: "sasuke-pk10/LiltSpace"),
        };
        Assert.True(SettingsStore.SaveAll(path, toSave));
        var afterSave = SettingsStore.Load(path);
        Assert.Empty(afterSave.Problems);
        Assert.Equal("violet", afterSave.Settings.Theme);
        Assert.Equal("hide", afterSave.Settings.HideMode);
        Assert.Equal((4, "long"), (afterSave.Settings.TouchpadSwipeFingers, afterSave.Settings.TouchpadSwipeTravel));
        Assert.Equal(["violet", "forest"], afterSave.Settings.EffectiveRecentThemes);
        Assert.True(afterSave.Settings.EffectiveAutoUpdate.Enabled);
        Assert.Equal(24, afterSave.Settings.EffectiveAutoUpdate.IntervalHours);

        // 不正テーマと非オブジェクト JSON を安全拒否（既存ファイル非破壊）
        Assert.False(SettingsStore.SaveTheme(path, "invalid_theme"));
        File.WriteAllText(path, "[]");
        Assert.False(SettingsStore.SaveTheme(path, "cobalt"));
        Assert.Equal("[]", File.ReadAllText(path));
    }

    [Fact]
    public void RecoveryJournal_Write_Read_VersionCompat_Clear_And_Corrupt_Preservation()
    {
        var path = Path.Combine(_tempDir, "recovery-session1.json");
        var journal = new RecoveryJournal(path);
        var w1 = new WindowRef(101, 42, "Notepad");
        var w2 = new WindowRef(202, 43, "Chrome_WidgetWin_1");

        journal.Write([w1, w2]);
        var raw = File.ReadAllText(path);
        Assert.Contains("\"Version\": 1", raw);
        var ok = journal.Read();
        Assert.Equal(JournalStatus.Ok, ok.Status);
        Assert.Equal([w1, w2], ok.Windows);
        Assert.Equal(0, ok.InvalidEntries);

        // 旧 v1.2.0 形式（Version 省略・小文字 windows）の後方互換読み込み
        File.WriteAllText(path, """{"windows": [{"handle": 303, "processId": 55, "className": "App"}, {"handle": 0, "processId": 55, "className": "Bad"}]}""");
        var legacy = journal.Read();
        Assert.Equal(JournalStatus.Ok, legacy.Status);
        Assert.Equal([new WindowRef(303, 55, "App")], legacy.Windows);
        Assert.Equal(1, legacy.InvalidEntries);

        // 未知の Version は破損扱いとして退避
        File.WriteAllText(path, """{"Version": 99, "Windows": []}""");
        var futureVer = journal.Read();
        Assert.Equal(JournalStatus.Corrupted, futureVer.Status);
        Assert.NotNull(futureVer.PreservedPath);

        // .tmp 掃除を含む Clear
        File.WriteAllText(path + ".tmp", "stale");
        journal.Write([w1]);
        journal.Clear();
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Empty(journal.Read().Windows);

        File.WriteAllText(path, "{ broken json");
        var bad = journal.Read();
        Assert.Equal(JournalStatus.Corrupted, bad.Status);
        Assert.NotNull(bad.PreservedPath);
        Assert.True(File.Exists(bad.PreservedPath!));
    }
}
