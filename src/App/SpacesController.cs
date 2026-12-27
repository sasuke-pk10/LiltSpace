using LiltSpace.Core.Recovery;
using LiltSpace.Core.Settings;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.App;

/// <summary>
/// LiltSpace の中核コントローラー（Python v1.4.1 完全準拠 + MSI/GitHub Releases 自動更新対応）。
/// ホットキー・モニター独立スペース切替・画面外退避(Parking)確認・前面/最小化解除追従・タスクバー先行カバー・
/// VSync スライド遷移・スペース一覧 GUI・5 層リカバリ・再起動時レイアウト復元・テーマ＆ピン留めアイコン連動を統括する。
/// </summary>
public sealed partial class SpacesController
{
    private const int ReconcileIntervalMs = 2000;
    private const int PendingRetryIntervalMs = 3000;
    private const int DisplayDebounceMs = 1000;
    private const int DeferredJournalMs = 220;
    private const int PreFocusDelayMs = 30;
    private const int DelayedFocusRetryMs = 120;
    private const int ParkCheckDelayMs = 1200;
    private const int McRefocusDelayMs = 180;
    private const int McThumbRefreshDelayMs = 120;
    private const double TaskbarClickFollowSeconds = 0.5;
    private const double TaskSwitcherShellGraceSeconds = 0.45;
    private const double UserInputQuickFollowMinSeconds = 0.25;
    private const int UserInputAdvanceMinMs = 200;
    private const int UserInputRecencyMaxMs = 180;
    private const int FollowCandidateLimit = 32;
    private const int RecentForegroundLimit = 8;

    private const string TimerReconcile = "ctrl_reconcile";
    private const string TimerPendingRetry = "ctrl_pending_retry";
    private const string TimerDisplay = "ctrl_display_debounce";
    private const string TimerLayoutSave = "ctrl_layout_save";
    private const int LayoutSaveIntervalMs = 3_000;
    private const string TimerPostJournal = "ctrl_post_journal";
    private const string TimerPreFocus = "ctrl_pre_focus";
    private const string TimerDelayedFocus = "ctrl_delayed_focus";
    private const string TimerParkCheck = "ctrl_park_check";
    private const string TimerFollowForeground = "ctrl_follow_foreground";
    private const string TimerMcRefocus = "ctrl_mc_refocus";
    private const string TimerMcThumbRefresh = "ctrl_mc_thumb_refresh";
    private const string TimerUpdateStartup = "ctrl_update_startup";
    private const string TimerUpdatePeriodic = "ctrl_update_periodic";
    private const string TimerUpdateResume = "ctrl_update_resume";
    private const string TimerUpdateApply = "ctrl_update_apply";
    private const int AutoUpdateFirstCheckDelayMs = 15_000;
    private const int AutoUpdateResumeDelayMs = 20_000;
    private const int AutoUpdatePollIntervalMs = 5 * 60_000;
    private const string UpdatingBusyMessage = "更新の適用中は変更できません";

    /// <summary>
    /// Windows は起動から 60 秒未満のアプリを、更新で終了させた後に開き直さない。少し余裕を持って待つ。
    /// </summary>
    private static readonly TimeSpan MinUptimeForRestartAfterUpdate = TimeSpan.FromSeconds(62);

    /// <summary>コントローラーが使うタイマー。ホスト内部のタイマー（HUD のフェード等）は含まない。</summary>
    private static readonly string[] ControllerTimers =
    [
        TimerReconcile, TimerPendingRetry, TimerDisplay, TimerLayoutSave, TimerPostJournal, TimerPreFocus,
        TimerDelayedFocus, TimerParkCheck, TimerFollowForeground, TimerMcRefocus, TimerMcThumbRefresh,
        TimerUpdateStartup, TimerUpdatePeriodic, TimerUpdateResume, TimerUpdateApply, TimerTutorialNext,
    ];

    private static readonly Dictionary<HotkeyAction, int> HotkeyIds = new()
    {
        [HotkeyAction.SwitchLeft] = 1,
        [HotkeyAction.SwitchRight] = 2,
        [HotkeyAction.MoveWindowLeft] = 3,
        [HotkeyAction.MoveWindowRight] = 4,
        [HotkeyAction.AddSpace] = 5,
        [HotkeyAction.RemoveSpace] = 6,
        [HotkeyAction.ToggleMissionControl] = 7,
    };

    private static readonly Dictionary<int, HotkeyAction> ActionsById =
        HotkeyIds.ToDictionary(kv => kv.Value, kv => kv.Key);

    private readonly SpaceManager _manager;
    private readonly IPlatformAdapter _platform;
    private readonly IWindowHider _hider;
    private readonly ITimerScheduler _timers;
    private readonly RecoveryJournal _journal;
    private readonly SessionLayoutStore? _sessionLayout;
    private readonly int _sessionId;
    private readonly string? _logonLuid;
    private readonly string _settingsPath;
    private readonly string? _currentExePath;
    private readonly string? _appVersion;
    private readonly FileLog? _log;
    private readonly Func<bool>? _isStartupEnabledQuery;
    private readonly Func<bool, bool>? _setStartupHandler;
    private readonly Action<string>? _applyThemeIconsHandler;
    private readonly IAppUpdateChannel? _updateChannel;
    private readonly Action? _beforeInPlaceUpdate;
    private readonly Action? _afterInPlaceUpdateReturned;
    private readonly Func<TimeSpan>? _uptime;
    private readonly Func<DateTimeOffset> _utcNow;

    private AppSettings _settings;

    /// <summary>ほかのアプリに取られていて使えないショートカット。変わるたびに作り直すので、参照を比べれば変化が分かる。</summary>
    private IReadOnlySet<HotkeyAction> _unavailableHotkeys = new HashSet<HotkeyAction>();

    private readonly Dictionary<(long Hwnd, string MonitorId), PixelRect> _savedWindowRects = [];
    private readonly TopologyLayoutMemory _topologyMemory = new();
    private readonly Dictionary<long, WindowPlacement> _windowPlacements = [];
    private string? _currentTopologyKey;
    private IReadOnlyList<MonitorInfo>? _currentTopologyMonitors;
    private bool _displayChangedSinceRestore;
    private bool _layoutDirty;
    private bool _layoutWriteScheduled;
    private readonly HashSet<WindowRef> _pendingShow = [];
    private readonly List<(long Hwnd, long RootOwner)> _followCandidates = [];
    private readonly List<long> _recentForegroundHwnds = [];

    private bool _started;
    private bool _shuttingDown;
    private bool _elevatedNoticeShown;
    private bool _displaySettling;
    private long? _lastTaskbarClickAt;
    private bool _taskSwitcherActive;
    private long _taskSwitcherOpenedAt;
    private long? _taskSwitcherGraceStartAt;
    private bool _pendingFollowFromTaskSwitcher;
    private long _pendingFollowSwitcherOpenedAt;
    private (string MonitorId, int SpaceIndex)? _pendingFollowSwitcherScope;
    private bool _pendingFollowSwitchKeyActive;
    private (string MonitorId, int SpaceIndex)? _pendingFollowSwitchKeyScope;
    private (string MonitorId, int SpaceIndex)? _pendingHiddenFollowTarget;
    private readonly Dictionary<long, uint> _hideInputTicks = [];
    private string? _overviewWarningMessage;
    private string? _readyUpdateVersion;
    private string? _announcedUpdateVersion;
    private UpdatePhase _updatePhase = UpdatePhase.Idle;
    private bool _updateCheckInFlight;
    private bool _applyAfterCheckCompletes;
    private bool _manualCheckPending;
    private bool _suspendedForUpdate;
    private DateTimeOffset? _lastUpdateCheckUtc;
    private DateTimeOffset _updateCheckStartedUtc;
    private long _updateCheckStartedTicks;
    private int _consecutiveUpdateFailures;
    private DateTimeOffset? _updateRetryAfterUtc;
    private TimeSpan _updateRetryDuration;
    private DateTimeOffset? _resumeGraceUntilUtc;

    public SpaceManager Manager => _manager;
    public AppSettings Settings => _settings;
    public IReadOnlyCollection<WindowRef> PendingShow => _pendingShow;
    public string? PendingLaunchExeAfterExit { get; private set; }
    public IReadOnlyList<string>? PendingLaunchArgsAfterExit { get; private set; }
    public string? PendingUpdateMsiPathAfterExit { get; private set; }

    public SpacesController(
        SpaceManager manager,
        IPlatformAdapter platform,
        IWindowHider hider,
        ITimerScheduler timers,
        RecoveryJournal journal,
        AppSettings settings,
        string settingsPath,
        SessionLayoutStore? sessionLayout = null,
        int sessionId = 0,
        FileLog? log = null,
        Func<bool>? isStartupEnabledQuery = null,
        Func<bool, bool>? setStartupHandler = null,
        string? logonLuid = null,
        string? currentExePath = null,
        Action<string>? applyThemeIconsHandler = null,
        IAppUpdateChannel? updateChannel = null,
        IEnumerable<WindowRef>? initialPendingShow = null,
        Action? beforeInPlaceUpdate = null,
        Action? afterInPlaceUpdateReturned = null,
        Func<TimeSpan>? uptime = null,
        Func<DateTimeOffset>? utcNow = null,
        string? appVersion = null)
    {
        _manager = manager;
        _platform = platform;
        _hider = hider;
        _timers = timers;
        _journal = journal;
        _settings = settings;
        _settingsPath = settingsPath;
        _sessionLayout = sessionLayout;
        _sessionId = sessionId;
        _logonLuid = logonLuid;
        _currentExePath = currentExePath;
        _appVersion = appVersion;
        _log = log;
        _isStartupEnabledQuery = isStartupEnabledQuery;
        _setStartupHandler = setStartupHandler;
        _applyThemeIconsHandler = applyThemeIconsHandler;
        _updateChannel = updateChannel;
        _beforeInPlaceUpdate = beforeInPlaceUpdate;
        _afterInPlaceUpdateReturned = afterInPlaceUpdateReturned;
        _uptime = uptime;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (initialPendingShow is not null)
        {
            foreach (var w in initialPendingShow) _pendingShow.Add(w);
        }
    }

    public void Start(IReadOnlyList<string>? settingsProblems = null)
    {
        if (_started) return;
        _started = true;

        _hider.SetHideMode(_settings.HideMode);
        if (_log is not null) _hider.SetLog(msg => _log.Info(msg));

        _platform.SetTheme(_settings.Theme);
        UpdateTrayHotkeyLabels();
        if (_isStartupEnabledQuery is not null) _platform.SetStartupEnabled(_isStartupEnabledQuery());

        var failedHotkeys = RegisterAllHotkeys();

        _platform.SetTouchpadSwipe(_settings.TouchpadSwipeFingers);

        LoadRememberedLayouts();
        var restoredLayout = ReconcileCore(showNotice: false, keepInPlace: null).RestoredTopology;

        _timers.SetInterval(TimerReconcile, ReconcileIntervalMs, OnReconcileTick);
        _timers.SetInterval(TimerPendingRetry, PendingRetryIntervalMs, RetryPendingShowAndParkCheck);
        ScheduleAutoUpdates(includeFirstCheck: true);
        SyncPreCoverArmed();

        if (settingsProblems is { Count: > 0 })
        {
            _platform.NotifyTray("LiltSpace 設定警告", string.Join("\n", settingsProblems.Take(2)), warning: true);
        }
        else if (failedHotkeys.Count > 0)
        {
            _platform.NotifyTray("ホットキー競合", $"一部ホットキーを登録できませんでした: {failedHotkeys[0]}", warning: true);
        }
        else if (restoredLayout)
        {
            _platform.NotifyTray("LiltSpace", "前回のスペース構成を自動復元しました");
        }
    }

    private List<string> RegisterAllHotkeys()
    {
        var failed = new List<string>();
        foreach (var action in HotkeyIds.Keys)
        {
            if (_settings.Hotkeys.TryGetValue(action, out var hk))
            {
                var err = RegisterHotkey(action, hk);
                if (err != 0)
                {
                    failed.Add($"{action} ({hk.DisplayText}, err={err})");
                    _log?.Warn($"ホットキー登録失敗: {action} ({hk.DisplayText}) err={err}");
                }
            }
        }
        return failed;
    }

    /// <summary>ショートカットを登録し、ほかのアプリに取られているものを覚えておく。</summary>
    private int RegisterHotkey(HotkeyAction action, Hotkey hotkey)
    {
        var err = _platform.RegisterHotkey(HotkeyIds[action], hotkey);
        if (_unavailableHotkeys.Contains(action) == (err == 0))
        {
            _unavailableHotkeys = (err == 0 ? _unavailableHotkeys.Where(a => a != action) : _unavailableHotkeys.Append(action)).ToHashSet();
        }
        return err;
    }

    // --- 更新（確認・準備・適用）---

    public UpdatePhase UpdatePhase => _updatePhase;
    public DateTimeOffset? LastUpdateCheckUtc => _lastUpdateCheckUtc;

    private static readonly int[] UpdateFailureBackoffMinutes = [15, 30, 60, 180, 360];

    private void ResetUpdateBackoff()
    {
        _consecutiveUpdateFailures = 0;
        _updateRetryAfterUtc = null;
        _updateRetryDuration = TimeSpan.Zero;
    }

    private bool IsUpdateCheckDue(bool ignoreFailureBackoff = false)
    {
        var now = _utcNow();
        if (!ignoreFailureBackoff && _updateRetryAfterUtc is { } retryAfter)
        {
            var remaining = retryAfter - now;
            if (remaining > TimeSpan.Zero && remaining <= _updateRetryDuration + TimeSpan.FromMinutes(5))
            {
                return false;
            }
        }
        if (_lastUpdateCheckUtc is not { } last) return true;
        var elapsed = now - last;
        // システム時刻が大幅に過去へ巻き戻った場合も確認が停止しないよう再確認対象とする
        if (elapsed < -TimeSpan.FromMinutes(5)) return true;
        var hours = Math.Clamp(_settings.EffectiveAutoUpdate.IntervalHours, 1, AutoUpdateSettings.MaxIntervalHours);
        return elapsed >= TimeSpan.FromHours(hours);
    }

    private void ScheduleAutoUpdates(bool includeFirstCheck)
    {
        _timers.Cancel(TimerUpdateStartup);
        _timers.Cancel(TimerUpdatePeriodic);
        _timers.Cancel(TimerUpdateResume);
        if (_updateChannel is not { AllowsBackgroundChecks: true })
        {
            _log?.Info($"自動更新スケジュールをスキップしました (allows_bg={_updateChannel?.AllowsBackgroundChecks ?? false})");
            return;
        }
        var au = _settings.EffectiveAutoUpdate;
        if (!au.Enabled)
        {
            _log?.Info("自動更新がオフのためスケジュールしません");
            return;
        }

        var intervalHours = Math.Clamp(au.IntervalHours, 1, AutoUpdateSettings.MaxIntervalHours);
        var intervalMs = intervalHours * 3_600_000;
        var pollMs = Math.Min(intervalMs, AutoUpdatePollIntervalMs);
        _log?.Info($"自動更新を予約しました (interval_hours={intervalHours}, poll_ms={pollMs}, first_check={includeFirstCheck})");

        if (includeFirstCheck)
        {
            _timers.SetOnce(TimerUpdateStartup, AutoUpdateFirstCheckDelayMs, () =>
            {
                _log?.Info("起動後の初回自動更新タイマーが発火しました");
                CheckForUpdates(manual: false);
            });
        }
        _timers.SetInterval(TimerUpdatePeriodic, pollMs, OnPeriodicUpdateTick);
    }

    private void OnPeriodicUpdateTick()
    {
        if (_shuttingDown || _suspendedForUpdate || !_settings.EffectiveAutoUpdate.Enabled) return;
        if (_resumeGraceUntilUtc is { } graceUntil)
        {
            var remaining = graceUntil - _utcNow();
            if (remaining > TimeSpan.Zero && remaining <= TimeSpan.FromMinutes(5)) return;
            _resumeGraceUntilUtc = null;
        }
        if (!IsUpdateCheckDue()) return;
        _log?.Info("定期自動更新の間隔に達したため更新を確認します");
        CheckForUpdates(manual: false);
    }

    /// <summary>スリープ復帰時（WM_POWERBROADCAST）に実時計で間隔経過していれば、ネットワーク復帰を待ってから確認する。</summary>
    public void OnPowerResume()
    {
        if (_shuttingDown || _suspendedForUpdate || _updateChannel is not { AllowsBackgroundChecks: true }) return;
        if (!_settings.EffectiveAutoUpdate.Enabled) return;
        if (!IsUpdateCheckDue(ignoreFailureBackoff: true)) return;
        ResetUpdateBackoff();
        _resumeGraceUntilUtc = _utcNow().AddMilliseconds(AutoUpdateResumeDelayMs);
        _log?.Info($"スリープ復帰を検知し、前回確認から指定間隔を超えているため {AutoUpdateResumeDelayMs / 1000} 秒後に更新を確認します");
        _timers.SetOnce(TimerUpdateResume, AutoUpdateResumeDelayMs, () =>
        {
            _resumeGraceUntilUtc = null;
            if (_shuttingDown || _suspendedForUpdate || !_settings.EffectiveAutoUpdate.Enabled) return;
            if (!IsUpdateCheckDue(ignoreFailureBackoff: true)) return;
            _log?.Info("スリープ復帰後の自動更新確認を実行します");
            CheckForUpdates(manual: false);
        });
    }

