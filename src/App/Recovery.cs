using System.Diagnostics;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Spaces;
using LiltSpace.Win32;

namespace LiltSpace.App;

public sealed record RestoreOutcome(
    JournalStatus Status,
    int RestoredCount,
    IReadOnlyList<WindowRef> RestoredWindows,
    IReadOnlyList<WindowRef> RemainingWindows,
    string? PreservedPath = null);

/// <summary>
/// 5 層クラッシュ保護の監視プロセス（--watchdog）およびジャーナル復元（--restore / 起動時 / 異常終了時）実装。
/// v1.4.1 準拠: 本体と同一 Mutex 排他取得による TOCTOU 防止、オフスクリーン戻し、二重 show 防止、詳細ログ接続。
/// </summary>
public static class CrashRecovery
{
    public const string MainMutexName = "Local\\LiltSpace.Main";

    public static Process? SpawnWatchdog(int parentPid, string journalPath, FileLog? log = null)
    {
        try
        {
            var exe = AppPaths.GetCurrentExePath();
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return null;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--watchdog");
            psi.ArgumentList.Add(parentPid.ToString());
            psi.ArgumentList.Add("--journal");
            psi.ArgumentList.Add(journalPath);
            return Process.Start(psi);
        }
        catch (Exception ex)
        {
            log?.Warn($"Watchdog 起動に失敗しました: {ex.Message}");
            return null;
        }
    }

    /// <param name="sessionLayoutPath">本体が正常終了せずに消えたとき、配置の記憶を残さないよう消すファイル。</param>
    public static int RunWatchdog(int parentPid, string journalPath, FileLog? log = null, string? sessionLayoutPath = null)
    {
        if (parentPid <= 0)
        {
            log?.Warn($"監視プロセス: PID が不正です ({parentPid})");
            return 2;
        }

        log?.Info($"監視プロセス開始 (parentPid={parentPid})");
        var waitErr = ProcessWaitHelper.WaitForProcessExit(parentPid);
        if (waitErr is not null)
        {
            log?.Warn($"監視プロセス: 親プロセス（pid {parentPid}）の監視を継続できませんでした: {waitErr}");
            return 1;
        }

        // 本体と同一の Mutex を排他取得してから復元することで、直後の新本体起動との TOCTOU 競合を防ぐ
        using var mutex = new SingleInstanceMutex(MainMutexName);
        var (acquired, _) = mutex.Acquire();
        if (!acquired)
        {
            log?.Info("監視プロセス: 新しい本体がすでに起動しているため復元を見送りました。");
            return 0;
        }

        // 正常終了／更新終了マーク付きでなければ「監視プロセス復旧済み」を印字するに留め、
        // バージョン更新起動なら保持・同一バージョン異常終了なら消去の最終判定は次回本体起動時へ委ねる
        if (sessionLayoutPath is not null)
        {
            try
            {
                var store = new SessionLayoutStore(sessionLayoutPath);
                var sid = AppPaths.GetCurrentSessionId();
                var luid = AppPaths.GetCurrentLogonLuid();
                if (store.HasCleanExitMarker(sid, luid))
                {
                    log?.Info("監視プロセス: 正常終了／更新終了マーク付きのスペース記憶を保持しました。");
                }
                else if (store.MarkWatchdogRecovered(sid, luid))
                {
                    log?.Info("監視プロセス: 次回起動時に異常終了／更新を判別できるようスペース記憶へ復旧印を記録しました。");
                }
            }
            catch { }
        }
        var outcome = RestoreFromJournalDetailed(journalPath, log, sourceLabel: "監視プロセス");
        if (outcome.RestoredCount > 0)
        {
            log?.Warn($"監視プロセスが異常終了を検知し {outcome.RestoredCount} 件のウィンドウを復元しました。");
        }
        return outcome.RemainingWindows.Count == 0 && outcome.Status == JournalStatus.Ok ? 0 : 1;
    }

    public static int RestoreFromJournal(string journalPath, FileLog? log = null) =>
        RestoreFromJournalDetailed(journalPath, log).RestoredCount;

    public static RestoreOutcome RestoreFromJournalDetailed(
        string journalPath,
        FileLog? log = null,
        IWindowHider? hiderOverride = null,
        string sourceLabel = "ジャーナル復元",
        Func<WindowRef, bool>? isAliveOverride = null)
    {
        var journal = new RecoveryJournal(journalPath);
        var read = journal.Read();
        if (read.Status != JournalStatus.Ok)
        {
            log?.Warn($"{sourceLabel}: ジャーナル読込ステータス={read.Status} (preserved={read.PreservedPath})");
            return new RestoreOutcome(read.Status, 0, [], [], read.PreservedPath);
        }
        if (read.Windows.Count == 0)
        {
            try { journal.Clear(); } catch { }
            return new RestoreOutcome(JournalStatus.Ok, 0, [], []);
        }

        Func<WindowRef, bool> isAlive;
        IWindowHider hider;
        if (hiderOverride is not null && isAliveOverride is not null)
        {
            hider = hiderOverride;
            isAlive = isAliveOverride;
        }
        else
        {
            var monitors = new Win32Monitors();
            var access = new Win32ProcessAccess();
            var enumerator = new Win32WindowEnumerator(monitors, access);
            hider = hiderOverride ?? CreateRecoveryHider(enumerator, access, monitors, log);
            isAlive = isAliveOverride ?? enumerator.IsSameWindowAlive;
        }

        var restored = new List<WindowRef>();
        var stillFailed = new List<WindowRef>();
        foreach (var w in read.Windows)
        {
            if (!isAlive(w)) continue;
            if (hider.Show(w))
            {
                restored.Add(w);
            }
            else
            {
                stillFailed.Add(w);
            }
        }

        try
        {
            if (stillFailed.Count == 0)
            {
                journal.Clear();
            }
            else
            {
                journal.Write(stillFailed);
                log?.Warn($"{sourceLabel}: 一部ウィンドウの復元に失敗したためジャーナルへ残しました (failed={stillFailed.Count})");
            }
        }
        catch (Exception ex)
        {
            log?.Warn($"{sourceLabel}: ジャーナル更新に失敗しました: {ex.Message}");
        }

        log?.Info($"{sourceLabel}: 復元完了 restored={restored.Count}/{read.Windows.Count}, remaining={stillFailed.Count}");
        return new RestoreOutcome(JournalStatus.Ok, restored.Count, restored, stillFailed);
    }

    public static ShowWindowHider CreateRecoveryHider(
        Win32WindowEnumerator enumerator,
        Win32ProcessAccess access,
        Win32Monitors monitors,
        FileLog? log)
    {
        var hider = new ShowWindowHider(enumerator, access, monitors.GetAll, parkOffscreen: false);
        if (log is not null) hider.SetLog(msg => log.Info(msg));
        return hider;
    }
}
