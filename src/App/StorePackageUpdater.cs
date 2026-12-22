using Windows.ApplicationModel;
using Windows.Services.Store;

namespace LiltSpace.App;

/// <summary>
/// Microsoft Store 版の更新。Store の公式 API（Windows.Services.Store）で確認・ダウンロード・適用し、
/// 独自サーバーや GitHub には接続しない（Store 版の更新は Microsoft Store からだけ届ける）。
/// インストールが始まると Windows がこのプロセスを終了させるため、呼び出し側は事前に窓を戻しておく。
/// StoreContext の呼び出しはすべて UI スレッドで始め（確認画面を出す Request* は UI スレッド必須）、完了だけを裏で待つ。
/// </summary>
public sealed class StorePackageUpdater : IAppUpdateChannel, IDisposable
{
    public const string NotFromStoreMessage =
        "この LiltSpace は Microsoft Store から入手した版ではないため、Store の更新は確認できません。最新版は Microsoft Store から入手できます。";

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan FastDownloadWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Store は 30 分に 1 回までしか実際に確かめず、それより早い問い合わせには前回の結果を返す。
    /// 更新を入れてからこの時間がたつまでは、入れ終えた更新が「あり」と返りうるので問い合わせない。
    /// </summary>
    private static readonly TimeSpan StoreRecheckWindow = TimeSpan.FromMinutes(31);

    private readonly string _currentVersion;
    private readonly Func<nint> _ownerHwnd;
    private readonly Action<Action> _postToUi;
    private readonly FileLog? _log;
    private readonly bool _fromStore;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private StoreContext? _context;
    private IReadOnlyList<StorePackageUpdate>? _pending;
    private CancellationTokenSource? _bgDownloadCts;
    private Task<StorePackageUpdateResult>? _bgDownloadTask;
    private bool _bgDownloadCompleted;
    private string? _bgDownloadedKey;
    private int _checkInFlight;
    private int _installInFlight;
    private volatile bool _disposed;

    /// <param name="ownerHwnd">Store の確認画面の親にするウィンドウ。アプリの終了まで破棄されないものを渡す。</param>
    /// <param name="postToUi">UI スレッドで処理を実行する手段。</param>
    public StorePackageUpdater(string currentVersion, Func<nint> ownerHwnd, Action<Action> postToUi, FileLog? log = null)
    {
        _currentVersion = currentVersion;
        _ownerHwnd = ownerHwnd;
        _postToUi = postToUi;
        _log = log;
        _fromStore = IsInstalledFromStore();
    }

    /// <summary>Store から入れた版だけが裏で確認する。サイドロード版は押したときだけ問い合わせて案内する。</summary>
    public bool AllowsBackgroundChecks => _fromStore;

    public string? ManualCheckUnavailableMessage => null;

    public UpdateApplyMode ApplyMode => UpdateApplyMode.InPlace;

    public void Check(bool manual, Action<UpdateCheckOutcome, bool> onCompleted)
    {
        if (_disposed || Interlocked.CompareExchange(ref _checkInFlight, 1, 0) != 0) return;
        _ = RunCheckAsync(manual, onCompleted);
    }

    private async Task RunCheckAsync(bool manual, Action<UpdateCheckOutcome, bool> onCompleted)
    {
        UpdateCheckOutcome outcome;
        try
        {
            outcome = await CheckCoreAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            outcome = new UpdateCheckOutcome(UpdateCheckStatus.Failed, _currentVersion, ErrorMessage: "Store への問い合わせがタイムアウトしました");
        }
        catch (Exception ex)
        {
            _log?.Warn($"Store 更新の確認で例外が発生しました: {Describe(ex)}");
            outcome = new UpdateCheckOutcome(UpdateCheckStatus.Failed, _currentVersion, ErrorMessage: $"Store の更新を確認できませんでした ({Describe(ex)})");
        }
        finally
        {
            Interlocked.Exchange(ref _checkInFlight, 0);
        }
        if (_disposed) return;
        try { onCompleted(outcome, manual); }
        catch (Exception ex) { _log?.Warn($"更新確認の通知で例外が発生しました: {ex.Message}"); }
    }