    public void SetAutoUpdateEnabled(bool enabled)
    {
        _settings = _settings with { AutoUpdate = _settings.EffectiveAutoUpdate with { Enabled = enabled } };
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        ResetUpdateBackoff();
        if (!_shuttingDown) ScheduleAutoUpdates(includeFirstCheck: enabled);
        _platform.UpdateSettingsWindow(
            _settings,
            _isStartupEnabledQuery?.Invoke() ?? false,
            statusMessage: saved ? (enabled ? "新しいバージョンを自動で確認するようにしました" : "新しいバージョンの自動確認をオフにしました") : "設定の保存に失敗しました",
            statusIsError: !saved);
    }

    public void SetAutoUpdateIntervalHours(int hours)
    {
        var clamped = Math.Clamp(hours, 1, AutoUpdateSettings.MaxIntervalHours);
        _settings = _settings with { AutoUpdate = _settings.EffectiveAutoUpdate with { IntervalHours = clamped } };
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        ResetUpdateBackoff();
        if (!_shuttingDown)
        {
            // 初回確認前（起動直後 15 秒以内）なら初回確認タイマーを維持し、既に経過超過していればすぐ確認する
            var needInitial = _lastUpdateCheckUtc is null;
            ScheduleAutoUpdates(includeFirstCheck: needInitial);
            if (!needInitial && _settings.EffectiveAutoUpdate.Enabled && IsUpdateCheckDue())
            {
                _log?.Info("確認間隔の短縮により次回確認時刻を過ぎているため確認を実行します");
                CheckForUpdates(manual: false);
            }
        }
        _platform.UpdateSettingsWindow(
            _settings,
            _isStartupEnabledQuery?.Invoke() ?? false,
            statusMessage: saved ? $"自動更新の確認間隔を {clamped} 時間ごとに変更しました" : "設定の保存に失敗しました",
            statusIsError: !saved);
    }

    public void CheckForUpdates(bool manual)
    {
        if (_updateChannel is null || _shuttingDown || _updatePhase == UpdatePhase.Applying) return;
        if (manual) ResetUpdateBackoff();
        if (manual && _updateChannel.ManualCheckUnavailableMessage is { } unavailable)
        {
            _platform.NotifyTray("LiltSpace 更新", unavailable);
            ShowUpdateStatus(unavailable, isError: false);
            return;
        }
        if (_updateCheckInFlight)
        {
            _manualCheckPending |= manual;
            if (manual)
            {
                SetUpdatePhase(UpdatePhase.Checking);
                ShowUpdateStatus("新しいバージョンを確認しています…", isError: false);
            }
            _log?.Info($"更新確認がすでに進行中のため合流します (manual={manual})");
            return;
        }
        if (!manual && !_updateChannel.AllowsBackgroundChecks) return;

        _updateCheckInFlight = true;
        _manualCheckPending = manual;
        _updateCheckStartedUtc = _utcNow();
        _updateCheckStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _log?.Info($"更新確認を開始します (manual={manual}, phase={_updatePhase})");
        // 準備済みの版がある間の定期確認では、ボタンを「確認中」に戻さない
        if (manual || _updatePhase != UpdatePhase.Ready) SetUpdatePhase(UpdatePhase.Checking);
        if (manual) ShowUpdateStatus("新しいバージョンを確認しています…", isError: false);
        _updateChannel.Check(manual, (outcome, isManual) =>
            _platform.PostUiAction(() => OnUpdateCheckCompleted(outcome, isManual)));
    }

