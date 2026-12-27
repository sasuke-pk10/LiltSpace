using System.Diagnostics;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 起動からの経過時間（Windows は 60 秒以上動いたアプリだけを更新後に開き直す）。時計の変更に左右されないように測る
        var startedAt = Stopwatch.GetTimestamp();
        NativeMethods.EnablePerMonitorDpiAwareness();
        WindowsInstaller.RegisterProcessAppUserModelId();

        var log = new FileLog(AppPaths.LogPath);
        var sessionId = AppPaths.GetCurrentSessionId();
        var logonLuid = AppPaths.GetCurrentLogonLuid();
        var defaultJournalPath = AppPaths.JournalPath(sessionId);

        var isBackground = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        var forceShowSettings = args.Contains("--settings", StringComparer.OrdinalIgnoreCase);

        // --- CLI オプション処理 ---
        if (args.Length > 0)
        {
            var cmd = args[0].ToLowerInvariant();
            if (cmd is "--help" or "-h" or "/?")
            {
                NativeMethods.MessageBoxW(0,
                    "LiltSpace (ネイティブ Win32 版)\n\n" +
                    "オプション:\n" +
                    "  (引数なし)        常駐起動（設定画面を表示。はじめて起動したときは使い方の案内）\n" +
                    "  --background     トレイ常駐のみ（設定画面を開かない）\n" +
                    "  --settings       設定画面を表示して常駐起動（はじめて起動したときは使い方の案内）\n" +
                    "  --restore        非表示のまま残ったウィンドウを緊急復元\n" +
                    "  --version        バージョン表示",
                    "LiltSpace ヘルプ",
                    NativeMethods.MB_OK | NativeMethods.MB_ICONINFORMATION);
                return 0;
            }

            if (cmd is "--version" or "-v")
            {
                NativeMethods.MessageBoxW(0,
                    $"LiltSpace v{WindowsInstaller.AppVersion}\n(.NET 10 Native Win32 Edition)",
                    "LiltSpace",
                    NativeMethods.MB_OK | NativeMethods.MB_ICONINFORMATION);
                return 0;
            }

            // MSI 純粋アンインストール時（MajorUpgrade を除く）に自動起動レジストリ値のみ安全削除
            if (cmd == "--cleanup-uninstall")
            {
                WindowsInstaller.SetStartupEnabled(false);
                GitHubReleaseUpdater.CleanupOldMsiFiles(AppPaths.UpdatesDir);
                return 0;
            }

            if (cmd == "--restore")
            {
                using var restoreMutex = new SingleInstanceMutex(CrashRecovery.MainMutexName);
                var (restoreAcquired, restoreDenied) = restoreMutex.Acquire();
                if (!restoreAcquired)
                {
                    NativeMethods.MessageBoxW(0,
                        restoreDenied
                            ? "管理者権限の LiltSpace が現在起動中です。\nタスクトレイのアイコンから「すべてのウィンドウを戻す」を選んでください。"
                            : "LiltSpace が現在起動中です。\nタスクトレイのアイコンを右クリックして「すべてのウィンドウを戻す」を選んでください。",
                        "LiltSpace 復元",
                        NativeMethods.MB_OK | NativeMethods.MB_ICONWARNING);
                    return 2;
                }

                var outcome = CrashRecovery.RestoreFromJournalDetailed(defaultJournalPath, log);
                if (outcome.Status == JournalStatus.Ok)
                {
                    new SessionLayoutStore(AppPaths.SessionLayoutPath).Clear();
                }

                string msg;
                uint icon = NativeMethods.MB_ICONINFORMATION;
                if (outcome.Status == JournalStatus.Unreadable)
                {
                    msg = "リカバリ記録を読み込めませんでした。時間をおいて再度お試しください。";
                    icon = NativeMethods.MB_ICONWARNING;
                }
                else if (outcome.Status == JournalStatus.Corrupted)
                {
                    msg = $"リカバリ記録が破損していたため退避しました。\n退避先: {outcome.PreservedPath}";
                    icon = NativeMethods.MB_ICONWARNING;
                }
                else if (outcome.RemainingWindows.Count > 0)
                {
                    msg = $"復元完了: {outcome.RestoredCount} 件 / 復元できなかったウィンドウ: {outcome.RemainingWindows.Count} 件（応答なし・管理者権限等の可能性）。";
                    icon = NativeMethods.MB_ICONWARNING;
                }
                else if (outcome.RestoredCount > 0)
                {
                    msg = $"非表示になっていた {outcome.RestoredCount} 個のウィンドウを復元しました。";
                }
                else
                {
                    msg = "復元対象の非表示ウィンドウはありませんでした。";
                }

                NativeMethods.MessageBoxW(0, msg, "LiltSpace 復元", NativeMethods.MB_OK | icon);
                return outcome.Status == JournalStatus.Ok && outcome.RemainingWindows.Count == 0 ? 0 : 1;
            }

            if (cmd == "--watchdog" && args.Length >= 2 && int.TryParse(args[1], out var parentPid))
            {
                var jPath = defaultJournalPath;
                var jIdx = Array.FindIndex(args, a => a.Equals("--journal", StringComparison.OrdinalIgnoreCase));
                if (jIdx >= 0 && jIdx + 1 < args.Length) jPath = args[jIdx + 1];
                return CrashRecovery.RunWatchdog(parentPid, jPath, log, AppPaths.SessionLayoutPath);
            }
        }

        string? launchAfterMutexRelease = null;
        IReadOnlyList<string>? launchArgsAfterMutexRelease = null;
        string? updateMsiAfterMutexRelease = null;
        int exitCode;

        {
            // --- 単一インスタンス保証 ---
            using var mutex = new SingleInstanceMutex(CrashRecovery.MainMutexName);
            var (acquired, accessDenied) = mutex.Acquire();
            if (!acquired)
            {
                // 自動起動などの --background 二重起動は設定画面を開かず静かに終了（Python v1.4.1 準拠）
                if (isBackground && !forceShowSettings)
                {
                    return 0;
                }
                if (!accessDenied)
                {
                    if (WindowsInstaller.SignalRunningInstanceShowSettings())
                    {
                        return 0;
                    }
                }

                NativeMethods.MessageBoxW(0,
                    accessDenied
                        ? "管理者権限の LiltSpace がすでに起動しています。"
                        : $"LiltSpace（v{WindowsInstaller.AppVersion}）はすでに起動しています。\nタスクトレイのアイコンから操作してください。",
                    "LiltSpace",
                    NativeMethods.MB_OK | NativeMethods.MB_ICONINFORMATION);
                return 0;
            }

            const uint updateOnlyRestart = NativeMethods.RESTART_NO_CRASH | NativeMethods.RESTART_NO_HANG | NativeMethods.RESTART_NO_REBOOT;
            var isPackaged = PackageIdentity.IsPackaged;
            var sessionLayout = new SessionLayoutStore(AppPaths.SessionLayoutPath);
            var watchdogRecovered = sessionLayout.HasWatchdogRecoveredMarker(sessionId, logonLuid);

            // 前回異常終了による取り残しウィンドウをまず安全に復元
            var bootRecovery = CrashRecovery.RestoreFromJournalDetailed(defaultJournalPath, log);
            if (bootRecovery.Status == JournalStatus.Unreadable)
            {
                log.Error("起動時リカバリ記録を読み込めなかったため、安全保護のため起動を中止します。");
                NativeMethods.MessageBoxW(0,
                    "前回終了時のリカバリ記録を読み込めませんでした。\n他プロセスによるファイルロックが解除されてから再度起動してください。",
                    "LiltSpace 安全保護",
                    NativeMethods.MB_OK | NativeMethods.MB_ICONWARNING);
                return 1;
            }
            if (bootRecovery.Status == JournalStatus.Corrupted)
            {
                log.Warn($"前回終了時のリカバリ記録が破損していたため退避しました: {bootRecovery.PreservedPath}");
            }
            else if (bootRecovery.RestoredCount > 0)
            {
                log.Warn($"起動時に前回終了の残留ウィンドウ {bootRecovery.RestoredCount} 件を自動復元しました。");
            }
            if (bootRecovery.Status == JournalStatus.Corrupted)
            {
                try { sessionLayout.Clear(); } catch { }
            }
            else if (bootRecovery.RestoredCount > 0 || bootRecovery.RemainingWindows.Count > 0 || watchdogRecovered)
            {
                // 正常終了／更新終了マーク付き、またはバージョン更新起動（Store 強制終了含む）なら記憶を保持する
                if (sessionLayout.ShouldPreserveAcrossRecovery(sessionId, logonLuid, WindowsInstaller.AppVersion, isPackaged))
                {
                    log.Info($"更新または正常終了に伴う再起動と判定したため、保存済みのスペース構成を保持します (watchdog={watchdogRecovered})。");
                }
                else
                {
                    // 同一バージョンでの異常終了だったので、その時点の配置の記憶で窓を振り分け直さない
                    try { sessionLayout.Clear(); } catch { }
                }
            }

            // MSI 導入環境なら旧自動起動パス修復・旧更新 MSI キャッシュ掃除を実行
            WindowsInstaller.RepairStartupPathIfInstalled(log);
            GitHubReleaseUpdater.CleanupOldMsiFiles(AppPaths.UpdatesDir);

            var loaded = SettingsStore.Load(AppPaths.SettingsPath);
            var journal = new RecoveryJournal(defaultJournalPath);
            var manager = new SpaceManager();
            var uiThreadId = Environment.CurrentManagedThreadId;

            var isInstalledInstance = !isPackaged && WindowsInstaller.IsRunningFromInstallDir();

            using var host = new Win32ResidentHost(loaded.Settings.Theme, loaded.Settings.HideMode, msg => log.Info(msg));
            // Store 版は Microsoft Store の公式 API だけで更新し、GitHub からの自己更新は行わない
            using GitHubReleaseUpdater? githubUpdater = isPackaged ? null : new GitHubReleaseUpdater(AppPaths.UpdatesDir, WindowsInstaller.AppVersion, log);
            using StorePackageUpdater? storeUpdater = isPackaged ? new StorePackageUpdater(WindowsInstaller.AppVersion, () => host.Hwnd, host.PostUiAction, log) : null;

            Process? watchdog = null;
            void StopWatchdog()
            {
                var w = watchdog;
                watchdog = null;
                if (w is null) return;
                try
                {
                    if (!w.HasExited)
                    {
                        w.Kill();
                        w.WaitForExit(2000);
                    }
                }
                catch { }
                finally
                {
                    w.Dispose();
                }
            }

            // 非パッケージ版（MSI / ポータブル）のみスタートメニュー .lnk と手動 AUMID を同期。
            // MSIX 版は OS が割り当てるパッケージ AUMID とスタートメニュー登録をそのまま利用する。
            WindowsInstaller.EnsureStartMenuShortcut(loaded.Settings.Theme, log);
            WindowsInstaller.ApplyThemeIcons(loaded.Settings.Theme, log);
            if (!isPackaged)
            {
                var identity = WindowsInstaller.GetWindowRelaunchIdentity(loaded.Settings.Theme);
                host.SetSettingsAppIdentity(identity.Aumid, identity.RelaunchCommand, identity.DisplayName, identity.IconResource);
            }
            host.SetSettingsIconResolver(WindowsInstaller.GetThemeIconResource);

            SpacesController? controller = null;
            IAppUpdateChannel updateChannel = storeUpdater is not null
                ? storeUpdater
                : new GitHubUpdateChannel(
                    githubUpdater,
                    isInstalledInstance,
                    WindowsInstaller.AppVersion,
                    () => controller?.Settings.EffectiveAutoUpdate.Repo ?? AutoUpdateSettings.DefaultRepo);
            controller = new SpacesController(
                manager,
                host,
                host.Hider,
                host,
                journal,
                loaded.Settings,
                AppPaths.SettingsPath,
                sessionLayout,
                sessionId,
                log,
                isStartupEnabledQuery: WindowsInstaller.IsStartupEnabled,
                setStartupHandler: enabled => WindowsInstaller.SetStartupEnabled(enabled),
                logonLuid: logonLuid,
                currentExePath: AppPaths.GetCurrentExePath(),
                applyThemeIconsHandler: themeId => WindowsInstaller.ApplyThemeIcons(themeId, log),
                updateChannel: updateChannel,
                initialPendingShow: bootRecovery.RemainingWindows,
                beforeInPlaceUpdate: () =>
                {
                    // 監視プロセスは窓を戻し終えてから止める。更新後は Windows に --background で開き直してもらう
                    StopWatchdog();
                    var hr = NativeMethods.RegisterApplicationRestart("--background", updateOnlyRestart);
                    if (hr == 0) log.Info("更新後に自動で開き直すよう登録しました");
                    else log.Warn($"更新後の自動再起動を登録できませんでした (0x{hr:X8})");
                },
                afterInPlaceUpdateReturned: () =>
                {
                    if (isPackaged)
                    {
                        try { NativeMethods.RegisterApplicationRestart("--background", updateOnlyRestart); } catch { }
                    }
                    watchdog ??= CrashRecovery.SpawnWatchdog(Environment.ProcessId, defaultJournalPath, log);
                },
                uptime: () => Stopwatch.GetElapsedTime(startedAt),
                appVersion: WindowsInstaller.AppVersion);

            // ホスト → コントローラーのイベント結線
            host.OnHotkey = controller.HandleHotkey;
            host.OnDisplayChange = controller.HandleDisplayChange;
            host.OnPowerResume = controller.OnPowerResume;
            host.OnQueryAppUpdateEndSession = controller.PrepareForAppUpdateEndSession;
            host.OnEndSessionCanceled = controller.HandleEndSessionCanceled;
            host.OnEndSession = isAppUpdate =>
            {
                controller.HandleEndSession(isAppUpdate);
                if (isAppUpdate) StopWatchdog();
            };
            host.OnForegroundChanged = controller.OnForegroundChanged;
            host.OnOwnWindowActivated = controller.OnOwnWindowActivated;
            host.OnWindowMinimized = controller.OnWindowMinimized;
            host.OnWindowRestored = controller.OnWindowRestored;
            host.OnTaskbarMouseDown = controller.OnTaskbarMouseDown;
            host.OnTaskbarMouseUp = controller.OnTaskbarMouseUp;
            host.OnOtherMouseDown = controller.OnNonTaskbarMouseDown;
            host.OnTouchpadSwipe = controller.OnTouchpadSwipe;
            host.OnOpenOverview = controller.ToggleOverview;
            host.OnOverviewHidden = controller.OnOverviewHidden;
            host.OnOpenSettings = controller.OpenSettings;
            host.OnOpenTutorial = () => controller.StartTutorial();
            host.OnTutorialCommand = controller.OnTutorialCommand;
            host.OnAddSpace = () => controller.AddSpaceOnTargetMonitor();
            host.OnRemoveSpace = () => controller.RemoveSpaceOnTargetMonitor();
            host.OnRestoreAll = controller.RestoreEverything;
            host.OnCheckUpdates = () => controller.CheckForUpdates(manual: true);
            host.OnApplyUpdate = controller.ApplyUpdateAndRestart;
            host.OnQuitRequested = userInitiated =>
            {
                // ユーザー明示終了時のみ自動再起動登録を外す（外部 WM_CLOSE や更新適用中は解除しない）
                if (userInitiated && isPackaged && controller.UpdatePhase != UpdatePhase.Applying)
                {
                    try { NativeMethods.UnregisterApplicationRestart(); } catch { }
                }
                controller.Shutdown(saveSessionLayout: true);
                host.RequestQuit();
            };

            host.SettingsCallbacks.OnSelectTheme = controller.ChangeTheme;
            host.SettingsCallbacks.OnSetStartup = enabled => controller.SetStartupEnabled(enabled, notifyTray: false);
            host.SettingsCallbacks.OnSetRestoreLayout = controller.SetRestoreLayoutOnRestart;
            host.SettingsCallbacks.OnSetTargetMonitorMode = controller.SetTargetMonitorMode;
            host.SettingsCallbacks.OnSetHideMode = controller.SetHideMode;
            host.SettingsCallbacks.OnSetTouchpadSwipeFingers = controller.SetTouchpadSwipeFingers;
            host.SettingsCallbacks.OnSetTouchpadSwipeTravel = controller.SetTouchpadSwipeTravel;
            host.SettingsCallbacks.OnOpenTouchpadSettings = host.OpenTouchpadSettings;
            host.SettingsCallbacks.OnChangeHotkey = controller.UpdateHotkey;
            host.SettingsCallbacks.OnResetHotkeys = controller.ResetHotkeysToDefault;
            host.SettingsCallbacks.OnOpenSettingsFolder = () => host.OpenFolder(AppPaths.DataDir);
            host.SettingsCallbacks.OnRestartApp = controller.RestartApp;
            host.SettingsCallbacks.OnCheckUpdates = () => controller.CheckForUpdates(manual: true);
            host.SetAutoUpdateUnavailable(updateChannel.AllowsBackgroundChecks
                ? null
                : (isPackaged ? StorePackageUpdater.NotFromStoreMessage : GitHubUpdateChannel.PortableMessage));
            host.SettingsCallbacks.OnApplyUpdate = controller.ApplyUpdateAndRestart;
            host.SettingsCallbacks.OnSetAutoUpdate = controller.SetAutoUpdateEnabled;
            host.SettingsCallbacks.OnSetAutoUpdateInterval = controller.SetAutoUpdateIntervalHours;

            host.OverviewCallbacks.OnSelectSpace = controller.OnOverviewSelectSpace;
            host.OverviewCallbacks.OnOpenSpace = controller.OnOverviewOpenSpace;
            host.OverviewCallbacks.OnAddSpace = monId => controller.AddSpaceOnTargetMonitor(monId);
            host.OverviewCallbacks.OnRemoveSpace = (monId, spId) => controller.RemoveSpaceOnTargetMonitor(monId, spId);
            host.OverviewCallbacks.OnReorderSpace = controller.OnOverviewReorderSpace;
            host.OverviewCallbacks.OnMoveSpaceToMonitor = controller.OnOverviewMoveSpaceToMonitor;
            host.OverviewCallbacks.OnFocusWindow = controller.OnOverviewFocusWindow;
            host.OverviewCallbacks.OnMoveWindowToSpace = controller.OnOverviewMoveWindowToSpace;
            host.OverviewCallbacks.OnMoveWindowToNewSpace = controller.OnOverviewMoveWindowToNewSpace;
            host.OverviewCallbacks.OnMoveWindowToAdjacentMonitor = controller.OnOverviewMoveWindowToAdjacentMonitor;
            host.OverviewCallbacks.OnNavigateSpace = controller.OnOverviewNavigateSpace;
            host.OverviewCallbacks.OnRequestClose = () => controller.CloseOverview(animate: true);

            // 最終防衛線: 未捕捉例外時の安全な緊急復元（非 UI スレッドでは独立 Hider でジャーナルのみ復元し、UI スレッドではメモリ残分も復元）
            var emergencyRestored = 0;
            void EmergencyRestore(Exception? ex)
            {
                if (Interlocked.Exchange(ref emergencyRestored, 1) != 0) return;
                log.Error("未捕捉例外を検知したため全ウィンドウを緊急復元します", ex);
                try
                {
                    var onUiThread = Environment.CurrentManagedThreadId == uiThreadId;
                    var fromJournal = CrashRecovery.RestoreFromJournalDetailed(
                        defaultJournalPath,
                        log,
                        hiderOverride: onUiThread ? host.Hider : null);
                    try { sessionLayout.Clear(); } catch { }

                    if (!onUiThread) return;

                    var alreadyRestored = fromJournal.RestoredWindows.ToHashSet();
                    var failedAlive = new List<WindowRef>(fromJournal.RemainingWindows);
                    foreach (var w in manager.HiddenWindows().Concat(controller.PendingShow).Distinct())
                    {
                        if (alreadyRestored.Contains(w)) continue;
                        if (!host.Enumerator.IsSameWindowAlive(w)) continue;
                        if (!host.Hider.Show(w)) failedAlive.Add(w);
                    }
                    var dedup = failedAlive.Distinct().ToList();
                    if (dedup.Count == 0) journal.Clear();
                    else journal.Write(dedup);
                }
                catch { }
            }

            AppDomain.CurrentDomain.UnhandledException += (_, e) => EmergencyRestore(e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.Error("未監視タスク例外", e.Exception);
                e.SetObserved();
            };

            // 監視プロセス（--watchdog）を起動
            watchdog = CrashRecovery.SpawnWatchdog(Environment.ProcessId, defaultJournalPath, log);

            var crashed = false;
            try
            {
                log.Info($"LiltSpace v{WindowsInstaller.AppVersion} 起動 (session={sessionId}, theme={loaded.Settings.Theme}, hideMode={loaded.Settings.HideMode}, bg={isBackground}, packaged={isPackaged})");
                controller.Start(loaded.Problems);
                if (bootRecovery.Status == JournalStatus.Corrupted)
                {
                    host.NotifyTray("LiltSpace リカバリ警告", "前回のリカバリ記録が破損していたため退避しました", warning: true);
                }
                host.StartForegroundWatch();
                host.StartMouseWatch();

                // MSIX パッケージ版は Microsoft Store のバックグラウンド更新（ENDSESSION_CLOSEAPP）でも更新後に --background で自動再開できるよう登録する
                if (isPackaged)
                {
                    var restartHr = NativeMethods.RegisterApplicationRestart("--background", updateOnlyRestart);
                    if (restartHr != 0)
                    {
                        log.Warn($"更新時の自動再起動を登録できませんでした (0x{restartHr:X8})");
                    }
                }

                controller.OpenInitialWindow(loaded.IsFirstRun, isBackground, forceShowSettings);
                exitCode = host.RunMessageLoop();
            }
            catch (Exception ex)
            {
                crashed = true;
                EmergencyRestore(ex);
                exitCode = 1;
            }
            finally
            {
                if (!crashed)
                {
                    controller.Shutdown(saveSessionLayout: true);
                    launchAfterMutexRelease = controller.PendingLaunchExeAfterExit;
                    launchArgsAfterMutexRelease = controller.PendingLaunchArgsAfterExit;
                    updateMsiAfterMutexRelease = controller.PendingUpdateMsiPathAfterExit;

                    // 正常終了時は Watchdog を終了＋完了待機し、MSI 上書きや再起動時のファイルロックを防ぐ
                    StopWatchdog();
                }
                else
                {
                    // クラッシュ時は EmergencyRestore がジャーナルと復元を確定済みのため二重 Show / ジャーナル消去を行わない
                    controller.CleanupAfterCrash();
                    watchdog?.Dispose();
                }
                log.Info("LiltSpace 終了");
            }
        } // ここで SingleInstanceMutex と Win32ResidentHost が完全に解放される

        if (!string.IsNullOrWhiteSpace(updateMsiAfterMutexRelease))
        {
            var msiLog = Path.Combine(AppPaths.DataDir, "update-msi.log");
            if (!GitHubReleaseUpdater.LaunchMsiUpgradeAfterExit(updateMsiAfterMutexRelease, log, msiLog))
            {
                NativeMethods.MessageBoxW(0,
                    "更新インストーラの起動に失敗しました。現在のバージョンで再起動します。",
                    "LiltSpace 更新エラー",
                    NativeMethods.MB_OK | NativeMethods.MB_ICONWARNING);
                var cur = AppPaths.GetCurrentExePath();
                if (!string.IsNullOrWhiteSpace(cur))
                {
                    WindowsInstaller.LaunchExecutable(cur, ["--background"], log);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(launchAfterMutexRelease))
        {
            WindowsInstaller.LaunchExecutable(launchAfterMutexRelease, launchArgsAfterMutexRelease, log);
        }

        return exitCode;
    }
}