    private async Task<UpdateCheckOutcome> CheckCoreAsync()
    {
        if (_fromStore && WasInstalledWithin(StoreRecheckWindow))
        {
            _log?.Info("Store 更新の確認: インストール（更新）から 30 分たっていないため、問い合わせずに最新とみなします");
            lock (_gate)
            {
                _pending = null;
                _bgDownloadCompleted = false;
                _bgDownloadedKey = null;
            }
            return new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, _currentVersion);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        cts.CancelAfter(CheckTimeout);

        IReadOnlyList<StorePackageUpdate> updates;
        try
        {
            updates = await OnUiAsync(c => c.GetAppAndOptionalStorePackageUpdatesAsync().AsTask(cts.Token), cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!_fromStore && ex is not OperationCanceledException)
        {
            _log?.Info($"Store 更新の確認: Store 以外から入れた版のため確認できません ({Describe(ex)})");
            return new UpdateCheckOutcome(UpdateCheckStatus.NotAvailable, _currentVersion, ErrorMessage: NotFromStoreMessage);
        }

        if (!_fromStore)
        {
            _log?.Info($"Store 更新の確認: Store 以外から入れた版のため結果を使いません (updates={updates.Count})");
            return new UpdateCheckOutcome(UpdateCheckStatus.NotAvailable, _currentVersion, ErrorMessage: NotFromStoreMessage);
        }

        if (updates.Count == 0)
        {
            lock (_gate)
            {
                _pending = null;
                _bgDownloadCompleted = false;
                _bgDownloadedKey = null;
            }
            return new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, _currentVersion);
        }

        var updatesKey = BuildUpdatesKey(updates);
        // 進行中の裏ダウンロードがあれば重複起動せず状態を返す
        Task<StorePackageUpdateResult>? inflightDl;
        bool alreadyDownloadedSame;
        lock (_gate)
        {
            inflightDl = _bgDownloadTask;
            alreadyDownloadedSame = _bgDownloadCompleted && string.Equals(_bgDownloadedKey, updatesKey, StringComparison.Ordinal);
            _pending = updates;
            if (!alreadyDownloadedSame)
            {
                _bgDownloadCompleted = false;
                _bgDownloadedKey = null;
            }
        }
        if (inflightDl is not null && !inflightDl.IsCompleted)
        {
            _log?.Info("Store 更新の裏ダウンロードが継続中のため、新たなダウンロードは重ねずに通知します");
            return new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, _currentVersion, DownloadPending: true);
        }
        if (alreadyDownloadedSame)
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, _currentVersion, DownloadPending: false);
        }

        _log?.Info($"Store 更新があります ({updates.Count} 件)");
        if (await OnUiAsync(c => Task.FromResult(c.CanSilentlyDownloadStorePackageUpdates), cts.Token).ConfigureAwait(false))
        {
            var dlCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            dlCts.CancelAfter(DownloadTimeout);
            // detachOnCancel: false により、キャンセル時も WinRT 操作自体の終了を待機できる
            var downloadTask = OnUiAsync(c => c.TrySilentDownloadStorePackageUpdatesAsync(updates).AsTask(dlCts.Token), dlCts.Token, detachOnCancel: false);
            lock (_gate)
            {
                _bgDownloadCts = dlCts;
                _bgDownloadTask = downloadTask;
            }

            Task finished;
            using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token))
            {
                var delayTask = Task.Delay(FastDownloadWait, waitCts.Token);
                finished = await Task.WhenAny(downloadTask, delayTask).ConfigureAwait(false);
                if (finished == downloadTask) waitCts.Cancel();
            }

            if (_disposeCts.IsCancellationRequested)
            {
                _ = ObserveBackgroundDownloadAsync(downloadTask, dlCts, updatesKey);
                _disposeCts.Token.ThrowIfCancellationRequested();
            }

            if (finished == downloadTask)
            {
                try
                {
                    var result = await downloadTask.ConfigureAwait(false);
                    if (result.OverallState == StorePackageUpdateState.Completed)
                    {
                        lock (_gate)
                        {
                            _bgDownloadCompleted = true;
                            _bgDownloadedKey = updatesKey;
                        }
                        _log?.Info("Store 更新の裏ダウンロードが完了しました");
                        return new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, _currentVersion);
                    }
                    _log?.Info($"Store 更新を裏でダウンロードできませんでした ({result.OverallState})。適用時にダウンロードします");
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    _log?.Info("Store 更新の裏ダウンロードがタイムアウトしました。適用時にダウンロードします");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Warn($"Store 更新の裏ダウンロードで例外が発生しました: {Describe(ex)}");
                }
                finally
                {
                    ClearBackgroundDownload(downloadTask, dlCts);
                }
            }
            else
            {
                // 裏ダウンロードに 10 秒以上かかる場合は先に通知してボタンを出し、ダウンロードはタイムアウト付きで裏継続する
                _log?.Info("Store 更新の裏ダウンロードを継続しつつ、更新ありを先に通知します");
                _ = ObserveBackgroundDownloadAsync(downloadTask, dlCts, updatesKey);
            }
        }
        return new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, _currentVersion, DownloadPending: true);
    }

    private static string BuildUpdatesKey(IReadOnlyList<StorePackageUpdate> updates)
    {
        try
        {
            return string.Join("|", updates.Select(u => $"{u.Package.Id.FullName}:{u.Mandatory}"));
        }
        catch
        {
            return $"count:{updates.Count}";
        }
    }

    private void ClearBackgroundDownload(Task<StorePackageUpdateResult> task, CancellationTokenSource dlCts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_bgDownloadTask, task))
            {
                _bgDownloadTask = null;
                _bgDownloadCts = null;
            }
        }
        try { dlCts.Dispose(); } catch { }
    }

    private async Task ObserveBackgroundDownloadAsync(Task<StorePackageUpdateResult> downloadTask, CancellationTokenSource dlCts, string updatesKey)
    {
        try
        {
            var result = await downloadTask.ConfigureAwait(false);
            if (result.OverallState == StorePackageUpdateState.Completed)
            {
                lock (_gate)
                {
                    _bgDownloadCompleted = true;
                    _bgDownloadedKey = updatesKey;
                }
            }
            _log?.Info($"継続中の Store 裏ダウンロードが完了しました: {result.OverallState}");
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) _log?.Info("継続中の Store 裏ダウンロードが中断またはタイムアウトしました");
        }
        catch (Exception ex)
        {
            _log?.Warn($"継続中の Store 裏ダウンロードで例外が発生しました: {Describe(ex)}");
        }
        finally
        {
            ClearBackgroundDownload(downloadTask, dlCts);
        }
    }

    private async Task WaitOrCancelBackgroundDownloadAsync(CancellationToken ct)
    {
        Task<StorePackageUpdateResult>? task;
        CancellationTokenSource? dlCts;
        lock (_gate)
        {
            task = _bgDownloadTask;
            dlCts = _bgDownloadCts;
        }
        if (task is null || task.IsCompleted) return;
        _log?.Info("適用開始前に進行中の Store 裏ダウンロードを終了待機します");
        try { dlCts?.Cancel(); } catch { }
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }
    }

    public (bool Ok, string? InstallerPath, string? Error) PrepareInstallerForExit() =>
        (false, null, "Store 版はアプリを動かしたまま更新します");

    public void InstallInPlace(Action<UpdateInstallOutcome> onCompleted)
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _installInFlight, 1, 0) != 0) return;
        _ = RunInstallAsync(onCompleted);
    }

    private async Task RunInstallAsync(Action<UpdateInstallOutcome> onCompleted)
    {
        UpdateInstallOutcome outcome;
        try
        {
            outcome = await InstallCoreAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return;
        }
        catch (Exception ex)
        {
            _log?.Warn($"Store 更新の適用で例外が発生しました: {Describe(ex)}");
            outcome = new UpdateInstallOutcome(UpdateInstallStatus.Failed, Describe(ex));
        }
        finally
        {
            Interlocked.Exchange(ref _installInFlight, 0);
        }
        if (_disposed) return;
        try { onCompleted(outcome); }
        catch (Exception ex) { _log?.Warn($"更新適用の通知で例外が発生しました: {ex.Message}"); }
    }

    private async Task<UpdateInstallOutcome> InstallCoreAsync()
    {
        var ct = _disposeCts.Token;
        // 同一 StoreContext での競合を避けるため、裏継続中のダウンロードを先に止める
        await WaitOrCancelBackgroundDownloadAsync(ct).ConfigureAwait(false);
        IReadOnlyList<StorePackageUpdate>? updates;
        lock (_gate) updates = _pending;
        if (updates is null || updates.Count == 0)
        {
            updates = await OnUiAsync(c => c.GetAppAndOptionalStorePackageUpdatesAsync().AsTask(ct), ct).ConfigureAwait(false);
        }
        if (updates.Count == 0)
        {
            return new UpdateInstallOutcome(UpdateInstallStatus.Failed, "適用できる更新が見つかりませんでした（すでに更新済みの可能性があります）");
        }

        // インストールは Windows がこのプロセスを終了させて完了する。終了処理で取り消しを送らないよう、
        // 操作にはトークンを渡さず、終了時は待つのをやめるだけにする（OnUiAsync の WaitAsync）
        StorePackageUpdateResult result;
        if (await OnUiAsync(c => Task.FromResult(c.CanSilentlyDownloadStorePackageUpdates), ct).ConfigureAwait(false))
        {
            _log?.Info("Store 更新を通知なしでダウンロード・インストールします（インストール時に Windows がアプリを終了します）");
            result = await OnUiAsync(c => c.TrySilentDownloadAndInstallStorePackageUpdatesAsync(updates).AsTask(), ct).ConfigureAwait(false);
            if (result.OverallState is not (StorePackageUpdateState.Completed or StorePackageUpdateState.Canceled))
            {
                _log?.Info($"通知なしの適用が完了しませんでした ({result.OverallState})。Store の確認画面で適用します");
                result = await OnUiAsync(c => c.RequestDownloadAndInstallStorePackageUpdatesAsync(updates).AsTask(), ct).ConfigureAwait(false);
            }
        }
        else
        {
            _log?.Info("Store の確認画面で更新をダウンロード・インストールします");
            result = await OnUiAsync(c => c.RequestDownloadAndInstallStorePackageUpdatesAsync(updates).AsTask(), ct).ConfigureAwait(false);
        }

        if (result.OverallState != StorePackageUpdateState.Completed)
        {
            lock (_gate)
            {
                _bgDownloadCompleted = false;
                _bgDownloadedKey = null;
            }
        }
        _log?.Info($"Store 更新の適用結果: {result.OverallState}");
        return result.OverallState switch
        {
            StorePackageUpdateState.Completed => new UpdateInstallOutcome(UpdateInstallStatus.Completed),
            StorePackageUpdateState.Canceled => new UpdateInstallOutcome(UpdateInstallStatus.Canceled),
            StorePackageUpdateState.ErrorLowBattery => new UpdateInstallOutcome(UpdateInstallStatus.Failed, "バッテリー残量が少ないため更新できませんでした"),
            StorePackageUpdateState.ErrorWiFiRecommended or StorePackageUpdateState.ErrorWiFiRequired =>
                new UpdateInstallOutcome(UpdateInstallStatus.Failed, "Wi-Fi などの従量課金でない回線で更新してください"),
            var other => new UpdateInstallOutcome(UpdateInstallStatus.Failed, $"Store から更新を適用できませんでした ({other})"),
        };
    }

    /// <summary>StoreContext の操作を UI スレッドで始め、終わるのを裏で待つ。</summary>
    private async Task<T> OnUiAsync<T>(Func<StoreContext, Task<T>> start, CancellationToken ct, bool detachOnCancel = true)
    {
        var started = new TaskCompletionSource<Task<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(() => started.TrySetCanceled(ct)))
        {
            _postToUi(() =>
            {
                if (started.Task.IsCompleted) return;
                try
                {
                    var op = start(Context());
                    if (!started.TrySetResult(op)) ObserveFault(op);
                }
                catch (Exception ex) { started.TrySetException(ex); }
            });
            var operation = await started.Task.ConfigureAwait(false);
            if (!detachOnCancel)
            {
                return await operation.ConfigureAwait(false);
            }
            try
            {
                return await operation.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ObserveFault(operation);
                throw;
            }
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    /// <summary>UI スレッドで 1 度だけ作り、親ウィンドウを設定して使い回す。</summary>
    private StoreContext Context()
    {
        if (_context is not null) return _context;
        var context = StoreContext.GetDefault();
        var owner = _ownerHwnd();
        if (owner != 0)
        {
            try
            {
                WinRT.Interop.InitializeWithWindow.Initialize(context, owner);
            }
            catch (Exception ex)
            {
                _log?.Info($"StoreContext の親ウィンドウを設定できませんでした: {Describe(ex)}");
            }
        }
        _context = context;
        return context;
    }

    private static bool IsInstalledFromStore()
    {
        try
        {
            return Package.Current.SignatureKind == PackageSignatureKind.Store;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>このパッケージを入れた（更新した）のが window 以内か。</summary>
    private static bool WasInstalledWithin(TimeSpan window)
    {
        try
        {
            var since = DateTimeOffset.Now - Package.Current.InstalledDate;
            return since >= TimeSpan.Zero && since < window;
        }
        catch
        {
            return false;
        }
    }

    private static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }
        CancellationTokenSource? dlCts;
        lock (_gate) dlCts = _bgDownloadCts;
        try { dlCts?.Cancel(); } catch { }
    }
}