    private void OnUpdateCheckCompleted(UpdateCheckOutcome outcome, bool manual)
    {
        _updateCheckInFlight = false;
        manual |= _manualCheckPending;
        _manualCheckPending = false;
        var applyQueued = _applyAfterCheckCompletes;
        _applyAfterCheckCompletes = false;
        if (_shuttingDown || _updatePhase == UpdatePhase.Applying) return;

        var elapsedMs = _updateCheckStartedTicks > 0
            ? (int)Math.Round((System.Diagnostics.Stopwatch.GetTimestamp() - _updateCheckStartedTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency)
            : 0;
        if (outcome.Status is UpdateCheckStatus.ReadyToInstall or UpdateCheckStatus.UpToDate)
        {
            ResetUpdateBackoff();
            _lastUpdateCheckUtc = _updateCheckStartedUtc != default ? _updateCheckStartedUtc : _utcNow();
            _platform.SetLastUpdateCheckTime(_lastUpdateCheckUtc);
        }
        else if (outcome.Status == UpdateCheckStatus.NotAvailable)
        {
            var hours = Math.Clamp(_settings.EffectiveAutoUpdate.IntervalHours, 1, AutoUpdateSettings.MaxIntervalHours);
            _updateRetryDuration = TimeSpan.FromHours(hours);
            _updateRetryAfterUtc = _utcNow() + _updateRetryDuration;
        }
        else
        {
            _consecutiveUpdateFailures++;
            var idx = Math.Clamp(_consecutiveUpdateFailures - 1, 0, UpdateFailureBackoffMinutes.Length - 1);
            var maxMinutes = Math.Clamp(_settings.EffectiveAutoUpdate.IntervalHours, 1, AutoUpdateSettings.MaxIntervalHours) * 60;
            var backoffMin = Math.Min(UpdateFailureBackoffMinutes[idx], maxMinutes);
            _updateRetryDuration = TimeSpan.FromMinutes(backoffMin);
            _updateRetryAfterUtc = _utcNow() + _updateRetryDuration;
            _log?.Info($"更新確認の失敗に伴い次回自動確認まで {backoffMin} 分バックオフします (failures={_consecutiveUpdateFailures})");
        }
        _log?.Info($"更新確認が完了しました (status={outcome.Status}, manual={manual}, elapsed_ms={elapsedMs})");

        switch (outcome.Status)
        {
            case UpdateCheckStatus.ReadyToInstall:
            {
                // Store 版は新しい版の番号を知る手段がない。空文字は「版番号なしで準備済み」
                var version = outcome.RemoteVersion?.Trim() ?? "";
                _readyUpdateVersion = version;
                SetUpdatePhase(UpdatePhase.Ready);
                var label = version.Length > 0 ? $"v{version}" : "新しいバージョン";
                var message = outcome.DownloadPending
                    ? $"{label} が利用可能です。「更新して再起動」でダウンロードして適用します。"
                    : $"{label} の準備ができました。「更新して再起動」で適用します。";
                _log?.Info($"更新を確認しました: {label} (download_pending={outcome.DownloadPending})");
                if (applyQueued)
                {
                    ApplyUpdateAndRestart();
                    return;
                }
                if (manual || !string.Equals(_announcedUpdateVersion, version, StringComparison.OrdinalIgnoreCase))
                {
                    _announcedUpdateVersion = version;
                    _log?.Info($"更新通知を送出します: {message}");
                    _platform.NotifyTray("LiltSpace の新しいバージョン", message);
                }
                ShowUpdateStatus(message, isError: false);
                break;
            }
            case UpdateCheckStatus.UpToDate:
                _readyUpdateVersion = null;
                SetUpdatePhase(UpdatePhase.Idle);
                if (manual || applyQueued)
                {
                    var message = $"最新バージョンです (v{outcome.CurrentVersion})";
                    _platform.NotifyTray("LiltSpace", message);
                    ShowUpdateStatus(message, isError: false);
                }
                break;
            case UpdateCheckStatus.NotAvailable:
            {
                SetUpdatePhase(_readyUpdateVersion is null ? UpdatePhase.Idle : UpdatePhase.Ready);
                if (applyQueued && _updatePhase == UpdatePhase.Ready)
                {
                    ApplyUpdateAndRestart();
                    return;
                }
                var message = outcome.ErrorMessage ?? "この版では更新を確認できません";
                _log?.Info($"更新を確認できない入手経路です: {message}");
                if (manual)
                {
                    _platform.NotifyTray("LiltSpace 更新", message);
                    ShowUpdateStatus(message, isError: false);
                }
                break;
            }
            default:
            {
                SetUpdatePhase(_readyUpdateVersion is null ? UpdatePhase.Idle : UpdatePhase.Ready);
                if (applyQueued && _updatePhase == UpdatePhase.Ready)
                {
                    ApplyUpdateAndRestart();
                    return;
                }
                var error = outcome.ErrorMessage ?? "更新の確認に失敗しました";
                _log?.Warn($"更新の確認に失敗しました: {error}");
                if (manual)
                {
                    _platform.NotifyTray("LiltSpace 更新確認エラー", error, warning: true);
                    ShowUpdateStatus(error, isError: true);
                }
                break;
            }
        }
    }

    public void ApplyUpdateAndRestart()
    {
        if (_updateChannel is null || _shuttingDown || _updatePhase != UpdatePhase.Ready) return;
        if (_updateCheckInFlight)
        {
            // 裏で定期確認（MSI ダウンロードや Store 照会）が進行中なら、完了直後に安全に適用へ進める
            _applyAfterCheckCompletes = true;
            _log?.Info("進行中の更新確認が完了次第、更新を適用します");
            ShowUpdateStatus("確認の完了を待ってから更新を始めます…", isError: false);
            return;
        }

        if (_updateChannel.ApplyMode == UpdateApplyMode.InstallerAfterExit)
        {
            var (ok, msiPath, error) = _updateChannel.PrepareInstallerForExit();
            if (!ok || string.IsNullOrWhiteSpace(msiPath))
            {
                var message = error ?? "更新インストーラの準備に失敗しました";
                _platform.NotifyTray("LiltSpace 更新エラー", message, warning: true);
                ShowUpdateStatus(message, isError: true);
                return;
            }
            PendingUpdateMsiPathAfterExit = msiPath;
            Shutdown(saveSessionLayout: true);
            _platform.RequestQuit();
            return;
        }

        SetUpdatePhase(UpdatePhase.Applying);
        var uptime = _uptime?.Invoke() ?? MinUptimeForRestartAfterUpdate;
        var wait = MinUptimeForRestartAfterUpdate - uptime;
        if (wait > TimeSpan.Zero)
        {
            var seconds = (int)Math.Ceiling(wait.TotalSeconds);
            ShowUpdateStatus($"約 {seconds} 秒後に更新を始めます…", isError: false);
            _platform.NotifyTray("LiltSpace", $"約 {seconds} 秒後に更新を始めます。始まると、隠しているウィンドウはいったんすべて画面に戻ります。");
            _timers.SetOnce(TimerUpdateApply, (int)Math.Ceiling(wait.TotalMilliseconds), BeginInPlaceUpdate);
            return;
        }
        BeginInPlaceUpdate();
    }

    /// <summary>
    /// Store の更新はインストール時に Windows がこのプロセスを終了させる。その前に、隠した窓を全部戻し、
    /// 配置を記憶し、ジャーナルを空にしてから始める。更新が戻ってきたら（キャンセル・失敗）元の稼働に戻す。
    /// </summary>
    private void BeginInPlaceUpdate()
    {
        if (_updateChannel is null || _shuttingDown) return;
        _log?.Info("Store の更新を適用します。隠したウィンドウを戻してから始めます");
        ShowUpdateStatus("更新を適用しています…（終わると自動で開き直します）", isError: false);
        _shuttingDown = true;
        _suspendedForUpdate = true;
        foreach (var name in ControllerTimers) _timers.Cancel(name);
        ReleaseWindows(saveSessionLayout: true);
        try { _beforeInPlaceUpdate?.Invoke(); }
        catch (Exception ex) { _log?.Warn($"更新前の準備に失敗しました: {ex.Message}"); }
        _updateChannel.InstallInPlace(outcome => _platform.PostUiAction(() => OnInPlaceUpdateReturned(outcome)));
    }

    private void OnInPlaceUpdateReturned(UpdateInstallOutcome outcome)
    {
        if (!_suspendedForUpdate) return;
        _suspendedForUpdate = false;
        try { _afterInPlaceUpdateReturned?.Invoke(); }
        catch (Exception ex) { _log?.Warn($"更新後の後始末に失敗しました: {ex.Message}"); }
        ResumeAfterUpdate();

        switch (outcome.Status)
        {
            case UpdateInstallStatus.Completed:
                _readyUpdateVersion = null;
                SetUpdatePhase(UpdatePhase.Idle);
                _log?.Info("更新のインストールが終わりましたが、アプリは終了されませんでした");
                _platform.NotifyTray("LiltSpace", "更新をインストールしました。LiltSpace を終了して開き直すと新しいバージョンで動きます。");
                ShowUpdateStatus("更新をインストールしました。開き直すと新しいバージョンになります", isError: false);
                break;
            case UpdateInstallStatus.Canceled:
                SetUpdatePhase(UpdatePhase.Ready);
                _log?.Info("更新はキャンセルされました");
                _platform.NotifyTray("LiltSpace", "更新をキャンセルしました。スペースの状態を元に戻しました。");
                ShowUpdateStatus("更新をキャンセルしました", isError: false);
                break;
            default:
            {
                SetUpdatePhase(UpdatePhase.Ready);
                var error = outcome.ErrorMessage ?? "更新を適用できませんでした";
                _log?.Warn($"更新の適用に失敗しました: {error}");
                _platform.NotifyTray("LiltSpace 更新エラー", $"更新を適用できませんでした: {error}", warning: true);
                ShowUpdateStatus($"更新を適用できませんでした: {error}", isError: true);
                break;
            }
        }
    }

    /// <summary>更新前に戻した窓を、起動時と同じく記憶した構成でスペースへ振り分け直し、通常の稼働を再開する。</summary>
    private void ResumeAfterUpdate()
    {
        _shuttingDown = false;
        var failedHotkeys = RegisterAllHotkeys();
        _currentTopologyKey = null;
        _displayChangedSinceRestore = false;
        ReconcileCore(showNotice: false, keepInPlace: null);
        if (_settings.RestoreLayoutOnRestart && _sessionLayout is not null && _topologyMemory.All.Count > 0)
        {
            // 更新開始前に立てた CleanExit=true マーカーを解除して通常稼働へ戻す
            _layoutDirty = true;
            WriteRememberedLayouts(cleanExit: false);
        }
        if (_displaySettling)
        {
            // 止める直前に表示が変わっていた。取り消した待ち時間を置き直し、落ち着いてから構成を戻す
            _timers.SetOnce(TimerDisplay, DisplayDebounceMs, OnDisplaySettled);
        }
        _timers.SetInterval(TimerReconcile, ReconcileIntervalMs, OnReconcileTick);
        _timers.SetInterval(TimerPendingRetry, PendingRetryIntervalMs, RetryPendingShowAndParkCheck);
        ScheduleAutoUpdates(includeFirstCheck: false);
        SyncPreCoverArmed();
        if (failedHotkeys.Count > 0)
        {
            _platform.NotifyTray("ホットキー競合", $"一部ホットキーを登録できませんでした: {failedHotkeys[0]}", warning: true);
        }
    }

    private void SetUpdatePhase(UpdatePhase phase)
    {
        _updatePhase = phase;
        var version = (phase is UpdatePhase.Ready or UpdatePhase.Applying) && !string.IsNullOrEmpty(_readyUpdateVersion) ? _readyUpdateVersion : null;
        _platform.SetUpdateState(new UpdateUiState(phase, version));
    }

    private void ShowUpdateStatus(string message, bool isError) =>
        _platform.UpdateSettingsWindow(_settings, _isStartupEnabledQuery?.Invoke() ?? false, message, isError);

    private void LoadRememberedLayouts()
    {
        if (!_settings.RestoreLayoutOnRestart)
        {
            _log?.Info("スペース記憶の読込をスキップしました (RestoreLayoutOnRestart=false)");
            return;
        }
        if (_sessionLayout is null) return;
        var (dto, reason) = _sessionLayout.LoadDetailed(_sessionId, _logonLuid);
        if (dto is null)
        {
            _log?.Info($"スペース記憶を読み込めませんでした (reason={reason}, session={_sessionId})");
            return;
        }

        var topologies = SessionLayoutStore.ReadTopologies(dto).ToList();
        if (topologies.Count == 0)
        {
            var legacy = SessionLayoutStore.ConvertLegacy(dto, DescribeMonitors(_platform.GetAllMonitors()));
            if (legacy is not null) topologies.Add(legacy);
        }
        _topologyMemory.Load(topologies);
        _log?.Info($"モニター構成ごとのスペース記憶を読み込みました (構成数={topologies.Count}, savedVer={dto.AppVersion ?? "legacy"}, cleanExit={dto.CleanExit}, watchdogRecovered={dto.WatchdogRecovered})");

        // ワンショットの保持マーカー（CleanExit / WatchdogRecovered / 旧 AppVersion）は復元処理の前に消費し、
        // 万一復元中や起動直後にクラッシュしても次回起動でクラッシュループしないようにする
        if (dto.CleanExit || dto.WatchdogRecovered ||
            (!string.IsNullOrWhiteSpace(_appVersion) && !string.Equals(dto.AppVersion?.Trim(), _appVersion.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            _sessionLayout.SaveTopologies(_topologyMemory.All, _sessionId, _logonLuid, _appVersion, cleanExit: false);
        }
    }

    private static List<TopologyMonitorDescriptor> DescribeMonitors(IReadOnlyList<MonitorInfo> monitors) =>
        monitors.Select(m => new TopologyMonitorDescriptor(m.Id, m.StableKey, m.IsPrimary, m.Bounds.Left, m.Bounds.Top)).ToList();

    private static string? TopologyKeyOf(IReadOnlyList<MonitorInfo> monitors) =>
        TopologyKey.From(monitors.Select(m => m.StableKey));

    /// <summary>モニター構成が変わったとき、その構成で最後に使っていたスペースとウィンドウ配置を戻す。</summary>
    /// <returns>窓を隠す・表示する・移すのいずれかを行ったか。</returns>
    /// <param name="justMoved">この整合で既に動かした窓。記憶どおりに見えても置き直す。</param>
    /// <param name="sameSetup">
    /// 構成は変わらず表示だけが変わった（解像度変更や抜き差しの瞬断）。記憶したモニターに残っている窓は
    /// Windows が整えた位置のままにし、別モニターへ寄せられた窓だけを戻す。
    /// </param>
    private bool TryRestoreTopology(string key, IReadOnlyList<MonitorInfo> monitors, TopologyApplyMode mode, IReadOnlySet<WindowRef> justMoved, bool sameSetup)
    {
        var saved = _topologyMemory.Get(key);
        if (saved is null)
        {
            if (_topologyMemory.All.Count > 0)
            {
                _log?.Info($"モニター構成の記憶とキーが一致しませんでした (mode={mode}, savedCount={_topologyMemory.All.Count})");
            }
            return false;
        }
        var match = TopologyMatcher.Match(saved.Monitors, DescribeMonitors(monitors));
        if (match.Count == 0)
        {
            _log?.Info($"モニター構成の記憶と接続モニターを対応付けできませんでした (mode={mode})");
            return false;
        }

        var monById = monitors.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var layout = new List<RememberedMonitorLayout>();
        var remembered = new Dictionary<WindowRef, WindowPlacement>();
        foreach (var (index, monitorId) in match.OrderBy(kv => kv.Key))
        {
            var mon = saved.Monitors[index];
            layout.Add(new RememberedMonitorLayout(
                monitorId,
                mon.ActiveIndex,
                mon.Spaces.Select(sp => new RememberedSpace(sp.LastFocused, sp.Windows.Select(w => w.Window).ToList())).ToList()));
            var target = monById[monitorId];
            var wa = target.WorkArea;
            foreach (var w in mon.Spaces.SelectMany(sp => sp.Windows))
            {
                PixelRect? abs = w.Rect is { } r
                    ? new PixelRect(wa.Left + r.X, wa.Top + r.Y, wa.Left + r.X + r.Width, wa.Top + r.Y + r.Height)
                    : null;
                remembered[w.Window] = new WindowPlacement(target.StableKey, abs, w.Maximized);
            }
        }

        var visible = _platform.GetManageableWindows(_platform.OwnPid, []);
        var foreground = _platform.GetForegroundWindow();
        var before = _manager.SnapshotState();
        var plan = _manager.ApplyTopologyLayout(layout, visible, _platform.IsSameWindowAlive, mode);

        var placements = new Dictionary<WindowRef, WindowPlacement>();
        var hidden = plan.Hide.ToHashSet();
        var onScreen = visible.Where(v => !v.IsMinimized && !v.IsParked).ToDictionary(v => v.Window, v => v.MonitorId);
        var monitorOf = visible.ToDictionary(v => v.Window, v => v.MonitorId);
        var alreadyPlaced = new HashSet<WindowRef>();
        foreach (var rel in plan.EffectiveRelocate)
        {
            if (sameSetup && !justMoved.Contains(rel.Window) &&
                monitorOf.TryGetValue(rel.Window, out var stayedOn) && stayedOn == rel.TargetMonitorId)
            {
                alreadyPlaced.Add(rel.Window);
                continue;
            }
            if (!remembered.TryGetValue(rel.Window, out var p) || !monById.TryGetValue(rel.TargetMonitorId, out var target) || p.MonitorKey != target.StableKey) continue;
            if (p.Rect is null && !p.Maximized) continue;
            placements[rel.Window] = p;
            if (!hidden.Contains(rel.Window) &&
                !justMoved.Contains(rel.Window) &&
                onScreen.TryGetValue(rel.Window, out var currentMonitor) &&
                currentMonitor == rel.TargetMonitorId &&
                IsAlreadyPlaced(rel.Window.Handle, p))
            {
                alreadyPlaced.Add(rel.Window);
            }
        }
        if (alreadyPlaced.Count > 0)
        {
            plan = plan with { Relocate = plan.EffectiveRelocate.Where(r => !alreadyPlaced.Contains(r.Window)).ToList() };
        }

        // 「タスクバーからも隠す」モードでは SW_HIDE 後にミニ DWM が使えないため、UI を固めない予算内で事前撮影する
        if (_settings.HideMode == AppSettings.HideModeHide && plan.Hide.Count > 0)
        {
            const int maxRestorePreviews = 6;
            const double previewBudgetMs = 80.0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var captured = 0;
            foreach (var w in plan.Hide)
            {
                if (captured >= maxRestorePreviews || sw.Elapsed.TotalMilliseconds >= previewBudgetMs) break;
                if (!_platform.IsWindowMinimized(w.Handle))
                {
                    _platform.EnsureWindowPreview(w.Handle);
                    captured++;
                }
            }
        }

        if (!ApplyPlan(plan, before, monitors, deferPostJournal: false, placements: placements)) return false;

        foreach (var (window, p) in placements)
        {
            if (alreadyPlaced.Contains(window)) continue;
            var target = monitors.First(m => m.StableKey == p.MonitorKey);
            if (p.Rect is { } abs) _savedWindowRects[(window.Handle, target.Id)] = abs;
            _windowPlacements[window.Handle] = p;
        }

        var focusLost = mode == TopologyApplyMode.Startup || plan.Hide.Any(w => w.Handle == foreground);
        if (focusLost && plan.Focus is long fh && fh > 0 && !IsLeftMinimized(fh))
        {
            _platform.TryActivateWindow(fh, restoreMinimized: false);
        }
        var changed = plan.Hide.Count > 0 || plan.Show.Count > 0 || plan.EffectiveRelocate.Count > 0;
        _log?.Info($"モニター構成の記憶からスペースを復元しました (mode={mode}, monitors={match.Count}, hidden={plan.Hide.Count}, shown={plan.Show.Count}, moved={plan.EffectiveRelocate.Count})");
        return changed;
    }

    private bool IsAlreadyPlaced(long hwnd, WindowPlacement p)
    {
        var zoomed = _platform.IsWindowZoomed(hwnd);
        if (zoomed != p.Maximized) return false;
        if (p.Rect is not { } want || zoomed) return true;
        return _platform.GetWindowRect(hwnd) is { } cur &&
               Math.Abs(cur.Left - want.Left) <= TopologySnapshot.RectTolerancePx &&
               Math.Abs(cur.Top - want.Top) <= TopologySnapshot.RectTolerancePx &&
               Math.Abs(cur.Width - want.Width) <= TopologySnapshot.RectTolerancePx &&
               Math.Abs(cur.Height - want.Height) <= TopologySnapshot.RectTolerancePx;
    }

    private void UpdateWindowPlacements(IReadOnlyList<VisibleWindow> visible, IReadOnlyDictionary<long, PixelRect> onScreenRects, IReadOnlyList<MonitorInfo> monitors)
    {
        var keyById = monitors.ToDictionary(m => m.Id, m => m.StableKey, StringComparer.Ordinal);
        foreach (var v in visible)
        {
            if (v.IsMinimized || v.IsParked || !keyById.TryGetValue(v.MonitorId, out var monitorKey)) continue;
            var h = v.Window.Handle;
            var zoomed = _platform.IsWindowZoomed(h);
            _windowPlacements.TryGetValue(h, out var previous);
            PixelRect? rect;
            if (zoomed)
            {
                // 最大化中は通常時の矩形が取れないので、同じモニターで最後に見た通常矩形を引き継ぐ
                rect = previous is not null && previous.MonitorKey == monitorKey ? previous.Rect : null;
            }
            else if (onScreenRects.TryGetValue(h, out var r))
            {
                rect = r;
            }
            else
            {
                continue;
            }
            _windowPlacements[h] = new WindowPlacement(monitorKey, rect, zoomed);
        }
    }

    private TopologySnapshot CaptureTopology(string key, IReadOnlyList<MonitorInfo> monitors)
    {
        var list = new List<TopologyMonitor>(monitors.Count);
        foreach (var m in monitors.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top))
        {
            var snap = _manager.GetMonitorSnapshot(m.Id);
            var wa = m.WorkArea;
            var spaces = snap.Spaces.Select(sp => new TopologySpace(
                sp.LastFocusedHandle,
                sp.Windows.Select(w =>
                {
                    if (!_windowPlacements.TryGetValue(w.Handle, out var p) || p.MonitorKey != m.StableKey)
                    {
                        return new TopologyWindow(w, null, false);
                    }
                    SavedRect? rel = p.Rect is { } r ? new SavedRect(r.Left - wa.Left, r.Top - wa.Top, r.Width, r.Height) : null;
                    return new TopologyWindow(w, rel, p.Maximized);
                }).ToList())).ToList();
            list.Add(new TopologyMonitor(m.StableKey, m.Id, m.IsPrimary, m.Bounds.Left, m.Bounds.Top, m.Bounds.Width, m.Bounds.Height, snap.ActiveIndex, spaces));
        }
        return new TopologySnapshot(key, list);
    }

    private void RememberTopology(string key, IReadOnlyList<MonitorInfo> monitors, bool writeNow)
    {
        _currentTopologyMonitors = monitors.ToList();
        if (_topologyMemory.Put(CaptureTopology(key, monitors)))
        {
            _layoutDirty = true;
        }
        if (writeNow)
        {
            WriteRememberedLayouts(cleanExit: false);
        }
        else if (_layoutDirty && _settings.RestoreLayoutOnRestart && !_layoutWriteScheduled)
        {
            _layoutWriteScheduled = true;
            _timers.SetOnce(TimerLayoutSave, LayoutSaveIntervalMs, () => WriteRememberedLayouts(cleanExit: false));
        }
    }

    private void WriteRememberedLayouts(bool cleanExit = false)
    {
        CancelLayoutWrite();
        if (!_layoutDirty || !_settings.RestoreLayoutOnRestart || _sessionLayout is null) return;
        if (_sessionLayout.SaveTopologies(_topologyMemory.All, _sessionId, _logonLuid, _appVersion, cleanExit))
        {
            _layoutDirty = false;
        }
        else
        {
            _log?.Warn("モニター構成ごとのスペース記憶を保存できませんでした");
        }
    }

    private void CancelLayoutWrite()
    {
        _layoutWriteScheduled = false;
        _timers.Cancel(TimerLayoutSave);
    }

    private void ForgetRememberedLayouts()
    {
        CancelLayoutWrite();
        _topologyMemory.Clear();
        _layoutDirty = false;
        _sessionLayout?.Clear();
    }

    /// <summary>窓の通常時の矩形と最大化状態。モニターは番号の振り直しに影響されない安定キーで持つ。</summary>
    private sealed record WindowPlacement(string MonitorKey, PixelRect? Rect, bool Maximized);

    public void Shutdown(bool saveSessionLayout = true)
    {
        if (_suspendedForUpdate)
        {
            // 更新の適用前に窓は戻し終えている。遅れて戻ってくる更新結果では稼働を再開しない
            _suspendedForUpdate = false;
            _timers.CancelAll();
            return;
        }
        if (_shuttingDown) return;
        _shuttingDown = true;

        _timers.CancelAll();
        ReleaseWindows(saveSessionLayout);
    }

    /// <summary>隠した窓をすべて戻し、配置を記憶してジャーナルを空にし、ホットキーを外す。</summary>
    private void ReleaseWindows(bool saveSessionLayout)
    {
        CancelPendingFollow();
        _platform.SetPreCoverArmed(false);
        _platform.CancelPreCover(keepCapture: false);
        _platform.CancelSpaceTransition();
        if (_platform.IsOverviewVisible)
        {
            _platform.CloseOverview(animate: false);
        }
        // 練習用のスペースを記憶に残さないよう、配置を記憶する前に片付ける
        EndTutorial();

        try
        {
            var monitors = _platform.GetAllMonitors();
            var key = TopologyKeyOf(monitors);
            if (key is not null && !_displaySettling && string.Equals(key, _currentTopologyKey, StringComparison.Ordinal))
            {
                _topologyMemory.Put(CaptureTopology(key, monitors));
            }
        }
        catch (Exception ex)
        {
            _log?.Warn($"スペース構成の記憶に失敗しました: {ex.Message}");
        }

        if (saveSessionLayout && _settings.RestoreLayoutOnRestart && _sessionLayout is not null)
        {
            try
            {
                _layoutDirty = true;
                WriteRememberedLayouts(cleanExit: true);
                _log?.Info($"モニター構成ごとのスペース記憶を保存しました（構成数={_topologyMemory.All.Count}、次回再起動時に自動復元）");
            }
            catch (Exception ex)
            {
                _log?.Warn($"セッションレイアウトの保存に失敗しました: {ex.Message}");
            }
        }
        else if (!_settings.RestoreLayoutOnRestart)
        {
            _sessionLayout?.Clear();
        }

        var plan = _manager.RestoreAll();
        var toRestore = plan.Show.Concat(_pendingShow).Distinct().ToList();
        _pendingShow.Clear();
        foreach (var w in RestoreWindowsAndUpdateJournal(toRestore))
        {
            _pendingShow.Add(w);
        }

        foreach (var id in HotkeyIds.Values)
        {
            _platform.UnregisterHotkey(id);
        }
    }

    /// <summary>
    /// クラッシュ復旧済み（EmergencyRestore 後）の後始末のみを行い、ウィンドウの二重 Show やジャーナル消去を避ける。
    /// </summary>
    public void CleanupAfterCrash()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        try { CancelPendingFollow(); } catch { }
        try { _timers.CancelAll(); } catch { }
        try { _platform.SetPreCoverArmed(false); } catch { }
        try { _platform.CancelPreCover(keepCapture: false); } catch { }
        try { _platform.CancelSpaceTransition(); } catch { }
        try
        {
            if (_platform.IsOverviewVisible) _platform.CloseOverview(animate: false);
        }
        catch { }
        foreach (var id in HotkeyIds.Values)
        {
            try { _platform.UnregisterHotkey(id); } catch { }
        }
    }

    public void HandleHotkey(int hotkeyId)
    {
        if (_shuttingDown || !ActionsById.TryGetValue(hotkeyId, out var action)) return;

        switch (action)
        {
            case HotkeyAction.ToggleMissionControl:
                ToggleOverview();
                break;
            case HotkeyAction.SwitchLeft:
                SwitchSpaceOnTargetMonitor(-1);
                break;
            case HotkeyAction.SwitchRight:
                SwitchSpaceOnTargetMonitor(1);
                break;
            case HotkeyAction.MoveWindowLeft:
                MoveForegroundWindow(-1);
                break;
            case HotkeyAction.MoveWindowRight:
                MoveForegroundWindow(1);
                break;
            case HotkeyAction.AddSpace:
                AddSpaceOnTargetMonitor();
                break;
            case HotkeyAction.RemoveSpace:
                RemoveSpaceOnTargetMonitor();
                break;
        }
    }

    public void HandleDisplayChange()
    {
        if (_shuttingDown) return;
        PauseTutorial();
        if (!_displaySettling && _currentTopologyKey is { } key && _currentTopologyMonitors is { } before)
        {
            // 定期整合を待たずに、直前のスペース操作まで含めた変更前の状態を記憶しておく
            RememberTopology(key, before, writeNow: false);
        }
        _displaySettling = true;
        CancelPendingFollow();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerMcThumbRefresh);
        _timers.Cancel(TimerMcRefocus);
        _timers.Cancel(TimerDelayedFocus);
        _platform.SetPreCoverArmed(false);
        _platform.CancelPreCover(keepCapture: false);
        _platform.CancelSpaceTransition();
        _platform.ClearFullSpaceSnapshots();
        _timers.SetOnce(TimerDisplay, DisplayDebounceMs, OnDisplaySettled);
    }

    private void OnDisplaySettled()
    {
        _displaySettling = false;
        _displayChangedSinceRestore = true;
        _platform.RefreshTaskbarRects();
        Reconcile(showNotice: true);
        RefreshOverviewIfVisible();
        SyncPreCoverArmed();
        ResumeTutorial();
    }

