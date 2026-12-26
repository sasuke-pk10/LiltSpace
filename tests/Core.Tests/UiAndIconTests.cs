using System.Buffers.Binary;
using System.IO.Compression;
using LiltSpace.Core.Settings;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class UiAndIconTests
{
    [Fact]
    public void ThemeCatalog_Has_Six_Themes_And_Migrates_Legacy_Ids()
    {
        var all = ThemeCatalog.All();
        Assert.Equal(6, all.Count);
        Assert.Equal(["cobalt", "forest", "matcha", "violet", "plum", "slate"], all.Select(t => t.Id).ToArray());
        Assert.Equal("cobalt", ThemeCatalog.Normalize(null));
        Assert.Equal("cobalt", ThemeCatalog.Normalize("unknown-theme"));
        Assert.Equal("cobalt", ThemeCatalog.Normalize("paint"));
        Assert.Equal("cobalt", ThemeCatalog.Normalize("nord"));
        Assert.Equal("plum", ThemeCatalog.Normalize("  SAKURA "));
        Assert.Equal("slate", ThemeCatalog.Normalize("mono"));
        Assert.All(all, t => Assert.False(string.IsNullOrWhiteSpace(t.DisplayName)));
    }

    [Fact]
    public void MatteWave3_Icon_16px_Has_Crisp_Bars_Matte_Colors_And_Transparent_Gaps_For_All_Six_Themes()
    {
        foreach (var theme in ThemeCatalog.All())
        {
            var rgba = AppIconRenderer.RenderRgba(size: 16, supersample: 4, themeId: theme.Id);
            Assert.Equal(16 * 16 * 4, rgba.Length);

            byte Alpha(int x, int y) => rgba[(y * 16 + x) * 4 + 3];

            Assert.True(Alpha(3, 8) >= 250, $"theme={theme.Id} left bar not opaque");
            Assert.True(Alpha(8, 8) >= 250, $"theme={theme.Id} center bar not opaque");
            Assert.True(Alpha(13, 8) >= 250, $"theme={theme.Id} right bar not opaque");
            Assert.Equal(0, Alpha(5, 8));
            Assert.Equal(0, Alpha(10, 8));
            Assert.Equal(0, Alpha(0, 0));

            // マット質感確認（グロス白ハイライトや暗い縁取りが混入していないこと）
            var rgba64 = AppIconRenderer.RenderRgba(size: 64, supersample: 2, themeId: theme.Id);
            // 中央バー上部内部 (x=32, y=14) は IconCenter.Top〜Bottom の線形グラデーション上にある
            var idx = (14 * 64 + 32) * 4;
            var r = rgba64[idx];
            var g = rgba64[idx + 1];
            var b = rgba64[idx + 2];
            var a = rgba64[idx + 3];
            Assert.Equal(255, a);
            Assert.InRange(r, Math.Min(theme.IconCenter.Top.R, theme.IconCenter.Bottom.R) - 2, Math.Max(theme.IconCenter.Top.R, theme.IconCenter.Bottom.R) + 2);
            Assert.InRange(g, Math.Min(theme.IconCenter.Top.G, theme.IconCenter.Bottom.G) - 2, Math.Max(theme.IconCenter.Top.G, theme.IconCenter.Bottom.G) + 2);
            Assert.InRange(b, Math.Min(theme.IconCenter.Top.B, theme.IconCenter.Bottom.B) - 2, Math.Max(theme.IconCenter.Top.B, theme.IconCenter.Bottom.B) + 2);
        }
    }

    [Fact]
    public void BuildIcoBytes_Produces_Valid_MultiRes_PngInIco_And_Matches_Bundled_AppIco()
    {
        var ico = AppIconRenderer.BuildIcoBytes("cobalt", AppIconRenderer.EmbeddedIcoSizes);
        Assert.True(ico.Length > 1000);
        // ICONDIR: reserved=0, type=1, count=6
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2, 2)));
        Assert.Equal(6, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4, 2)));

        // 各エントリの先頭オフセットに PNG シグネチャ (89 50 4E 47) があること
        for (var i = 0; i < 6; i++)
        {
            var entryOffset = 6 + i * 16;
            var imgOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(ico.AsSpan(entryOffset + 12, 4));
            Assert.Equal(0x89, ico[imgOffset]);
            Assert.Equal(0x50, ico[imgOffset + 1]);
            Assert.Equal(0x4E, ico[imgOffset + 2]);
            Assert.Equal(0x47, ico[imgOffset + 3]);
        }

        // リポジトリ同梱の src/App/Assets/app.ico が最新の cobalt マットアイコンと全 6 解像度でピクセル完全一致すること
        var repoAppIco = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "App", "Assets", "app.ico"));
        Assert.True(File.Exists(repoAppIco), $"Bundled app.ico missing at {repoAppIco}");
        var onDisk = File.ReadAllBytes(repoAppIco);
        Assert.Equal(6, BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(4, 2)));
        for (var i = 0; i < 6; i++)
        {
            var genPixels = ExtractPngIdatRaw(ico, i);
            var diskPixels = ExtractPngIdatRaw(onDisk, i);
            Assert.Equal(genPixels, diskPixels);
        }
    }

    private static byte[] ExtractPngIdatRaw(byte[] ico, int index)
    {
        var entryOffset = 6 + index * 16;
        var imgSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(ico.AsSpan(entryOffset + 8, 4));
        var imgOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(ico.AsSpan(entryOffset + 12, 4));
        var png = ico.AsSpan(imgOffset, imgSize);
        Assert.Equal(0x89, png[0]);
        Assert.Equal(0x50, png[1]);
        Assert.Equal(0x4E, png[2]);
        Assert.Equal(0x47, png[3]);

        using var idatCompressed = new MemoryStream();
        var pos = 8;
        while (pos + 12 <= png.Length)
        {
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(png.Slice(pos, 4));
            var type = System.Text.Encoding.ASCII.GetString(png.Slice(pos + 4, 4));
            if (type == "IDAT")
            {
                idatCompressed.Write(png.Slice(pos + 8, len));
            }
            pos += 12 + len;
        }
        idatCompressed.Position = 0;
        using var zlib = new ZLibStream(idatCompressed, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        return raw.ToArray();
    }

    [Fact]
    public void OverviewLayout_Computes_Cards_Pagination_CloseGuard_DragTargets_And_CrossMonitorDrop()
    {
        var mon = new MonitorInfo("M1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), IsPrimary: true, DpiScale: 1.0);
        var spaces = new List<SpaceCardInfo>
        {
            new(10, 0, 2, IsActive: true),
            new(11, 1, 1, IsActive: false),
            new(12, 2, 0, IsActive: false),
        };
        var windows = new List<WindowCardInfo>
        {
            new(100, "Editor", "VS Code", 1200, 800, new PixelRect(100, 100, 1300, 900)),
            new(200, "Browser", "Chrome", 1400, 900, new PixelRect(200, 120, 1600, 1020)),
        };

        var layout = OverviewLayoutCalculator.Compute(new OverviewState(
            mon, spaces, windows,
            CanAddSpace: true, CanRemoveActiveSpace: true,
            HasLeftMonitor: true, HasRightMonitor: true,
            MonitorNumber: 1, TotalMonitors: 2));

        Assert.Equal(3, layout.SpaceCards.Count);
        Assert.NotNull(layout.AddSpaceRect);
        Assert.Equal(2, layout.WindowCards.Count);
        Assert.True(layout.CloseOverlayRect.Width > 0);
        Assert.Equal(new HitTarget("close_overlay", 0), OverviewLayoutCalculator.HitTest(layout, layout.CloseOverlayRect.CenterX, layout.CloseOverlayRect.CenterY));

        // 誤削除防止: visibleCloseSpaceId 未一致なら × 領域は close_space にならず space として判定される
        var sp1 = layout.SpaceCards[1];
        Assert.NotNull(sp1.CloseRect);
        Assert.Equal(new HitTarget("space", 11), OverviewLayoutCalculator.HitTest(layout, sp1.CloseRect!.Value.CenterX, sp1.CloseRect.Value.CenterY, visibleCloseSpaceId: 0));
        Assert.Equal(new HitTarget("close_space", 11), OverviewLayoutCalculator.HitTest(layout, sp1.CloseRect!.Value.CenterX, sp1.CloseRect.Value.CenterY, visibleCloseSpaceId: 11));
        Assert.Equal(new HitTarget("add_space", 0), OverviewLayoutCalculator.HitTest(layout, layout.AddSpaceRect!.Value.CenterX, layout.AddSpaceRect.Value.CenterY));

        // ウィンドウカード＋ホバー時の隣接スペース移動ピル
        var wc0 = layout.WindowCards[0];
        Assert.Equal(new HitTarget("window", 100), OverviewLayoutCalculator.HitTest(layout, wc0.ThumbRect.CenterX, wc0.ThumbRect.CenterY));
        Assert.Null(wc0.MoveLeftRect); // アクティブがスペース 0 のため左スペースなし
        Assert.NotNull(wc0.MoveRightRect);
        Assert.Equal(new HitTarget("move_right", 100), OverviewLayoutCalculator.HitTest(layout, wc0.MoveRightRect!.Value.CenterX, wc0.MoveRightRect.Value.CenterY));

        // クロスモニターウィンドウドロップ（ステージ領域 → アクティブスペース、IsStageDrop=true）
        var stageDrop = OverviewWindowDrop.HitTest(layout, layout.StageRect.CenterX, layout.StageRect.CenterY, layout.StageRect.CenterX, sameMonitor: false, openSlot: -1).Drop;
        Assert.Equal("space", stageDrop.Kind);
        Assert.Equal(10, stageDrop.SpaceId);
        Assert.True(stageDrop.IsStageDrop);
        // 閉じるボタン上はキャンセル
        var closeDrop = OverviewWindowDrop.HitTest(layout, layout.CloseOverlayRect.CenterX, layout.CloseOverlayRect.CenterY, layout.CloseOverlayRect.CenterX, sameMonitor: false, openSlot: -1).Drop;
        Assert.Equal("none", closeDrop.Kind);

        // スペース並び替え＆スライドターゲット計算（最近接中心対称性・隙間詰め・割り込み・点線ポケット）
        var s0 = layout.SpaceCards[0];
        var s1 = layout.SpaceCards[1];
        Assert.Equal(0, OverviewLayoutCalculator.HitTestSpaceReorderTarget(layout, s0.Rect.CenterX + 4, s0.Rect.CenterY));
        Assert.Equal(1, OverviewLayoutCalculator.HitTestSpaceReorderTarget(layout, s1.Rect.CenterX - 4, s1.Rect.CenterY));
        var (offsets, addOff, pocket) = OverviewLayoutCalculator.ComputeSpaceDragTargets(layout, draggedFromIndex: 0, reorderTargetIndex: 2);
        Assert.True(offsets[11] < 0); // 11 が左へ詰まる
        Assert.NotNull(pocket);
        Assert.Equal(0.0, addOff);

        // ページング: 15 スペース以上でもページ切替ボタンが出現し、アクティブスペースのページが表示される
        var manySpaces = Enumerable.Range(0, 15).Select(i => new SpaceCardInfo(100 + i, i, 0, IsActive: i == 14)).ToList();
        var paged = OverviewLayoutCalculator.Compute(new OverviewState(mon, manySpaces, [], CanAddSpace: true, CanRemoveActiveSpace: true));
        Assert.True(paged.FirstVisibleSpaceIndex > 0);
        Assert.NotNull(paged.PrevPageRect);
        Assert.True(paged.HiddenLeftCount > 0);
        Assert.Equal(new HitTarget("prev_page", 0), OverviewLayoutCalculator.HitTest(paged, paged.PrevPageRect!.Value.CenterX, paged.PrevPageRect.Value.CenterY));

        // 12 ウィンドウ上限 + OverflowCount
        var manyWins = Enumerable.Range(1, 15).Select(i => new WindowCardInfo(i, $"W{i}", "App", 800, 600)).ToList();
        var capped = OverviewLayoutCalculator.Compute(new OverviewState(mon, spaces, manyWins, CanAddSpace: true, CanRemoveActiveSpace: true));
        Assert.Equal(12, capped.WindowCards.Count);
        Assert.Equal(3, capped.OverflowCount);
    }

    [Fact]
    public void OverviewLayout_FitThumbnailRect_And_ProjectWindow_Work_Correctly()
    {
        var box = new LayoutRect(10, 20, 200, 100);
        var tall = OverviewLayoutCalculator.FitThumbnailRect(box, 500, 1000);
        Assert.Equal(100, tall.Height);
        Assert.Equal(50, tall.Width);
        Assert.True(tall.X >= box.X && tall.Right <= box.Right);

        var wide = OverviewLayoutCalculator.FitThumbnailRect(box, 1600, 400);
        Assert.Equal(200, wide.Width);
        Assert.Equal(50, wide.Height);
        Assert.True(wide.Y >= box.Y && wide.Bottom <= box.Bottom);

        var monBounds = new PixelRect(0, 0, 1920, 1080);
        var proj = OverviewLayoutCalculator.ProjectWindowToSpacePreview(new PixelRect(0, 0, 960, 540), monBounds, box);
        Assert.True(proj.Width >= 6 && proj.Height >= 5);
        Assert.True(proj.X >= box.X && proj.Right <= box.Right);
    }

    [Fact]
    public void TrayFlyoutCalculator_Uses_Win11_Compact_Dimensions_And_Clamps_To_WorkArea()
    {
        var items = new List<TrayMenuItem>
        {
            new("action", 1001, "スペース一覧", "Ctrl+Alt+↑"),
            new("action", 1002, "スペースを追加", "Ctrl+Alt+N"),
            new("separator"),
            new("separator"), // 連続セパレータは 1 本に集約
            new("action", 1005, "設定..."),
            new("separator"),
            new("action", 1009, "終了", Danger: true),
        };

        var layout = TrayFlyoutCalculator.Compute(items, dpiScale: 1.0);
        Assert.Equal(TrayFlyoutCalculator.MenuWidth, layout.CardRect.Width);
        Assert.Equal(4, layout.Rows.Count);
        Assert.Equal(2, layout.DividersY.Count);
        Assert.All(layout.Rows, r => Assert.Equal(TrayFlyoutCalculator.MenuRowHeight, r.Rect.Height));

        var firstRow = layout.Rows[0];
        Assert.Equal(new TrayHit("action", 1001), TrayFlyoutCalculator.HitTest(layout, firstRow.Rect.CenterX, firstRow.Rect.CenterY));

        // 負座標サブモニター右下タスクバーでも作業領域内へクランプされること
        var leftMonWa = new PixelRect(-1920, 0, 0, 1040);
        var (px, py) = TrayFlyoutCalculator.ClampPopupPosition(-10, 1035, layout, leftMonWa);
        Assert.True(px + layout.CardRect.X >= leftMonWa.Left);
        Assert.True(px + layout.CardRect.Right <= leftMonWa.Right);
        Assert.True(py + layout.CardRect.Y >= leftMonWa.Top);
        Assert.True(py + layout.CardRect.Bottom <= leftMonWa.Bottom);

        // 画面上端付近では下向きに折り返すこと
        var (tx, ty) = TrayFlyoutCalculator.ClampPopupPosition(100, 10, layout, new PixelRect(0, 0, 1920, 1040));
        Assert.True(ty + layout.CardRect.Y >= 6);
        Assert.True(tx + layout.CardRect.X >= 6);
    }

    [Fact]
    public void SettingsWindowCalculator_Computes_Six_Themes_Six_Cards_All_Controls_And_AutoDownscale()
    {
        var layout = SettingsWindowCalculator.Compute(dpiScale: 1.25);
        Assert.Equal(6, layout.ThemeCards.Count);
        Assert.Equal(6, layout.GeneralCards.Count);
        Assert.True(layout.GeneralCards[^1].Bottom < layout.HotkeyTitleRect.Y);
        Assert.Equal(7, layout.HotkeyRows.Count);

        var matcha = layout.ThemeCards.First(c => c.ThemeId == "matcha");
        Assert.Equal(new SettingsHit("theme", "matcha"), SettingsWindowCalculator.HitTest(layout, matcha.Rect.CenterX, matcha.Rect.CenterY));
        Assert.Equal(new SettingsHit("startup"), SettingsWindowCalculator.HitTest(layout, layout.StartupToggleRect.CenterX, layout.StartupToggleRect.CenterY));
        Assert.Equal(new SettingsHit("restore"), SettingsWindowCalculator.HitTest(layout, layout.RestoreToggleRect.CenterX, layout.RestoreToggleRect.CenterY));
        Assert.Equal(new SettingsHit("auto_update"), SettingsWindowCalculator.HitTest(layout, layout.AutoUpdateToggleRect.CenterX, layout.AutoUpdateToggleRect.CenterY));
        Assert.Equal(3, layout.AutoUpdateIntervalPills.Count);
        foreach (var ip in layout.AutoUpdateIntervalPills)
        {
            Assert.True(layout.GeneralCards[5].Contains(ip.Rect.CenterX, ip.Rect.CenterY));
            Assert.True(ip.Rect.Right < layout.AutoUpdateToggleRect.X);
            Assert.Equal(new SettingsHit("auto_update_interval", ip.Hours.ToString()),
                SettingsWindowCalculator.HitTest(layout, ip.Rect.CenterX, ip.Rect.CenterY));
        }
        Assert.Contains("6時間ごとに確認", SettingsWindowCalculator.BuildAutoUpdateDescription(AutoUpdateSettings.Default, null, null));
        Assert.Contains("最終確認", SettingsWindowCalculator.BuildAutoUpdateDescription(AutoUpdateSettings.Default, new DateTimeOffset(2026, 12, 20, 12, 34, 0, TimeSpan.Zero), null));
        Assert.Contains("自動で更新を確認しません", SettingsWindowCalculator.BuildAutoUpdateDescription(AutoUpdateSettings.Default, null, "unavailable"));
        Assert.Equal(new SettingsHit("update"), SettingsWindowCalculator.HitTest(layout, layout.UpdateBtnRect.CenterX, layout.UpdateBtnRect.CenterY));
        Assert.True(layout.GeneralCards[5].Contains(layout.AutoUpdateToggleRect.CenterX, layout.AutoUpdateToggleRect.CenterY));
        Assert.Equal(new SettingsHit("monitor_mode", AppSettings.MonitorModeCursor), SettingsWindowCalculator.HitTest(layout, layout.MonitorCursorPillRect.CenterX, layout.MonitorCursorPillRect.CenterY));
        Assert.Equal(new SettingsHit("monitor_mode", AppSettings.MonitorModeActiveWindow), SettingsWindowCalculator.HitTest(layout, layout.MonitorActivePillRect.CenterX, layout.MonitorActivePillRect.CenterY));
        Assert.Equal(new SettingsHit("hide_mode", AppSettings.HideModeMinimize), SettingsWindowCalculator.HitTest(layout, layout.HideModeMinimizePillRect.CenterX, layout.HideModeMinimizePillRect.CenterY));
        Assert.Equal(new SettingsHit("hide_mode", AppSettings.HideModeHide), SettingsWindowCalculator.HitTest(layout, layout.HideModeHidePillRect.CenterX, layout.HideModeHidePillRect.CenterY));

        var touchpad = layout.GeneralCards[4];
        Assert.Equal([0, 3, 4], layout.SwipeFingersPills.Select(p => p.Fingers));
        Assert.Equal(AppSettings.ValidTouchpadSwipeTravels, layout.SwipeTravelPills.Select(p => p.Travel));
        Assert.All(layout.SwipeFingersPills, p => Assert.Equal(new SettingsHit("swipe_fingers", p.Fingers.ToString()), SettingsWindowCalculator.HitTest(layout, p.Rect.CenterX, p.Rect.CenterY)));
        Assert.All(layout.SwipeTravelPills, p => Assert.Equal(new SettingsHit("swipe_travel", p.Travel), SettingsWindowCalculator.HitTest(layout, p.Rect.CenterX, p.Rect.CenterY)));
        Assert.Equal(new SettingsHit("touchpad_settings"), SettingsWindowCalculator.HitTest(layout, layout.TouchpadSettingsBtnRect.CenterX, layout.TouchpadSettingsBtnRect.CenterY));
        // 2 段のどれもカードに収まり、互いに重ならない
        var row1 = layout.SwipeFingersPills.Select(p => p.Rect).ToArray();
        var row2 = layout.SwipeTravelPills.Select(p => p.Rect).Prepend(layout.SwipeTravelLabelRect).Append(layout.TouchpadSettingsBtnRect).ToArray();
        Assert.All(row1.Concat(row2), r => Assert.True(r.X > touchpad.X && r.Right < touchpad.Right && r.Y > touchpad.Y && r.Bottom < touchpad.Bottom));
        Assert.All(row1.Zip(row1.Skip(1)).Concat(row2.Zip(row2.Skip(1))), p => Assert.True(p.First.Right <= p.Second.X));
        Assert.True(row1.Max(r => r.Bottom) < row2.Min(r => r.Y));

        var hk0 = layout.HotkeyRows[0];
        Assert.Equal(new SettingsHit("hotkey", "", hk0.Action), SettingsWindowCalculator.HitTest(layout, hk0.PillRect.CenterX, hk0.PillRect.CenterY));
        Assert.Equal(new SettingsHit("reset_hotkeys"), SettingsWindowCalculator.HitTest(layout, layout.ResetHotkeysBtnRect.CenterX, layout.ResetHotkeysBtnRect.CenterY));
        Assert.Equal(new SettingsHit("open_folder"), SettingsWindowCalculator.HitTest(layout, layout.OpenFolderBtnRect.CenterX, layout.OpenFolderBtnRect.CenterY));
        Assert.Equal(new SettingsHit("restart_app"), SettingsWindowCalculator.HitTest(layout, layout.RestartBtnRect.CenterX, layout.RestartBtnRect.CenterY));
        Assert.Equal(new SettingsHit("close"), SettingsWindowCalculator.HitTest(layout, layout.CloseBtnRect.CenterX, layout.CloseBtnRect.CenterY));

        // 更新ボタンはヘッダーの右端に収まり、タイトル・バージョン表示の領域（左 40px + 文字）と重ならない
        Assert.True(layout.HeaderRect.Contains(layout.UpdateBtnRect.CenterX, layout.UpdateBtnRect.CenterY));
        Assert.Equal(layout.HeaderRect.Right, layout.UpdateBtnRect.Right);
        Assert.True(layout.UpdateBtnRect.Y >= layout.HeaderRect.Y && layout.UpdateBtnRect.Bottom <= layout.HeaderRect.Bottom);
        Assert.True(layout.UpdateBtnRect.X - layout.HeaderRect.X >= (int)Math.Round(300 * layout.DpiScale));

        // 1080p @ 150% の狭い作業領域（高さ 1020px）で自動縮小されて収まること
        var fitted = SettingsWindowCalculator.ComputeFitted(dpiScale: 1.5, availWidth: 1904, availHeight: 1004, frameW: 24, frameH: 58);
        Assert.True(fitted.Height + 58 <= 1004, $"Expected fitted height+frame <= 1004, got {fitted.Height + 58}");
        Assert.True(fitted.DpiScale < 1.5 && fitted.DpiScale >= SettingsWindowCalculator.MinLayoutScale);
        Assert.True(fitted.CloseBtnRect.Bottom <= fitted.Height);

        // 100% と 150% ではそのまま収まり、縮小しない
        Assert.Equal(1.0, SettingsWindowCalculator.ComputeFitted(1.0, 1904, 1024, 24, 58).DpiScale);
        Assert.Equal(1.5, SettingsWindowCalculator.ComputeFitted(1.5, 2544, 1384, 24, 58).DpiScale);
    }
}