    /// <summary>
    /// Store / Restart Manager の WM_QUERYENDSESSION(ENDSESSION_CLOSEAPP) 受信時に、
    /// 非破壊で最新スペース構成を CleanExit=true として保存しておく（キャンセル時は継続稼働できる）。
    /// </summary>
    public void PrepareForAppUpdateEndSession()
    {
        if (_shuttingDown || !_settings.RestoreLayoutOnRestart || _sessionLayout is null) return;
        EndTutorial();
        try
        {
            var monitors = _platform.GetAllMonitors();
            var key = TopologyKeyOf(monitors);
            if (key is not null && !_displaySettling && string.Equals(key, _currentTopologyKey, StringComparison.Ordinal))
            {
                _topologyMemory.Put(CaptureTopology(key, monitors));
            }
            _layoutDirty = true;
            WriteRememberedLayouts(cleanExit: true);
            _log?.Info("アプリ更新の事前通知を受けてスペース記憶を先行保存しました");
        }
        catch (Exception ex)
        {
            _log?.Warn($"アプリ更新前のスペース先行保存に失敗しました: {ex.Message}");
        }
    }

    /// <summary>WM_ENDSESSION(wParam == 0) で終了がキャンセルされた場合、一時的に立てた CleanExit マーカーを戻す。</summary>
    public void HandleEndSessionCanceled()
    {
        if (_shuttingDown || !_settings.RestoreLayoutOnRestart || _sessionLayout is null) return;
        if (_topologyMemory.All.Count == 0) return;
        _layoutDirty = true;
        WriteRememberedLayouts(cleanExit: false);
    }

    public void HandleEndSession(bool isAppUpdate = false)
    {
        if (isAppUpdate || _updatePhase == UpdatePhase.Applying)
        {
            // Store / Restart Manager によるアプリ更新（ENDSESSION_CLOSEAPP）またはアプリ内更新適用中の終了要求。
            // 更新後の再起動でスペース構成を復元するため、記憶は消さずに未保存ならここで保存・復元まで済ませる。
            _log?.Info($"アプリ更新に伴う終了通知を受信しました (isAppUpdate={isAppUpdate}, phase={_updatePhase}, shuttingDown={_shuttingDown})");
            Shutdown(saveSessionLayout: !_shuttingDown);
            return;
        }
        ForgetRememberedLayouts();
        Shutdown(saveSessionLayout: false);
    }

    private void OnReconcileTick()
    {
        if (_shuttingDown || _displaySettling || _platform.IsOverviewInteracting || _platform.IsSwipeActive) return;
        // 前面化への追従を待つ間は取り込まない（新しいダイアログが今のスペースに入ると、追従の切替で隠れてしまう）
        if (_followCandidates.Count > 0) return;
        Reconcile(showNotice: true);
        AdvanceTutorial();
    }

    private void RetryPendingShowAndParkCheck()
    {
        if (_shuttingDown || _displaySettling || _platform.IsSwipeActive) return;
        try { _hider.CheckParked(); } catch { }
        SyncPreCoverArmed();

        if (_pendingShow.Count == 0) return;
        var stillFailed = new List<WindowRef>();
        foreach (var w in _pendingShow.ToList())
        {
            if (!_platform.IsSameWindowAlive(w)) continue;
            if (!_hider.Show(w))
            {
                stillFailed.Add(w);
            }
        }
        _pendingShow.Clear();
        foreach (var w in stillFailed) _pendingShow.Add(w);
        FlushJournal();
    }

    // --- 前面化追従・最小化解除 0ms 追従・タスクバー先行カバー ---

    private bool HidesByMinimizing() =>
        _settings.HideMode == AppSettings.HideModeMinimize && !_hider.ParksWindows();

    private bool TaskbarClickMayRestore() =>
        HidesByMinimizing() || (_settings.HideMode == AppSettings.HideModeMinimize && _hider.HasMinimizedHidden());

    private void SyncPreCoverArmed()
    {
        var armed = !_shuttingDown &&
                    !_displaySettling &&
                    TaskbarClickMayRestore() &&
                    _manager.HiddenWindows().Count > 0 &&
                    !_platform.IsOverviewVisible;
        _platform.SetPreCoverArmed(armed);
    }

    private void CancelPendingFollow()
    {
        _timers.Cancel(TimerFollowForeground);
        _followCandidates.Clear();
        _taskSwitcherActive = false;
        _taskSwitcherGraceStartAt = null;
        _pendingFollowFromTaskSwitcher = false;
        _pendingFollowSwitcherScope = null;
        _pendingFollowSwitchKeyActive = false;
        _pendingFollowSwitchKeyScope = null;
        _pendingHiddenFollowTarget = null;
    }

    public void OnOwnWindowActivated()
    {
        if (_shuttingDown) return;
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        _taskSwitcherActive = false;
        _taskSwitcherGraceStartAt = null;
        _pendingFollowFromTaskSwitcher = false;
        _pendingFollowSwitcherScope = null;
        _pendingFollowSwitchKeyActive = false;
        _pendingFollowSwitchKeyScope = null;
        _pendingHiddenFollowTarget = null;
    }

    public void OnTaskbarMouseDown(bool cacheable = true)
    {
        if (_shuttingDown || _displaySettling || _platform.IsOverviewVisible) return;
        if (!TaskbarClickMayRestore()) return;

        var monitors = _platform.GetAllMonitors();
        var targets = new List<PreCaptureTarget>();
        foreach (var mon in monitors)
        {
            var snap = _manager.GetMonitorSnapshot(mon.Id);
            var hasHidden = snap.Spaces.Any(s => !s.IsActive && s.Windows.Count > 0);
            if (!hasHidden) continue;
            var activeSpace = snap.Spaces.FirstOrDefault(s => s.IsActive);
            if (activeSpace is null) continue;
            targets.Add(new PreCaptureTarget(mon, activeSpace.SpaceId, activeSpace.Windows.Select(w => w.Handle).ToList()));
        }
        if (targets.Count > 0)
        {
            _platform.PreCaptureSpaceTransition(targets, cacheable);
        }
    }

    public void OnTaskbarMouseUp(bool showPreCover = true)
    {
        if (_shuttingDown || _displaySettling || _platform.IsOverviewVisible) return;
        _lastTaskbarClickAt = _manager.CurrentTimestamp;
        if (showPreCover && TaskbarClickMayRestore() && _manager.HiddenWindows().Count > 0)
        {
            _platform.ShowPreCover(TransitionTimings.PreCoverTimeoutMs);
        }
    }

    public void OnNonTaskbarMouseDown()
    {
        if (_shuttingDown) return;
        _platform.CancelPreCover(keepCapture: false);
    }

    public void OnWindowMinimized(long hwnd, long rootOwner)
    {
        if (_shuttingDown) return;
        if (_platform.IsPreCoverActive)
        {
            _platform.CancelPreCover(keepCapture: false);
        }
    }

    public void OnWindowRestored(long hwnd, long rootOwner)
    {
        if (_shuttingDown) return;
        try
        {
            FollowRestoredWindow(hwnd, rootOwner);
        }
        finally
        {
            if (_platform.IsPreCoverActive)
            {
                _platform.CancelPreCover(keepCapture: false);
            }
        }
    }

    private void FollowRestoredWindow(long hwnd, long rootOwner)
    {
        if (_shuttingDown || _displaySettling || _platform.IsOverviewVisible) return;
        if ((hwnd > 0 && _manager.ConsumeRecentShowEvent(hwnd)) ||
            (rootOwner > 0 && rootOwner != hwnd && _manager.ConsumeRecentShowEvent(rootOwner)))
        {
            return;
        }

        var before = LocateHiddenForeground(hwnd, rootOwner);
        if (before is null) return;

        var (beforeHandle, beforeMonId, beforeIndex) = before.Value;
        CancelPendingFollow();
        _platform.CancelOverviewCloseAnimation();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);

        var monitors = _platform.GetAllMonitors();
        var monBefore = monitors.FirstOrDefault(m => m.Id == beforeMonId);
        if (monBefore is null) return;

        var statusBefore = _manager.GetStatus(beforeMonId);
        var dirBefore = beforeIndex > (statusBefore.Current - 1) ? 1 : -1;
        var srcSpaceIdBefore = _manager.ActiveSpaceId(beforeMonId);
        var srcHandlesBefore = _manager.ActiveWindows(beforeMonId).Select(w => w.Handle).ToList();
        var hadPreCover = _platform.IsPreCoverActive;

        // 0ms 最優先でスライドオーバーレイを被せ、先行カバーから継ぎ目なく引き継ぐ
        var transitionBegun = false;
        try
        {
            _platform.BeginSpaceTransition(
                monBefore,
                dirBefore,
                srcSpaceIdBefore,
                srcHandlesBefore,
                cacheSourceSnapshot: false,
                preferCachedSource: true);
            transitionBegun = true;
            var oldSrc = _platform.LastTransitionBeginSource;

            var keep = new List<long> { beforeHandle };
            foreach (var hw in _manager.HiddenWindows())
            {
                if (hw.Handle != beforeHandle) keep.Add(hw.Handle);
            }
            Reconcile(showNotice: false, keepInPlace: keep);

            var after = LocateHiddenForeground(hwnd, rootOwner);
            if (after is null)
            {
                _platform.CancelSpaceTransition();
                FlushJournal();
                return;
            }

            var (handle, monId, index) = after.Value;
            _hider.ClearUserMinimized(handle);
            NoteLastUsedInActiveSpace(monId, excludeA: handle, excludeB: hwnd);
            _manager.SetSpaceFocus(monId, index, handle);
            _log?.Info($"復元された hwnd=0x{handle:X} を追ってスペース {index + 1} へ切り替えます（{monId}; pre_cover={hadPreCover}, old_src={oldSrc}）");

            var monAfter = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monId);
            if (monAfter is null)
            {
                _platform.CancelSpaceTransition();
                FlushJournal();
                return;
            }

            var statusAfterCheck = _manager.GetStatus(monId);
            var dirAfter = index > (statusAfterCheck.Current - 1) ? 1 : -1;
            var reuseBegun = string.Equals(monId, beforeMonId, StringComparison.Ordinal) && dirAfter == dirBefore;
            if (!reuseBegun)
            {
                _platform.CancelSpaceTransition();
                transitionBegun = false;
            }

            SwitchToIndex(
                monAfter,
                index,
                useSlide: true,
                cacheSourceSnapshot: false,
                preferCachedSource: true,
                transitionAlreadyBegun: reuseBegun);
            transitionBegun = false;
            _manager.ConsumeRecentShowEvent(handle);
        }
        catch
        {
            if (transitionBegun)
            {
                _platform.CancelSpaceTransition();
                FlushJournal();
            }
            throw;
        }
    }

    public void OnForegroundChanged(long hwnd, long rootOwner)
    {
        if (_shuttingDown) return;

        if (_platform.IsForegroundStagingWindow(hwnd))
        {
            // Windows 11 の遷移中ステージング窓は PreCover やタスクスイッチャー状態を崩さずに素通りさせる
            return;
        }

        var activatedAt = _manager.CurrentTimestamp;
        if (_platform.IsTaskSwitcherWindow(hwnd))
        {
            // Windows の Alt+Tab / Win+Tab タスクスイッチャーが開いたことを記録（直後の選択を追従対象にし、残像混入も防ぐ）
            _taskSwitcherActive = true;
            _taskSwitcherOpenedAt = activatedAt;
            _taskSwitcherGraceStartAt = null;
            _timers.Cancel(TimerPreFocus);
            _timers.Cancel(TimerDelayedFocus);
            if (_platform.IsPreCoverActive)
            {
                _platform.CancelPreCover(keepCapture: false);
            }
            return;
        }

        // シェル一時窓を挟んだ猶予が期限切れになっていればスイッチャー状態を失効させる
        if (_taskSwitcherActive &&
            _taskSwitcherGraceStartAt is long graceStart &&
            _manager.ElapsedBetween(graceStart, activatedAt).TotalSeconds > TaskSwitcherShellGraceSeconds)
        {
            _taskSwitcherActive = false;
            _taskSwitcherGraceStartAt = null;
        }

        var inputTickAtEvent = _platform.GetLastInputTick();
        var sysTickAtEvent = _platform.GetCurrentTickCount();
        var hiddenLoc = LocateHiddenForeground(hwnd, rootOwner);
        var trackedActive = hiddenLoc is null && IsTrackedActiveSpaceWindow(hwnd, rootOwner);

        var fromTaskSwitcher = false;
        var switcherOpenedAt = 0L;
        if (_taskSwitcherActive)
        {
            if (hiddenLoc is not null)
            {
                fromTaskSwitcher = true;
                switcherOpenedAt = _taskSwitcherOpenedAt;
                _taskSwitcherActive = false;
                _taskSwitcherGraceStartAt = null;
            }
            else if (trackedActive)
            {
                // Esc キャンセルや同一スペース内の窓選択ではワンショット状態を即座に消費する
                _taskSwitcherActive = false;
                _taskSwitcherGraceStartAt = null;
            }
            else
            {
                // Win+Tab / Alt+Tab 終了直後に Shell_TrayWnd / Progman 等が一瞬挟まるケースに備えて短い猶予で保持する
                _taskSwitcherGraceStartAt ??= activatedAt;
            }
        }

        var switchKeyActive = false;
        if (hiddenLoc is { } hl)
        {
            var scope = (hl.MonitorId, hl.SpaceIndex);
            // 隠し窓前面化時のみ GetAsyncKeyState を読み、非隠し窓イベントで押下ラッチを消費しない
            switchKeyActive = _platform.IsWindowSwitchKeyActiveOrPressed();
            if (fromTaskSwitcher)
            {
                _pendingFollowFromTaskSwitcher = true;
                _pendingFollowSwitcherOpenedAt = switcherOpenedAt;
                _pendingFollowSwitcherScope = scope;
            }
            else if (_pendingFollowSwitcherScope is { } swScope && swScope != scope)
            {
                _pendingFollowFromTaskSwitcher = false;
                _pendingFollowSwitcherScope = null;
            }

            if (switchKeyActive)
            {
                _pendingFollowSwitchKeyActive = true;
                _pendingFollowSwitchKeyScope = scope;
            }
            else if (_pendingFollowSwitchKeyScope is { } keyScope && keyScope != scope)
            {
                _pendingFollowSwitchKeyActive = false;
                _pendingFollowSwitchKeyScope = null;
            }

            var effectiveFromSwitcher = _pendingFollowFromTaskSwitcher && _pendingFollowSwitcherScope == scope;
            var effectiveSwitchKey = _pendingFollowSwitchKeyActive && _pendingFollowSwitchKeyScope == scope;
            if (!HiddenJustNow(hl.Handle, activatedAt, effectiveFromSwitcher, _pendingFollowSwitcherOpenedAt, inputTickAtEvent, sysTickAtEvent, effectiveSwitchKey))
            {
                // 実際に追従対象となる隠し窓イベントのみ、進行中スライドのフォーカス再設定を譲歩させる
                _pendingHiddenFollowTarget = scope;
                _timers.Cancel(TimerPreFocus);
                _timers.Cancel(TimerDelayedFocus);
            }
        }
        else if (trackedActive)
        {
            _pendingFollowFromTaskSwitcher = false;
            _pendingFollowSwitcherScope = null;
            _pendingFollowSwitchKeyActive = false;
            _pendingFollowSwitchKeyScope = null;
            _pendingHiddenFollowTarget = null;
        }

        if (_platform.IsPreCoverActive && !_platform.IsTaskbarWindow(hwnd) && hiddenLoc is null)
        {
            _platform.CancelPreCover(keepCapture: false);
        }

        NoteRecentForeground(hwnd, rootOwner);
        if (_displaySettling || _platform.IsOverviewVisible)
        {
            _pendingFollowFromTaskSwitcher = false;
            _pendingFollowSwitcherScope = null;
            _pendingFollowSwitchKeyActive = false;
            _pendingFollowSwitchKeyScope = null;
            _pendingHiddenFollowTarget = null;
            return;
        }

        _followCandidates.Add((hwnd, rootOwner));
        if (_followCandidates.Count > FollowCandidateLimit)
        {
            _followCandidates.RemoveRange(0, _followCandidates.Count - FollowCandidateLimit);
        }

        // 前面化の時点でまだ管理していない持ち主なしの窓か（後の整理で今のスペースへ取り込まれる前に判定しておく）
        var newUnownedWindow = hwnd > 0 && _manager.LocateWindow(hwnd) is null && _platform.GetOwnerChain(hwnd).Count == 0;
        _timers.SetOnce(TimerFollowForeground, TransitionTimings.FollowForegroundDelayMs,
            () => FollowForeground(hwnd, rootOwner, activatedAt, newUnownedWindow, inputTickAtEvent, sysTickAtEvent));
    }

    private void FollowForeground(
        long hwnd,
        long rootOwner,
        long activatedAt,
        bool newUnownedWindow = false,
        uint? inputTickAtEvent = null,
        uint? sysTickAtEvent = null)
    {
        var candidates = _followCandidates.ToList();
        _followCandidates.Clear();
        var pendingFromSwitcher = _pendingFollowFromTaskSwitcher;
        var pendingSwitcherOpenedAt = _pendingFollowSwitcherOpenedAt;
        var pendingSwitcherScope = _pendingFollowSwitcherScope;
        var pendingSwitchKey = _pendingFollowSwitchKeyActive;
        var pendingSwitchKeyScope = _pendingFollowSwitchKeyScope;
        _pendingFollowFromTaskSwitcher = false;
        _pendingFollowSwitcherScope = null;
        _pendingFollowSwitchKeyActive = false;
        _pendingFollowSwitchKeyScope = null;
        _pendingHiddenFollowTarget = null;

        if (_shuttingDown || _displaySettling || _platform.IsOverviewVisible) return;

        var curFg = _platform.GetForegroundWindow();
        var before = LocateHiddenForeground(hwnd, rootOwner);
        var effectiveHwnd = hwnd;
        var effectiveRootOwner = rootOwner;
        if (before is null)
        {
            if (curFg == hwnd)
            {
                if (newUnownedWindow) FollowBlockedPeer(hwnd, activatedAt, inputTickAtEvent, sysTickAtEvent);
                return;
            }
            // 60ms 待機中に非管理の一時窓が割り込んでタイマーを上書きしても、現在の前面が隠しスペース窓なら追従を継続する
            if (curFg <= 0) return;
            var curRoot = _platform.GetRootOwnerWindow(curFg);
            var curHidden = LocateHiddenForeground(curFg, curRoot);
            if (curHidden is null) return;
            before = curHidden;
            effectiveHwnd = curFg;
            effectiveRootOwner = curRoot;
            var curScope = (curHidden.Value.MonitorId, curHidden.Value.SpaceIndex);
            if (!pendingFromSwitcher && _taskSwitcherActive)
            {
                var withinGrace = _taskSwitcherGraceStartAt is not long gs ||
                                  _manager.ElapsedBetween(gs, _manager.CurrentTimestamp).TotalSeconds <= TaskSwitcherShellGraceSeconds;
                if (withinGrace)
                {
                    pendingFromSwitcher = true;
                    pendingSwitcherOpenedAt = _taskSwitcherOpenedAt;
                    pendingSwitcherScope = curScope;
                }
                _taskSwitcherActive = false;
                _taskSwitcherGraceStartAt = null;
            }
            if (!pendingSwitchKey && _platform.IsWindowSwitchKeyActiveOrPressed())
            {
                pendingSwitchKey = true;
                pendingSwitchKeyScope = curScope;
                activatedAt = _manager.CurrentTimestamp;
                inputTickAtEvent = _platform.GetLastInputTick();
                sysTickAtEvent = _platform.GetCurrentTickCount();
            }
        }
        else if (curFg != hwnd)
        {
            // 60ms 待機の間に UWP (CoreWindow) や所有子窓へフォーカスが移った場合も、同じ隠しスペースの窓なら追従を継続する
            var curRootOwner = curFg > 0 ? _platform.GetRootOwnerWindow(curFg) : 0;
            var curLoc = curFg > 0 ? LocateHiddenForeground(curFg, curRootOwner) : null;
            if (curLoc is null ||
                !string.Equals(curLoc.Value.MonitorId, before.Value.MonitorId, StringComparison.Ordinal) ||
                curLoc.Value.SpaceIndex != before.Value.SpaceIndex)
            {
                return;
            }
            before = curLoc;
            effectiveHwnd = curFg;
            effectiveRootOwner = curRootOwner;
        }

        var targetScope = (before.Value.MonitorId, before.Value.SpaceIndex);
        var fromTaskSwitcher = pendingFromSwitcher && pendingSwitcherScope == targetScope;
        var switchKeyActive = pendingSwitchKey && pendingSwitchKeyScope == targetScope;
        if (HiddenJustNow(before.Value.Handle, activatedAt, fromTaskSwitcher, pendingSwitcherOpenedAt, inputTickAtEvent, sysTickAtEvent, switchKeyActive)) return;

        var (beforeHandle, beforeMonId, beforeIndex) = before.Value;
        var keep = new HashSet<long> { beforeHandle };
        foreach (var (cHwnd, cRoot) in candidates)
        {
            var loc = LocateHiddenForeground(cHwnd, cRoot);
            if (loc is not null && string.Equals(loc.Value.MonitorId, beforeMonId, StringComparison.Ordinal) && loc.Value.SpaceIndex == beforeIndex)
            {
                keep.Add(loc.Value.Handle);
            }
        }

        var visibleOnScreen = Reconcile(showNotice: false, keepInPlace: keep);

        var after = LocateHiddenForeground(effectiveHwnd, effectiveRootOwner);
        if (after is null) return;
        var (handle, monId, index) = after.Value;
        if (HiddenJustNow(handle, activatedAt, fromTaskSwitcher, pendingSwitcherOpenedAt, inputTickAtEvent, sysTickAtEvent, switchKeyActive)) return;

        var mon = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monId);
        if (mon is null) return;

        _hider.ClearUserMinimized(handle);
        NoteLastUsedInActiveSpace(monId, excludeA: handle, excludeB: effectiveHwnd);
        _manager.SetSpaceFocus(monId, index, handle);
        _log?.Info($"前面化された hwnd=0x{handle:X} を追ってスペース {index + 1} へ切り替えます（{monId}, task_switcher={fromTaskSwitcher}）");

        // 追従切替へ進む時点で前面がスイッチャーでなければ、切替先スライドのフォーカス設定を阻害しないよう状態を確定解除する
        if (_taskSwitcherActive)
        {
            var fgNow = _platform.GetForegroundWindow();
            if (fgNow <= 0 || !_platform.IsTaskSwitcherWindow(fgNow))
            {
                _taskSwitcherActive = false;
                _taskSwitcherGraceStartAt = null;
            }
        }
        var contaminated = fromTaskSwitcher || keep.Any(visibleOnScreen.Contains) || effectiveHwnd != handle;
        SwitchToIndex(
            mon,
            index,
            useSlide: true,
            cacheSourceSnapshot: !contaminated,
            preferCachedSource: contaminated);

        foreach (var h in keep)
        {
            if (visibleOnScreen.Contains(h))
            {
                _manager.ConsumeRecentShowEvent(h);
            }
        }
    }

    /// <summary>
    /// 持ち主のない新しいダイアログが前面に出て、同じスレッドの窓が別スペースで操作不能（モーダル待ち）になっていれば、
    /// その窓のスペースへ切り替え、ダイアログも連れていく。誤って切り替えないよう、該当する窓がちょうど 1 つのときだけ追う。
    /// </summary>
    private void FollowBlockedPeer(long hwnd, long activatedAt, uint? inputTickAtEvent = null, uint? sysTickAtEvent = null)
    {
        var peer = LocateBlockedPeer(hwnd);
        if (peer is null) return;
        var (handle, monId, index) = peer.Value;
        if (HiddenJustNow(handle, activatedAt, inputTickAtEvent: inputTickAtEvent, sysTickAtEvent: sysTickAtEvent)) return;

        var mon = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monId);
        if (mon is null) return;

        NoteLastUsedInActiveSpace(monId, excludeA: handle, excludeB: hwnd);
        _manager.SetSpaceFocus(monId, index, handle);
        _log?.Info($"前面に出たダイアログ hwnd=0x{hwnd:X} の待ち先 hwnd=0x{handle:X} を追ってスペース {index + 1} へ切り替えます（{monId}）");
        // 今の画面にはダイアログが映っているので、切替元の画像は撮り直さない
        if (!SwitchToIndex(mon, index, useSlide: true, cacheSourceSnapshot: false, preferCachedSource: true)) return;
        // ダイアログはまだ管理外なので切替で隠れない。ここで切替先のスペースへ取り込む
        Reconcile(showNotice: false);
    }

    private (long Handle, string MonitorId, int SpaceIndex)? LocateBlockedPeer(long hwnd)
    {
        if (!_platform.IsWindowEnabled(hwnd)) return null;
        var thread = _platform.GetWindowThreadId(hwnd);
        if (thread == 0) return null;

        (long Handle, string MonitorId, int SpaceIndex)? found = null;
        foreach (var handle in _manager.TrackedHandles())
        {
            if (handle == hwnd || _platform.GetWindowThreadId(handle) != thread || _platform.IsWindowEnabled(handle)) continue;
            var loc = _manager.LocateWindow(handle);
            if (loc is null) continue;
            // 今のスペースにも待たされている窓があれば、ダイアログはこちらのものかもしれないので追わない
            if (loc.Value.SpaceIndex == _manager.GetStatus(loc.Value.MonitorId).Current - 1) return null;
            if (found is not null) return null;
            found = (handle, loc.Value.MonitorId, loc.Value.SpaceIndex);
        }
        return found;
    }

    private IEnumerable<long> ForegroundCandidates(long hwnd, long rootOwner)
    {
        var seen = new HashSet<long>();
        if (hwnd > 0 && seen.Add(hwnd)) yield return hwnd;
        // UWP (CoreWindow) など子ウィンドウ前面化時にトップレベル祖先 (ApplicationFrameWindow 等) へ解決する
        var root = hwnd > 0 ? _platform.GetRootWindow(hwnd) : 0;
        if (root > 0 && seen.Add(root)) yield return root;
        // GA_ROOTOWNER は WS_POPUP を持たない所有窓の持ち主へ届かないため、持ち主を 1 段ずつたどる
        foreach (var owner in _platform.GetOwnerChain(hwnd))
        {
            if (owner > 0 && seen.Add(owner)) yield return owner;
        }
        if (rootOwner > 0 && seen.Add(rootOwner)) yield return rootOwner;
    }

    private (long Handle, string MonitorId, int SpaceIndex)? LocateHiddenForeground(long hwnd, long rootOwner)
    {
        foreach (var candidate in ForegroundCandidates(hwnd, rootOwner))
        {
            var loc = _manager.LocateWindow(candidate);
            if (loc is null) continue;
            var status = _manager.GetStatus(loc.Value.MonitorId);
            if (loc.Value.SpaceIndex == status.Current - 1)
            {
                // 管理対象ウィンドウがすでにアクティブスペース上にある場合は所有元へフォールバックしない
                return null;
            }
            return (candidate, loc.Value.MonitorId, loc.Value.SpaceIndex);
        }
        return null;
    }

    private bool IsTrackedActiveSpaceWindow(long hwnd, long rootOwner)
    {
        foreach (var candidate in ForegroundCandidates(hwnd, rootOwner))
        {
            var loc = _manager.LocateWindow(candidate);
            if (loc is null) continue;
            var status = _manager.GetStatus(loc.Value.MonitorId);
            return loc.Value.SpaceIndex == status.Current - 1;
        }
        return false;
    }

    private bool HiddenJustNow(
        long handle,
        long activatedAt,
        bool fromTaskSwitcher = false,
        long switcherOpenedAt = 0,
        uint? inputTickAtEvent = null,
        uint? sysTickAtEvent = null,
        bool switchKeyActive = false)
    {
        if (!_manager.HasRecentHideRequest(handle)) return false;

        var hiddenAtOpt = _manager.HideRequestAt(handle);

        // v1.4.1: 隠した直後（2秒以内）でも、隠した後にタスクバーが押され 0.5 秒以内に前面化した退避窓なら追従する
        if (_lastTaskbarClickAt is long clicked &&
            hiddenAtOpt is long hiddenAt &&
            clicked > hiddenAt)
        {
            var dt = _manager.ElapsedBetween(clicked, activatedAt).TotalSeconds;
            if (dt >= 0 && dt <= TaskbarClickFollowSeconds)
            {
                var wref = FindTrackedWindow(handle);
                if (wref.HasValue && _hider.IsParked(wref.Value))
                {
                    return false;
                }
            }
        }

        // Alt+Tab / Win+Tab タスクスイッチャーが隠蔽後に開いていた場合は、保持時間によらずユーザー明示選択として即座に追従する
        if (fromTaskSwitcher &&
            hiddenAtOpt is long hAtSw &&
            switcherOpenedAt > hAtSw)
        {
            return false;
        }

        // クイック Alt+Tab / Alt+Esc（スイッチャー UI が出ない高速切替）: 通常の文字入力・マウス移動を除外するため、
        // Alt+Tab / Alt+Esc キー操作が確認でき、かつ前面化直近 180ms 以内に新たなユーザー入力がある場合のみ 2 秒待たずに追従する
        if (switchKeyActive &&
            hiddenAtOpt is long hAtInput &&
            _manager.ElapsedBetween(hAtInput, activatedAt).TotalSeconds >= UserInputQuickFollowMinSeconds &&
            _hideInputTicks.TryGetValue(handle, out var hideTick) &&
            inputTickAtEvent is uint evTick &&
            unchecked((int)(evTick - hideTick)) >= UserInputAdvanceMinMs)
        {
            if (sysTickAtEvent is not uint nowSysTick)
            {
                return false;
            }
            var inputAgeMs = unchecked((int)(nowSysTick - evTick));
            if (inputAgeMs >= -30 && inputAgeMs <= UserInputRecencyMaxMs)
            {
                return false;
            }
        }

        return true;
    }

    private bool SyncTaskSwitcherExpiry(long fg)
    {
        if (!_taskSwitcherActive)
        {
            return false;
        }
        if (fg > 0 && _platform.IsTaskSwitcherWindow(fg))
        {
            _taskSwitcherGraceStartAt = null;
            return true;
        }
        if (fg > 0 && _platform.IsOwnProcessWindow(fg))
        {
            // WINEVENT_SKIPOWNPROCESS で OnForegroundChanged が来ない自プロセス窓へ戻っていたら即時解除する
            _taskSwitcherActive = false;
            _taskSwitcherGraceStartAt = null;
            return false;
        }
        if (fg > 0 && _platform.IsForegroundStagingWindow(fg))
        {
            return true;
        }
        // WinEvent 遅延中や欠落（fg == 0 等）時は猶予を開始し、450ms 以内は譲歩しつつ有限時間で自動収束させる
        var now = _manager.CurrentTimestamp;
        _taskSwitcherGraceStartAt ??= now;
        if (_manager.ElapsedBetween(_taskSwitcherGraceStartAt.Value, now).TotalSeconds > TaskSwitcherShellGraceSeconds)
        {
            _taskSwitcherActive = false;
            _taskSwitcherGraceStartAt = null;
            return false;
        }
        return true;
    }

    private bool IsTaskSwitcherOpenNow()
    {
        var fg = _platform.GetForegroundWindow();
        if (fg > 0 && _platform.IsTaskSwitcherWindow(fg))
        {
            return true;
        }
        return SyncTaskSwitcherExpiry(fg);
    }

    private bool ShouldYieldFocusToUserSwitch()
    {
        if (_shuttingDown || _displaySettling || _platform.IsOverviewVisible)
        {
            return true;
        }
        if (IsTaskSwitcherOpenNow())
        {
            return true;
        }
        var fg = _platform.GetForegroundWindow();
        if (fg > 0 && _platform.IsOwnProcessWindow(fg))
        {
            return true;
        }
        return _pendingHiddenFollowTarget is not null;
    }

    private void NoteRecentForeground(long hwnd, long rootOwner)
    {
        foreach (var h in new[] { rootOwner, hwnd })
        {
            if (h <= 0) continue;
            _recentForegroundHwnds.Remove(h);
            _recentForegroundHwnds.Add(h);
        }
        if (_recentForegroundHwnds.Count > RecentForegroundLimit)
        {
            _recentForegroundHwnds.RemoveRange(0, _recentForegroundHwnds.Count - RecentForegroundLimit);
        }
    }

    private void NoteLastUsedInActiveSpace(string monitorId, long excludeA = 0, long excludeB = 0)
    {
        var activeHandles = _manager.ActiveWindows(monitorId).Select(w => w.Handle).ToHashSet();
        for (var i = _recentForegroundHwnds.Count - 1; i >= 0; i--)
        {
            var h = _recentForegroundHwnds[i];
            if (h == excludeA || h == excludeB) continue;
            if (activeHandles.Contains(h))
            {
                _manager.NoteFocus(monitorId, h);
                return;
            }
        }
    }

    private bool IsLeftMinimized(long handle)
    {
        var wref = FindTrackedWindow(handle);
        if (wref.HasValue && _hider.IsKeptMinimized(wref.Value)) return true;
        return _platform.IsWindowMinimized(handle) && !_manager.HasRecentShowRequest(handle);
    }

    private long? ChooseUsableFocus(string monitorId, long? preferred = null)
    {
        if (preferred is long pf && pf > 0 && !IsLeftMinimized(pf))
        {
            return pf;
        }
        var snap = _manager.GetMonitorSnapshot(monitorId);
        var activeSpace = snap.Spaces.FirstOrDefault(s => s.IsActive);
        if (activeSpace is null) return null;
        if (activeSpace.LastFocusedHandle is long lf && lf > 0 && !IsLeftMinimized(lf) &&
            activeSpace.Windows.Any(w => w.Handle == lf))
        {
            return lf;
        }
        foreach (var w in activeSpace.Windows)
        {
            if (!IsLeftMinimized(w.Handle)) return w.Handle;
        }
        return null;
    }

    public HashSet<long> Reconcile(bool showNotice = true, IEnumerable<long>? keepInPlace = null) =>
        _shuttingDown ? [] : ReconcileCore(showNotice, keepInPlace).VisibleOnScreen;

    private (HashSet<long> VisibleOnScreen, bool RestoredTopology) ReconcileCore(bool showNotice, IEnumerable<long>? keepInPlace)
    {
        var visibleOnScreen = new HashSet<long>();
        var monitors = _platform.GetAllMonitors();
        if (monitors.Count == 0) return (visibleOnScreen, false);

        try { _hider.CheckParked(); } catch { }

        var skipped = new List<WindowRef>();
        var visible = _platform.GetManageableWindows(_platform.OwnPid, skipped);

        if (skipped.Count > 0 && !_elevatedNoticeShown && !_platform.IsElevated)
        {
            _elevatedNoticeShown = true;
            _log?.Info($"管理者権限ウィンドウ {skipped.Count} 件を UIPI 保護のためスキップしました。");
        }

        var onScreenRects = new Dictionary<long, PixelRect>();
        foreach (var v in visible)
        {
            if (!v.IsMinimized && !v.IsParked)
            {
                visibleOnScreen.Add(v.Window.Handle);
                var r = _platform.GetWindowRect(v.Window.Handle);
                if (r is { Width: > 0, Height: > 0 } && r.Value.Left > -20000 && r.Value.Top > -20000)
                {
                    _savedWindowRects[(v.Window.Handle, v.MonitorId)] = r.Value;
                    onScreenRects[v.Window.Handle] = r.Value;
                }
            }
        }
        UpdateWindowPlacements(visible, onScreenRects, monitors);

        var fg = _platform.GetForegroundWindow();
        SyncTaskSwitcherExpiry(fg);
        if (fg > 0)
        {
            var fgMon = _platform.MonitorFromWindow(fg);
            if (fgMon is not null) _manager.NoteFocus(fgMon.Id, fg);
        }

        var primaryId = monitors.FirstOrDefault(m => m.IsPrimary)?.Id ?? monitors[0].Id;
        var before = _manager.SnapshotState();
        var minimizeHiding = _settings.HideMode == AppSettings.HideModeMinimize;
        var plan = _manager.Reconcile(
            monitors.Select(m => m.Id).ToList(),
            visible,
            _platform.IsSameWindowAlive,
            primaryId,
            keepInPlace,
            minimizeHiding,
            monitors.ToDictionary(m => m.Id, m => m.StableKey, StringComparer.Ordinal));

        if (plan.Hide.Count > 0 || plan.Show.Count > 0 || plan.EffectiveRelocate.Count > 0)
        {
            ApplyPlan(plan, before, monitors, deferPostJournal: false);
        }

        var notice = _manager.PopTopologyNotice();
        var restoredTopology = false;
        var key = TopologyKeyOf(monitors);
        if (key is not null && !_displaySettling)
        {
            // 構成が変わったときに加え、同じ構成へ戻った表示変更（抜き差しの瞬断など）でも、
            // Windows が寄せた窓を安定待ちの間守った記憶へ戻す
            var sameSetup = string.Equals(key, _currentTopologyKey, StringComparison.Ordinal);
            if (!sameSetup || _displayChangedSinceRestore)
            {
                var mode = _currentTopologyKey is null ? TopologyApplyMode.Startup : TopologyApplyMode.DisplayChange;
                _currentTopologyKey = key;
                _displayChangedSinceRestore = false;
                restoredTopology = TryRestoreTopology(key, monitors, mode, plan.EffectiveRelocate.Select(r => r.Window).ToHashSet(), sameSetup);
                RememberTopology(key, monitors, writeNow: true);
            }
            else
            {
                RememberTopology(key, monitors, writeNow: false);
            }
        }

        if (restoredTopology && showNotice)
        {
            var target = ResolveTargetMonitor();
            var mon = monitors.FirstOrDefault(m => m.Id == target?.Id) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
            _platform.ShowOverlay(mon, _manager.GetStatus(mon.Id), "モニター構成に合わせてスペースを復元しました");
        }
        else if (showNotice && notice is { } n && !string.IsNullOrEmpty(n.Message))
        {
            var mon = monitors.FirstOrDefault(m => m.Id == n.MonitorId) ?? monitors[0];
            _platform.ShowOverlay(mon, _manager.GetStatus(mon.Id), n.Message);
        }

        var tracked = _manager.TrackedHandles();
        foreach (var stale in _savedWindowRects.Keys.Where(k => !tracked.Contains(k.Hwnd)).ToList())
        {
            _savedWindowRects.Remove(stale);
        }
        foreach (var stale in _windowPlacements.Keys.Where(h => !tracked.Contains(h)).ToList())
        {
            _windowPlacements.Remove(stale);
        }
        foreach (var stale in _hideInputTicks.Keys.Where(h => !tracked.Contains(h)).ToList())
        {
            _hideInputTicks.Remove(stale);
        }
        _platform.PruneSpaceSnapshots(_manager.AllSpaceIds(), tracked);
        SyncPreCoverArmed();
        return (visibleOnScreen, restoredTopology);
    }

    // --- スペース操作 ---

    private MonitorInfo? ResolveTargetMonitor()
    {
        var activeFirst = string.Equals(_settings.TargetMonitorMode, AppSettings.MonitorModeActiveWindow, StringComparison.OrdinalIgnoreCase);
        if (activeFirst)
        {
            var fg = _platform.GetForegroundWindow();
            if (fg > 0)
            {
                var m = _platform.MonitorFromWindow(fg);
                if (m is not null) return m;
            }
            return _platform.MonitorFromCursor() ?? _platform.GetAllMonitors().FirstOrDefault();
        }

        var cursorMon = _platform.MonitorFromCursor();
        if (cursorMon is not null) return cursorMon;

        var fgFallback = _platform.GetForegroundWindow();
        if (fgFallback > 0)
        {
            var m = _platform.MonitorFromWindow(fgFallback);
            if (m is not null) return m;
        }
        return _platform.GetAllMonitors().FirstOrDefault();
    }

    public void SwitchSpaceOnTargetMonitor(int delta)
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        var mon = ResolveTargetMonitor();
        if (mon is null) return;
        SwitchSpace(mon, delta, useSlide: !_platform.IsOverviewVisible);
    }

    public void SwitchSpace(MonitorInfo monitor, int delta, bool useSlide = true)
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        Reconcile(showNotice: false);
        var statusBefore = _manager.GetStatus(monitor.Id);
        var targetIdx = statusBefore.Current - 1 + delta;
        if (targetIdx < 0 || targetIdx >= statusBefore.Total)
        {
            _platform.ClearWindowSwitchKeyLatch();
            _platform.ShowOverlay(monitor, statusBefore);
            return;
        }
        SwitchToIndex(monitor, targetIdx, useSlide);
    }

    private bool SwitchToIndex(
        MonitorInfo monitor,
        int targetIndex,
        bool useSlide,
        bool cacheSourceSnapshot = true,
        bool preferCachedSource = false,
        bool transitionAlreadyBegun = false,
        bool refreshOverview = true,
        int swipeSlot = 0)
    {
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        var srcSpaceId = _manager.ActiveSpaceId(monitor.Id);
        var srcHandles = _manager.ActiveWindows(monitor.Id).Select(w => w.Handle).ToList();
        var statusBefore = _manager.GetStatus(monitor.Id);
        var direction = targetIndex > (statusBefore.Current - 1) ? 1 : -1;

        var fg = _platform.GetForegroundWindow();
        SyncTaskSwitcherExpiry(fg);
        if (fg > 0) _manager.NoteFocus(monitor.Id, fg);

        var before = _manager.SnapshotState();
        var plan = _manager.SwitchTo(monitor.Id, targetIndex);
        if (plan is null) return false;
        var landing = useSlide ? new ShowLanding() : null;

        if (useSlide && !transitionAlreadyBegun && swipeSlot == 0)
        {
            _platform.BeginSpaceTransition(
                monitor,
                direction,
                srcSpaceId,
                srcHandles,
                cacheSourceSnapshot,
                preferCachedSource);
        }

        if (!ApplyPlan(plan, before, _platform.GetAllMonitors(), deferPostJournal: useSlide, landing))
        {
            if (useSlide && swipeSlot == 0) _platform.CancelSpaceTransition();
            return false;
        }

        var statusAfter = _manager.GetStatus(monitor.Id);
        var focusTarget = ChooseUsableFocus(monitor.Id, plan.Focus);

        if (useSlide)
        {
            var targetSpaceId = _manager.ActiveSpaceId(monitor.Id);
            var targetHandles = _manager.ActiveWindows(monitor.Id).Select(w => w.Handle).ToList();

            _platform.ShowOverlay(monitor, statusAfter);

            if (focusTarget is long fh && fh > 0)
            {
                _timers.SetOnce(TimerPreFocus, PreFocusDelayMs, () =>
                {
                    if (!ShouldYieldFocusToUserSwitch())
                    {
                        _platform.TryActivateWindow(fh, restoreMinimized: false, behindOverlay: true);
                    }
                });
            }

            void OnFinished()
            {
                _platform.ShowOverlay(monitor, statusAfter);
                if (focusTarget is long f && f > 0 && !ShouldYieldFocusToUserSwitch())
                {
                    _platform.TryActivateWindow(f, restoreMinimized: false, behindOverlay: false);
                }
            }
            var slideLanding = new SlideLanding(
                landing!.Handles,
                landing.RestoresMinimized,
                notLanded => _log?.Warn($"切替先ウィンドウの着地を待ちきれませんでした (未着地={notLanded.Count}/{landing.Handles.Count})"));
            if (swipeSlot != 0)
            {
                _platform.LandSwipe(swipeSlot, slideLanding, OnFinished);
            }
            else
            {
                _platform.AnimateSpaceTransition(
                    targetSpaceId,
                    targetHandles,
                    onPanStarted: () => _platform.ShowOverlay(monitor, statusAfter),
                    onFinished: OnFinished,
                    landing: slideLanding);
            }
        }
        else
        {
            if (_platform.IsOverviewVisible)
            {
                if (refreshOverview)
                {
                    RefreshOverviewIfVisible(monitor.Id);
                    ScheduleOverviewSyncTimers();
                }
            }
            else
            {
                if (focusTarget is long fh && fh > 0)
                {
                    _platform.TryActivateWindow(fh, restoreMinimized: false, behindOverlay: false);
                    ScheduleDelayedFocus(fh);
                }
                _platform.ShowOverlay(monitor, statusAfter);
            }
        }
        return true;
    }

    public void AddSpaceOnTargetMonitor(string? monitorId = null)
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        Reconcile(showNotice: false);
        var monitors = _platform.GetAllMonitors();
        var mon = monitorId is not null
            ? monitors.FirstOrDefault(m => m.Id == monitorId)
            : ResolveTargetMonitor();
        if (mon is null) return;

        var useSlide = !_platform.IsOverviewVisible;
        var srcSpaceId = _manager.ActiveSpaceId(mon.Id);
        var srcHandles = _manager.ActiveWindows(mon.Id).Select(w => w.Handle).ToList();

        var before = _manager.SnapshotState();
        var plan = _manager.AddSpace(mon.Id);
        if (plan is null) return;

        if (useSlide)
        {
            _platform.BeginSpaceTransition(mon, +1, srcSpaceId, srcHandles);
        }

        if (!ApplyPlan(plan, before, monitors, deferPostJournal: useSlide))
        {
            if (useSlide) _platform.CancelSpaceTransition();
            return;
        }

        var after = _manager.GetStatus(mon.Id);
        var msg = $"スペース {after.Current} を追加";
        if (useSlide)
        {
            _platform.ShowOverlay(mon, after, msg);
            _platform.AnimateSpaceTransition(
                _manager.ActiveSpaceId(mon.Id),
                [],
                onPanStarted: () => _platform.ShowOverlay(mon, after, msg),
                onFinished: () => _platform.ShowOverlay(mon, after, msg));
        }
        else
        {
            RefreshOverviewIfVisible(mon.Id);
            ScheduleOverviewSyncTimers();
        }
    }

    public void RemoveSpaceOnTargetMonitor(string? monitorId = null, int? spaceId = null)
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        if (!_platform.IsOverviewVisible)
        {
            _platform.CancelSpaceTransition();
        }
        Reconcile(showNotice: false);
        var monitors = _platform.GetAllMonitors();
        var mon = monitorId is not null
            ? monitors.FirstOrDefault(m => m.Id == monitorId)
            : ResolveTargetMonitor();
        if (mon is null) return;

        var st = _manager.GetStatus(mon.Id);
        if (st.Total <= 1)
        {
            _platform.ShowOverlay(mon, st, "最後のスペースは削除できません");
            return;
        }

        var before = _manager.SnapshotState();
        WindowPlan? plan;
        if (spaceId.HasValue)
        {
            var snap = _manager.GetMonitorSnapshot(mon.Id);
            var target = snap.Spaces.FirstOrDefault(s => s.SpaceId == spaceId.Value);
            if (target is null) return;
            plan = _manager.RemoveSpaceAt(mon.Id, target.Index);
        }
        else
        {
            plan = _manager.RemoveSpace(mon.Id);
        }

        if (plan is null) return;
        if (!ApplyPlan(plan, before, monitors, deferPostJournal: false)) return;

        _platform.PruneSpaceSnapshots(_manager.AllSpaceIds(), _manager.TrackedHandles());
        if (!_platform.IsOverviewVisible)
        {
            var focusTarget = ChooseUsableFocus(mon.Id, plan.Focus);
            if (focusTarget is long fh && fh > 0)
            {
                _platform.TryActivateWindow(fh, restoreMinimized: false, behindOverlay: false);
                ScheduleDelayedFocus(fh);
            }
            var after = _manager.GetStatus(mon.Id);
            _platform.ShowOverlay(mon, after, $"削除しました（スペース {after.Current} / {after.Total}）");
        }
        else
        {
            RefreshOverviewIfVisible(mon.Id);
            ScheduleOverviewSyncTimers();
        }
    }

    public void MoveForegroundWindow(int delta) => MoveWindow(null, delta);

    /// <param name="hwnd">移すウィンドウ。null なら前面のウィンドウ。</param>
    private void MoveWindow(long? hwnd, int delta)
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        if (!_platform.IsOverviewVisible)
        {
            _platform.CancelSpaceTransition();
        }
        Reconcile(showNotice: false);
        var fg = hwnd ?? _platform.GetForegroundWindow();
        if (fg <= 0) return;

        var monId = _manager.MonitorOfWindow(fg);
        if (monId is null) return;

        var monitors = _platform.GetAllMonitors();
        var mon = monitors.FirstOrDefault(m => m.Id == monId);
        if (mon is null) return;

        var before = _manager.SnapshotState();
        var move = _manager.MoveWindow(monId, fg, delta);
        if (move is null)
        {
            _platform.ShowOverlay(mon, _manager.GetStatus(monId), "移動できません");
            return;
        }

        _platform.CaptureWindowPreview(fg);
        if (!ApplyPlan(move.Plan, before, monitors, deferPostJournal: false)) return;

        var focusTarget = ChooseUsableFocus(monId, move.Plan.Focus);
        if (focusTarget is long fh && fh > 0)
        {
            _platform.TryActivateWindow(fh, restoreMinimized: false, behindOverlay: false);
            ScheduleDelayedFocus(fh);
        }
        _platform.ShowOverlay(mon, _manager.GetStatus(monId), $"ウィンドウをスペース {move.TargetSpaceIndex + 1} へ移動");
    }

    public void RestoreEverything()
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        _timers.Cancel(TimerMcThumbRefresh);
        _timers.Cancel(TimerMcRefocus);
        _platform.CancelPreCover(keepCapture: false);
        _platform.CancelSpaceTransition();
        if (_platform.IsOverviewVisible)
        {
            _platform.CloseOverview(animate: false);
        }
        EndTutorial();

        var plan = _manager.RestoreAll();
        var toRestore = plan.Show.Concat(_pendingShow).Distinct().ToList();
        _pendingShow.Clear();
        var failedAlive = RestoreWindowsAndUpdateJournal(toRestore);
        foreach (var w in failedAlive)
        {
            _pendingShow.Add(w);
        }
        ForgetRememberedLayouts();
        SyncPreCoverArmed();

        var mon = ResolveTargetMonitor();
        if (mon is not null)
        {
            _platform.ShowOverlay(mon, _manager.GetStatus(mon.Id), "すべてのウィンドウを戻しました");
        }
    }

    // --- スペース一覧（Spaces Overview）連携 ---

    public void ToggleOverview()
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        if (_platform.IsOverviewVisible)
        {
            CloseOverview(animate: true);
            return;
        }
        OpenOverview();
    }

    public void OpenOverview()
    {
        if (_shuttingDown) return;
        CancelPendingFollow();
        _timers.Cancel(TimerPreFocus);
        _timers.Cancel(TimerDelayedFocus);
        _timers.Cancel(TimerMcThumbRefresh);
        _timers.Cancel(TimerMcRefocus);
        _platform.CancelPreCover(keepCapture: false);
        _platform.CancelSpaceTransition();
        _overviewWarningMessage = null;
        Reconcile(showNotice: false);
        var states = BuildOverviewStates();
        if (states.Count == 0) return;
        var activeMon = ResolveTargetMonitor()?.Id ?? states[0].Monitor.Id;
        _platform.OpenOverview(states, activeMon);
        SyncPreCoverArmed();
        QueueTutorialAdvance();
    }

    public void OnOverviewHidden()
    {
        if (_shuttingDown) return;
        SyncPreCoverArmed();
        QueueTutorialAdvance();
    }

    public void CloseOverview(
        bool animate = true, long focusHwnd = 0, bool explicitWindowClick = false, string? focusMonitorId = null, int expandSpaceId = 0)
    {
        CancelPendingFollow();
        _timers.Cancel(TimerMcThumbRefresh);
        _timers.Cancel(TimerMcRefocus);
        if (!_platform.IsOverviewVisible) return;

        var targetHwnd = focusHwnd;
        if (targetHwnd <= 0)
        {
            var monId = focusMonitorId ?? ResolveTargetMonitor()?.Id;
            if (monId is not null)
            {
                targetHwnd = ChooseUsableFocus(monId) ?? 0;
            }
        }

        void Activate()
        {
            if (targetHwnd > 0)
            {
                _platform.TryActivateWindow(targetHwnd, restoreMinimized: explicitWindowClick);
            }
        }

        if (animate && expandSpaceId > 0 && focusMonitorId is not null)
        {
            _platform.CloseOverviewIntoSpace(BuildOverviewStates(), focusMonitorId, expandSpaceId, targetHwnd, Activate);
        }
        else
        {
            _platform.CloseOverview(animate, targetHwnd, onBeforeHide: Activate);
        }
        _overviewWarningMessage = null;
        SyncPreCoverArmed();
    }

    public void OnOverviewSelectSpace(string monitorId, int spaceId)
    {
        CancelPendingFollow();
        var mon = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monitorId);
        if (mon is null) return;
        var snap = _manager.GetMonitorSnapshot(monitorId);
        var target = snap.Spaces.FirstOrDefault(s => s.SpaceId == spaceId);
        if (target is null) return;
        if (target.Index == snap.ActiveIndex) return;
        SwitchToIndex(mon, target.Index, useSlide: false);
    }

    /// <summary>
    /// v1.3+ スペースカードクリック: そのスペースへ切り替え、一覧状態を更新してから閉じて最終使用ウィンドウを前面化する。
    /// </summary>
    public void OnOverviewOpenSpace(string monitorId, int spaceId)
    {
        CancelPendingFollow();
        var mon = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monitorId);
        if (mon is null) return;
        var snap = _manager.GetMonitorSnapshot(monitorId);
        var target = snap.Spaces.FirstOrDefault(s => s.SpaceId == spaceId);
        if (target is null) return;

        if (target.Index == snap.ActiveIndex)
        {
            CloseOverview(animate: true, focusMonitorId: monitorId);
            return;
        }

        // 一覧の中では切り替えて見せず、クリックしたカードからそのスペースへ広げて閉じる
        if (!SwitchToIndex(mon, target.Index, useSlide: false, refreshOverview: false))
        {
            return;
        }
        CloseOverview(animate: true, focusMonitorId: monitorId, expandSpaceId: spaceId);
    }

    public void OnOverviewReorderSpace(string monitorId, int spaceId, int targetIndex)
    {
        var snap = _manager.GetMonitorSnapshot(monitorId);
        var from = snap.Spaces.FirstOrDefault(s => s.SpaceId == spaceId);
        if (from is null) return;
        if (_manager.ReorderSpace(monitorId, from.Index, targetIndex))
        {
            _overviewWarningMessage = null;
            RefreshOverviewIfVisible(monitorId);
        }
    }

    public void OnOverviewMoveSpaceToMonitor(string sourceMonitorId, int fromIndex, string targetMonitorId, int? toIndex)
    {
        CancelPendingFollow();
        var monitors = _platform.GetAllMonitors();
        var srcMon = monitors.FirstOrDefault(m => m.Id == sourceMonitorId);
        var dstMon = monitors.FirstOrDefault(m => m.Id == targetMonitorId);
        if (srcMon is null || dstMon is null) return;

        var srcSnap = _manager.GetMonitorSnapshot(sourceMonitorId);
        if (fromIndex < 0 || fromIndex >= srcSnap.Spaces.Count) return;

        var movedSpace = srcSnap.Spaces[fromIndex];
        var isEmptyLastSpace = !string.Equals(sourceMonitorId, targetMonitorId, StringComparison.Ordinal)
                               && srcSnap.Spaces.Count == 1
                               && movedSpace.Windows.Count == 0;

        var before = _manager.SnapshotState();
        var plan = _manager.MoveSpaceToMonitor(sourceMonitorId, fromIndex, targetMonitorId, toIndex);
        if (plan is null)
        {
            if (isEmptyLastSpace)
            {
                _overviewWarningMessage = "空のスペースは移動できません";
                RefreshOverviewIfVisible(sourceMonitorId);
            }
            return;
        }

        _overviewWarningMessage = null;
        if (plan.Hide.Count > 0 || plan.Show.Count > 0 || plan.EffectiveRelocate.Count > 0)
        {
            if (!ApplyPlan(plan, before, monitors, deferPostJournal: false)) return;
        }

        if (!string.Equals(sourceMonitorId, targetMonitorId, StringComparison.Ordinal))
        {
            _platform.InvalidateSpaceSnapshot(movedSpace.SpaceId);
        }

        RefreshOverviewIfVisible(targetMonitorId);
        ScheduleOverviewSyncTimers();
    }

    public void OnOverviewFocusWindow(long hwnd)
    {
        var wref = FindTrackedWindow(hwnd);
        if (wref is null || !_platform.IsSameWindowAlive(wref.Value)) return;
        var monId = _manager.MonitorOfWindow(hwnd);
        if (monId is not null) _manager.NoteFocus(monId, hwnd);
        CloseOverview(animate: true, focusHwnd: hwnd, explicitWindowClick: true, focusMonitorId: monId);
    }

    public bool OnOverviewMoveWindowToSpace(long hwnd, string targetMonitorId, int targetSpaceId)
    {
        CancelPendingFollow();
        var wref = FindTrackedWindow(hwnd);
        if (wref is null) return false;

        var snap = _manager.GetMonitorSnapshot(targetMonitorId);
        var targetSpace = snap.Spaces.FirstOrDefault(s => s.SpaceId == targetSpaceId);
        if (targetSpace is null) return false;

        _platform.EnsureWindowPreview(hwnd);

        var monitors = _platform.GetAllMonitors();
        var before = _manager.SnapshotState();
        var move = _manager.MoveWindowToMonitorSpace(wref.Value, targetMonitorId, targetSpace.Index);
        if (move is null) return false;

        if (!ApplyPlan(move.Plan, before, monitors, deferPostJournal: false)) return false;
        _overviewWarningMessage = null;
        RefreshOverviewIfVisible(targetMonitorId);
        ScheduleOverviewSyncTimers();
        return true;
    }

    public bool OnOverviewMoveWindowToNewSpace(long hwnd, string targetMonitorId, int? atIndex = null)
    {
        CancelPendingFollow();
        var wref = FindTrackedWindow(hwnd);
        if (wref is null) return false;

        _platform.EnsureWindowPreview(hwnd);

        var monitors = _platform.GetAllMonitors();
        var before = _manager.SnapshotState();
        var move = _manager.AddSpaceWithWindowOnMonitor(wref.Value, targetMonitorId, atIndex);
        if (move is null) return false;

        if (!ApplyPlan(move.Plan, before, monitors, deferPostJournal: false)) return false;
        _overviewWarningMessage = null;
        RefreshOverviewIfVisible(targetMonitorId);
        ScheduleOverviewSyncTimers();
        return true;
    }

    public void OnOverviewMoveWindowToAdjacentMonitor(long hwnd, int direction)
    {
        CancelPendingFollow();
        var wref = FindTrackedWindow(hwnd);
        if (wref is null) return;
        var srcMonId = _manager.MonitorOfWindow(hwnd);
        if (srcMonId is null) return;

        var ordered = _platform.GetAllMonitors().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();
        var idx = ordered.FindIndex(m => m.Id == srcMonId);
        var dstIdx = idx + direction;
        if (idx < 0 || dstIdx < 0 || dstIdx >= ordered.Count) return;

        var dstMon = ordered[dstIdx];
        var dstSnap = _manager.GetMonitorSnapshot(dstMon.Id);
        var before = _manager.SnapshotState();
        var move = _manager.MoveWindowToMonitorSpace(wref.Value, dstMon.Id, dstSnap.ActiveIndex);
        if (move is null) return;

        if (!ApplyPlan(move.Plan, before, ordered, deferPostJournal: false)) return;
        RefreshOverviewIfVisible(dstMon.Id);
        ScheduleOverviewSyncTimers();
    }

    public void OnOverviewNavigateSpace(string monitorId, int delta)
    {
        CancelPendingFollow();
        var mon = _platform.GetAllMonitors().FirstOrDefault(m => m.Id == monitorId);
        if (mon is null) return;
        SwitchSpace(mon, delta, useSlide: false);
    }

    private void ScheduleOverviewSyncTimers()
    {
        if (!_platform.IsOverviewVisible) return;
        // 吸い込み・出現アニメの途中で UI スレッドを止めないよう、どちらも終わってから実行する
        _timers.SetOnce(TimerMcRefocus, McRefocusDelayMs, () => _platform.RunAfterOverviewAnimations(() =>
        {
            if (!_shuttingDown && _platform.IsOverviewVisible) _platform.RestoreOverviewFocus();
        }));
        _timers.SetOnce(TimerMcThumbRefresh, McThumbRefreshDelayMs, () => _platform.RunAfterOverviewAnimations(() =>
        {
            if (!_shuttingDown && _platform.IsOverviewVisible && !_platform.IsOverviewInteracting)
            {
                RefreshOverviewIfVisible();
            }
        }));
    }

    private void RefreshOverviewIfVisible(string? activeMonitorId = null)
    {
        if (!_platform.IsOverviewVisible) return;
        var states = BuildOverviewStates();
        if (states.Count == 0)
        {
            _platform.CloseOverview(animate: false);
            return;
        }
        _platform.UpdateOverview(states, activeMonitorId);
    }

    private PixelRect? ResolveOverviewWindowRect(long hwnd, MonitorInfo monitor, IReadOnlyList<MonitorInfo> monitors)
    {
        var rect = _platform.GetWindowRect(hwnd);
        if (rect is { Width: > 0, Height: > 0 } r && r.Left > -20000 && r.Top > -20000)
        {
            return ToDestinationIfMoving(hwnd, r, monitor, monitors);
        }
        if (_savedWindowRects.TryGetValue((hwnd, monitor.Id), out var saved) && saved.Width > 0 && saved.Height > 0)
        {
            return saved;
        }
        return _platform.GetWindowNormalRect(hwnd);
    }

    /// <summary>
    /// 別モニターへの移動は非同期で、着地するまでは移動元の矩形が返る。その間は MoveWindowToMonitor と同じ計算で行き先を求める。
    /// </summary>
    private PixelRect ToDestinationIfMoving(long hwnd, PixelRect rect, MonitorInfo monitor, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!monitors.Any(m => m.Id != monitor.Id && ContainsCenter(m.Bounds, rect))) return rect;
        if (_platform.IsWindowZoomed(hwnd)) return monitor.WorkArea;
        PixelRect? saved = _savedWindowRects.TryGetValue((hwnd, monitor.Id), out var s) ? s : null;
        var (x, y, w, h) = Win32WindowControl.FitRectToWorkArea(rect, monitor.WorkArea, saved);
        return new PixelRect(x, y, x + w, y + h);
    }

    private static bool ContainsCenter(PixelRect bounds, PixelRect rect)
    {
        var (x, y) = ((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        return x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom;
    }

    private List<OverviewState> BuildOverviewStates()
    {
        var ordered = _platform.GetAllMonitors().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();
        var result = new List<OverviewState>(ordered.Count);

        for (var i = 0; i < ordered.Count; i++)
        {
            var mon = ordered[i];
            var snap = _manager.GetMonitorSnapshot(mon.Id);
            var spaces = snap.Spaces
                .Select(s =>
                {
                    var nonMinimized = s.Windows.Where(w => !IsLeftMinimized(w.Handle)).ToList();
                    var sourceWins = nonMinimized.Count > 0 ? nonMinimized : s.Windows.ToList();
                    var front = s.LastFocusedHandle is long lf && sourceWins.Any(w => w.Handle == lf)
                        ? lf
                        : (sourceWins.Count > 0 ? sourceWins[0].Handle : 0L);
                    var rawWinRects = new List<(long Hwnd, PixelRect Rect)>();
                    foreach (var w in sourceWins)
                    {
                        var r = ResolveOverviewWindowRect(w.Handle, mon, ordered);
                        if (r.HasValue) rawWinRects.Add((w.Handle, r.Value));
                    }
                    var winRects = OverviewPreviewPlanner.OrderSpaceWindowRects(rawWinRects, front, mon.WorkArea);
                    return new SpaceCardInfo(
                        s.SpaceId,
                        s.Index,
                        s.Windows.Count,
                        s.IsActive,
                        front,
                        s.Windows.Select(w => w.Handle).ToList(),
                        winRects);
                })
                .ToList();

            var activeSpace = snap.Spaces.FirstOrDefault(s => s.IsActive);
            var activeFocus = activeSpace?.LastFocusedHandle;
            var activeWindows = _manager.ActiveWindows(mon.Id);
            var cards = new List<WindowCardInfo>(activeWindows.Count);
            foreach (var w in activeWindows)
            {
                if (!_platform.IsSameWindowAlive(w)) continue;
                var isMinimized = _platform.IsWindowMinimized(w.Handle);
                var rect = isMinimized && _platform.GetWindowNormalRect(w.Handle) is { } normal
                    ? ToDestinationIfMoving(w.Handle, normal, mon, ordered)
                    : ResolveOverviewWindowRect(w.Handle, mon, ordered);
                var isZoomed = !isMinimized && _platform.IsWindowZoomed(w.Handle);
                var isFullWorkArea = !isMinimized && rect is { } r &&
                                     r.Width >= mon.WorkArea.Width - 8 &&
                                     r.Height >= mon.WorkArea.Height - 8;
                var isMaximized = isZoomed || isFullWorkArea;
                var cardW = isMaximized ? Math.Max(mon.WorkArea.Width, rect?.Width ?? mon.WorkArea.Width) : (rect?.Width ?? 0);
                var cardH = isMaximized ? Math.Max(mon.WorkArea.Height, rect?.Height ?? mon.WorkArea.Height) : (rect?.Height ?? 0);
                var title = _platform.GetWindowTitle(w.Handle);
                var proc = _platform.GetProcessDisplayName(w.ProcessId);
                cards.Add(new WindowCardInfo(
                    w.Handle,
                    title,
                    proc,
                    cardW,
                    cardH,
                    rect,
                    IsFocused: activeFocus.HasValue && activeFocus.Value == w.Handle,
                    IsMinimized: isMinimized,
                    IsMaximized: isMaximized));
            }

            result.Add(new OverviewState(
                mon,
                spaces,
                cards,
                CanAddSpace: true,
                CanRemoveActiveSpace: snap.Spaces.Count > 1,
                HasLeftMonitor: i > 0,
                HasRightMonitor: i < ordered.Count - 1,
                MonitorNumber: i + 1,
                TotalMonitors: ordered.Count,
                WarningMessage: _overviewWarningMessage));
        }
        return result;
    }

    // --- テーマ・設定ウィンドウ・自動起動・隠し方・ピン留め ---

    public void OpenSettings()
    {
        var startup = _isStartupEnabledQuery?.Invoke() ?? false;
        _platform.OpenSettingsWindow(_settings, startup);
    }

    public void ChangeTheme(string themeId)
    {
        var normalized = AppSettings.NormalizeTheme(themeId);
        var recent = AppSettings.PushRecentTheme(_settings.EffectiveRecentThemes, normalized);
        _settings = _settings with { Theme = normalized, RecentThemes = recent };

        // v1.3.1: ホスト反映より先にテーマ別 .ico と .lnk アイコンを更新する
        try { _applyThemeIconsHandler?.Invoke(normalized); }
        catch (Exception ex) { _log?.Warn($"テーマアイコンの更新に失敗しました: {ex.Message}"); }

        _platform.SetTheme(normalized);
        var saved = SettingsStore.SaveTheme(_settingsPath, normalized, recent);
        var themeSpec = ThemeCatalog.Get(normalized);
        _platform.UpdateSettingsWindow(
            _settings,
            _isStartupEnabledQuery?.Invoke() ?? false,
            statusMessage: saved ? $"テーマを「{themeSpec.DisplayName}」へ変更しました" : "設定の保存に失敗しました",
            statusIsError: !saved);

        var mon = ResolveTargetMonitor();
        if (mon is not null && !_platform.IsOverviewVisible)
        {
            _platform.ShowOverlay(mon, _manager.GetStatus(mon.Id), $"テーマ: {themeSpec.DisplayName}");
        }
    }

    public void SetRestoreLayoutOnRestart(bool enabled)
    {
        _settings = _settings with { RestoreLayoutOnRestart = enabled };
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        if (!enabled)
        {
            CancelLayoutWrite();
            _sessionLayout?.Clear();
        }
        else
        {
            _layoutDirty = true;
            WriteRememberedLayouts();
        }
        _platform.UpdateSettingsWindow(
            _settings,
            _isStartupEnabledQuery?.Invoke() ?? false,
            statusMessage: saved ? (enabled ? "再起動時の自動復元をオンにしました" : "再起動時の自動復元をオフにしました") : "設定の保存に失敗しました",
            statusIsError: !saved);
    }

    public void SetTargetMonitorMode(string mode)
    {
        var norm = AppSettings.NormalizeTargetMonitorMode(mode);
        _settings = _settings with { TargetMonitorMode = norm };
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        _platform.UpdateSettingsWindow(
            _settings,
            _isStartupEnabledQuery?.Invoke() ?? false,
            statusMessage: saved ? "切り替えの対象モニターを変更しました" : "設定の保存に失敗しました",
            statusIsError: !saved);
    }

    public void SetHideMode(string mode)
    {
        if (_suspendedForUpdate)
        {
            ShowUpdateStatus(UpdatingBusyMessage, isError: true);
            return;
        }
        var normalized = AppSettings.NormalizeHideMode(mode);
        if (string.Equals(_settings.HideMode, normalized, StringComparison.Ordinal))
        {
            return;
        }

        CancelPendingFollow();
        Reconcile(showNotice: false);

        _settings = _settings with { HideMode = normalized };
        _hider.SetHideMode(normalized);

        var hidden = _manager.HiddenWindows();
        var aliveHidden = hidden.Where(_platform.IsSameWindowAlive).ToList();
        var failed = 0;
        if (aliveHidden.Count > 0)
        {
            _manager.NoteHidden(aliveHidden);
            var hideInputTick = _platform.GetLastInputTick();
            _platform.ClearWindowSwitchKeyLatch();
            foreach (var w in aliveHidden)
            {
                if (hideInputTick.HasValue) _hideInputTicks[w.Handle] = hideInputTick.Value;
                else _hideInputTicks.Remove(w.Handle);
                if (!_hider.Hide(w)) failed++;
            }
        }

        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        SyncPreCoverArmed();

        var modeLabel = normalized == AppSettings.HideModeMinimize ? "タスクバーに残す" : "タスクバーからも隠す";
        string status;
        var isErr = false;
        if (!saved)
        {
            status = "隠し方は変更しましたが、設定ファイルの保存に失敗しました";
            isErr = true;
        }
        else if (failed > 0)
        {
            status = $"「{modeLabel}」へ変更しましたが、{failed} 個のウィンドウの隠し直しに失敗しました";
            isErr = true;
        }
        else
        {
            status = $"他スペースのウィンドウの隠し方を「{modeLabel}」へ変更しました";
        }
        _log?.Info(status);
        _platform.UpdateSettingsWindow(_settings, _isStartupEnabledQuery?.Invoke() ?? false, status, isErr);
    }

    public (bool Ok, string? Error) UpdateHotkey(HotkeyAction action, Hotkey newHotkey)
    {
        if (_suspendedForUpdate) return (false, UpdatingBusyMessage);
        foreach (var (otherAction, otherHk) in _settings.Hotkeys)
        {
            if (otherAction != action && otherHk.Modifiers == newHotkey.Modifiers && otherHk.VirtualKey == newHotkey.VirtualKey)
            {
                return (false, $"{newHotkey.DisplayText} はすでに別の操作に割り当てられています");
            }
        }

        if (!HotkeyIds.TryGetValue(action, out var id))
        {
            return (false, "不明なショートカット項目です");
        }

        _settings.Hotkeys.TryGetValue(action, out var prevHotkey);
        _platform.UnregisterHotkey(id);
        var err = RegisterHotkey(action, newHotkey);
        if (err != 0)
        {
            if (prevHotkey is not null) RegisterHotkey(action, prevHotkey);
            ShowTutorialCard();
            return (false, $"{newHotkey.DisplayText} は他のアプリと競合しているため登録できません (err={err})");
        }

        var nextMap = new Dictionary<HotkeyAction, Hotkey>(_settings.Hotkeys)
        {
            [action] = newHotkey,
        };
        _settings = _settings with { Hotkeys = nextMap };
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        UpdateTrayHotkeyLabels();
        ShowTutorialCard();
        _platform.UpdateSettingsWindow(
            _settings,
            _isStartupEnabledQuery?.Invoke() ?? false,
            saved ? $"ショートカットを {newHotkey.DisplayText} へ変更しました" : "ショートカットは変更しましたが、設定ファイルの保存に失敗しました",
            statusIsError: !saved);
        return (true, null);
    }

    public void ResetHotkeysToDefault()
    {
        if (_suspendedForUpdate)
        {
            ShowUpdateStatus(UpdatingBusyMessage, isError: true);
            return;
        }
        var defaults = AppSettings.Defaults().Hotkeys;
        var failedCount = 0;
        foreach (var (action, id) in HotkeyIds)
        {
            _platform.UnregisterHotkey(id);
            if (defaults.TryGetValue(action, out var hk))
            {
                if (RegisterHotkey(action, hk) != 0) failedCount++;
            }
        }
        _settings = _settings with { Hotkeys = defaults };
        var saved = SettingsStore.SaveAll(_settingsPath, _settings);
        UpdateTrayHotkeyLabels();
        ShowTutorialCard();
        string status;
        var isErr = false;
        if (!saved)
        {
            status = "ショートカットを初期化しましたが、設定ファイルの保存に失敗しました";
            isErr = true;
        }
        else if (failedCount > 0)
        {
            status = $"ショートカットを初期化しましたが、{failedCount} 件の登録が他アプリと競合しました";
            isErr = true;
        }
        else
        {
            status = "ショートカットキーを既定値へ戻しました";
        }
        _platform.UpdateSettingsWindow(_settings, _isStartupEnabledQuery?.Invoke() ?? false, status, statusIsError: isErr);
    }

    public void SetStartupEnabled(bool enabled, bool notifyTray = true)
    {
        if (_setStartupHandler is null) return;
        if (_setStartupHandler(enabled))
        {
            _platform.SetStartupEnabled(enabled);
            _platform.UpdateSettingsWindow(
                _settings,
                enabled,
                statusMessage: enabled ? "Windows 起動時に自動で開始するよう設定しました" : "自動起動をオフにしました");
            if (notifyTray)
            {
                _platform.NotifyTray("LiltSpace 自動起動", enabled ? "Windows 起動時に自動で開始するよう設定しました" : "自動起動をオフにしました");
            }
        }
        else
        {
            _platform.UpdateSettingsWindow(_settings, _isStartupEnabledQuery?.Invoke() ?? false, "自動起動の設定変更に失敗しました", statusIsError: true);
            if (notifyTray)
            {
                _platform.NotifyTray("LiltSpace", "自動起動の設定変更に失敗しました", warning: true);
            }
        }
    }

    public void ToggleStartup()
    {
        if (_isStartupEnabledQuery is null) return;
        SetStartupEnabled(!_isStartupEnabledQuery(), notifyTray: true);
    }

    public void RestartApp()
    {
        if (!string.IsNullOrWhiteSpace(_currentExePath))
        {
            PendingLaunchExeAfterExit = _currentExePath;
            PendingLaunchArgsAfterExit = ["--settings"];
        }
        Shutdown(saveSessionLayout: true);
        _platform.RequestQuit();
    }

    // --- 計画実行（先書きジャーナル + Python v1.4.1 順序一致）---

    private void ScheduleDelayedFocus(long hwnd)
    {
        if (hwnd <= 0) return;
        _timers.SetOnce(TimerDelayedFocus, DelayedFocusRetryMs, () =>
        {
            if (ShouldYieldFocusToUserSwitch()) return;
            var loc = _manager.LocateWindow(hwnd);
            if (loc is null) return;
            var status = _manager.GetStatus(loc.Value.MonitorId);
            if (loc.Value.SpaceIndex != status.Current - 1) return;
            var tracked = FindTrackedWindow(hwnd);
            if (tracked is null || !_platform.IsSameWindowAlive(tracked.Value)) return;
            if (IsLeftMinimized(hwnd)) return;
            _platform.TryActivateWindow(hwnd, restoreMinimized: false, behindOverlay: false);
        });
    }

    private List<WindowRef> RestoreWindowsAndUpdateJournal(IReadOnlyList<WindowRef> toShow)
    {
        var failedAlive = new List<WindowRef>();
        foreach (var w in toShow)
        {
            if (!_platform.IsSameWindowAlive(w)) continue;
            if (!_hider.Show(w))
            {
                failedAlive.Add(w);
            }
        }
        try
        {
            if (failedAlive.Count == 0)
            {
                _journal.Clear();
            }
            else
            {
                _journal.Write(failedAlive);
                _log?.Warn($"一部ウィンドウの復元に失敗したためジャーナルへ残しました (failed={failedAlive.Count})");
            }
        }
        catch { }
        return failedAlive;
    }

    private sealed class ShowLanding
    {
        public List<long> Handles { get; } = [];
        public bool RestoresMinimized { get; set; }
    }

    private bool ApplyPlan(
        WindowPlan plan,
        SpaceManager.StateMemento beforeSnapshot,
        IReadOnlyList<MonitorInfo> monitors,
        bool deferPostJournal,
        ShowLanding? landing = null,
        IReadOnlyDictionary<WindowRef, WindowPlacement>? placements = null)
    {
        var hiddenAfter = _manager.HiddenWindows();
        if (plan.Hide.Count > 0)
        {
            var planned = hiddenAfter.Concat(plan.Show).Concat(plan.Hide).Concat(_pendingShow).Distinct().ToList();
            try
            {
                _journal.Write(planned);
            }
            catch (Exception ex)
            {
                _manager.RestoreState(beforeSnapshot);
                _log?.Error("ジャーナル先書きに失敗したため操作を中止しロールバックしました。", ex);
                _platform.NotifyTray("LiltSpace 安全保護", "リカバリ記録を書き込めなかったためスペース操作を中止しました", warning: true);
                return false;
            }
        }

        var monById = monitors.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var relocMap = new Dictionary<long, string>();
        foreach (var rel in plan.EffectiveRelocate)
        {
            relocMap[rel.Window.Handle] = rel.TargetMonitorId;
        }
        var hideSet = plan.Hide.Select(w => w.Handle).ToHashSet();

        // 1. Hide（別モニターへ移しながら隠すウィンドウは HideWhileMoving で移動先へ映さずに隠蔽）
        var hideInputTick = plan.Hide.Count > 0 ? _platform.GetLastInputTick() : null;
        if (plan.Hide.Count > 0) _platform.ClearWindowSwitchKeyLatch();
        var hideFailed = new List<WindowRef>();
        foreach (var w in plan.Hide)
        {
            _pendingShow.Remove(w);
            if (hideInputTick.HasValue) _hideInputTicks[w.Handle] = hideInputTick.Value;
            else _hideInputTicks.Remove(w.Handle);
            bool ok;
            if (relocMap.TryGetValue(w.Handle, out var targetMonId) && monById.TryGetValue(targetMonId, out var targetMon))
            {
                var (saved, maximized) = MoveTarget(w, targetMonId, placements);
                ok = _hider.HideWhileMoving(w, hm => _platform.MoveWindowToMonitor(w, targetMon, saved, hm, maximized));
            }
            else
            {
                ok = _hider.Hide(w);
            }
            if (!ok) hideFailed.Add(w);
        }
        if (hideFailed.Count > 0)
        {
            _log?.Warn($"一部ウィンドウの非表示に失敗しました (count={hideFailed.Count})");
        }

        // 2. Relocate（Hide 対象外のウィンドウのみ。パーク中窓のリターゲットやフォールバックはプラットフォームへ一本化）
        foreach (var rel in plan.EffectiveRelocate)
        {
            if (hideSet.Contains(rel.Window.Handle)) continue;
            if (!monById.TryGetValue(rel.TargetMonitorId, out var targetMon)) continue;
            var (saved, maximized) = MoveTarget(rel.Window, rel.TargetMonitorId, placements);
            _platform.MoveWindowToMonitor(rel.Window, targetMon, saved, null, maximized);
        }

        // 3. Show（plan.Focus のウィンドウを最後に Show して Z 順の自然さを保つ）
        var showOrdered = plan.Focus is long focusH
            ? plan.Show.Where(w => w.Handle != focusH).Concat(plan.Show.Where(w => w.Handle == focusH)).ToList()
            : plan.Show.ToList();

        foreach (var w in showOrdered)
        {
            var wasMinimized = landing is not null && _platform.IsWindowMinimized(w.Handle);
            var shown = _hider.Show(w);
            if (!shown)
            {
                if (_platform.IsSameWindowAlive(w)) _pendingShow.Add(w);
            }
            else
            {
                _pendingShow.Remove(w);
                if (landing is not null && !_hider.IsKeptMinimized(w))
                {
                    landing.Handles.Add(w.Handle);
                    if (wasMinimized) landing.RestoresMinimized = true;
                }
            }
            // 実際に最小化解除が発生しないケースは自己復元カウンタを 1 件戻す
            if (!shown || _hider.IsKeptMinimized(w) || _hider.WasShownInPlace(w) || _settings.HideMode != AppSettings.HideModeMinimize)
            {
                _manager.ConsumeRecentShowEvent(w.Handle);
            }
        }

        // 4. Parking 退避確認タイマー予約（1.2 秒後に画面に出てしまったアプリを検出して正規化/最小化フォールバック）
        if (plan.Hide.Count > 0 && _settings.HideMode == AppSettings.HideModeMinimize)
        {
            _timers.SetOnce(TimerParkCheck, ParkCheckDelayMs, () =>
            {
                if (_shuttingDown) return;
                try { _hider.CheckParked(); } catch { }
                SyncPreCoverArmed();
            });
        }

        if (deferPostJournal)
        {
            _timers.SetOnce(TimerPostJournal, DeferredJournalMs, FlushJournal);
        }
        else
        {
            FlushJournal();
        }
        SyncPreCoverArmed();
        QueueTutorialAdvance();
        return true;
    }

    /// <summary>
    /// 移動先での矩形と最大化状態。記憶から戻す窓は記憶の値を使い、通常矩形が分からなければ null にして
    /// 最大化時の矩形を通常矩形として書き込まないようにする。
    /// </summary>
    private (PixelRect? Rect, bool? Maximized) MoveTarget(WindowRef window, string targetMonitorId, IReadOnlyDictionary<WindowRef, WindowPlacement>? placements)
    {
        if (placements is not null && placements.TryGetValue(window, out var p)) return (p.Rect, p.Maximized);
        return _savedWindowRects.TryGetValue((window.Handle, targetMonitorId), out var r) ? (r, null) : (null, null);
    }

    private void FlushJournal()
    {
        try
        {
            var hidden = _manager.HiddenWindows().Concat(_pendingShow).Distinct().ToList();
            if (hidden.Count == 0)
            {
                _journal.Clear();
            }
            else
            {
                _journal.Write(hidden);
            }
        }
        catch (Exception ex)
        {
            _log?.Warn($"ジャーナル更新に失敗しました: {ex.Message}");
        }
    }

    private WindowRef? FindTrackedWindow(long hwnd)
    {
        foreach (var mon in _platform.GetAllMonitors())
        {
            var snap = _manager.GetMonitorSnapshot(mon.Id);
            foreach (var sp in snap.Spaces)
            {
                var found = sp.Windows.FirstOrDefault(w => w.Handle == hwnd);
                if (found.Handle != 0) return found;
            }
        }
        return null;
    }

    private void UpdateTrayHotkeyLabels()
    {
        if (_settings.Hotkeys.TryGetValue(HotkeyAction.ToggleMissionControl, out var ov))
        {
            _platform.SetOverviewHotkeyLabel(ov.DisplayText);
        }
        var addTxt = _settings.Hotkeys.TryGetValue(HotkeyAction.AddSpace, out var add) ? add.DisplayText : "Ctrl+Alt+N";
        var remTxt = _settings.Hotkeys.TryGetValue(HotkeyAction.RemoveSpace, out var rem) ? rem.DisplayText : "Ctrl+Alt+W";
        _platform.SetSpaceHotkeyLabels(addTxt, remTxt);
    }
}
