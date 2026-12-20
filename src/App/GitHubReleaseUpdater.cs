using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiltSpace.Core.Settings;

namespace LiltSpace.App;

public sealed record GitHubReleaseAsset(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
    [property: JsonPropertyName("size")] long Size);

public sealed record GitHubReleaseDto(
    [property: JsonPropertyName("tag_name")] string TagName,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("assets")] List<GitHubReleaseAsset>? Assets);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GitHubReleaseDto))]
internal sealed partial class UpdaterJsonContext : JsonSerializerContext;

public enum UpdateCheckStatus
{
    UpToDate,
    ReadyToInstall,
    Failed,

    /// <summary>この入手経路では更新を確認できない（Store 以外から入れた MSIX など）。ErrorMessage に案内を入れる。</summary>
    NotAvailable,
}

/// <param name="DownloadPending">更新はあるが、まだダウンロードしていない（適用時にダウンロードする）。</param>
public sealed record UpdateCheckOutcome(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? RemoteVersion = null,
    string? InstallerPath = null,
    string? ErrorMessage = null,
    bool DownloadPending = false);

/// <summary>
/// GitHub Releases ベースの Trimming 完全互換・SHA-256 検証付き MSI 自動更新サービス。
/// - 公式リポジトリ（Allowlist）のみ許可（未署名 MSI の任意リポジトリ差し替えを防止）
/// - 自動リダイレクト無効＋各ホップ事前ドメイン検証＋API/ストリーム双方のチャンク/全体タイムアウトとサイズ上限
/// - `.msi` と `.sha256`（または `SHA256SUMS.txt`）を `%LOCALAPPDATA%\LiltSpace\updates\` へ原子的保存・SHA-256 検証
/// - 終了後に `msiexec /i "<msi>" /passive /norestart LAUNCHAPP=1 LAUNCHARGS=--background` でサイレントアップグレード＆自動再起動
/// </summary>
public sealed class GitHubReleaseUpdater : IDisposable
{
    private const long MaxMsiSizeBytes = 256L * 1024 * 1024;
    private const long MaxHashFileSizeBytes = 64L * 1024;
    private const long MaxApiResponseBytes = 2L * 1024 * 1024;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan OverallCheckTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan StreamReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] AllowedApiHosts =
    [
        "api.github.com",
    ];

    private static readonly string[] AllowedDownloadHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com",
    ];

    private static readonly HashSet<string> AllowedRepositories = new(StringComparer.OrdinalIgnoreCase)
    {
        AutoUpdateSettings.DefaultRepo,
    };

    private readonly string _updatesDir;
    private readonly FileLog? _log;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _disposeCts = new();
    private volatile bool _disposed;
    private readonly object _gate = new();
    private bool _checkInFlight;
    private bool _pendingManualEscalation;
    private string? _readyVersion;
    private string? _readyMsiPath;
    private string? _readyExpectedSha256;

    public string? ReadyVersion
    {
        get { lock (_gate) return _readyVersion; }
    }

    public GitHubReleaseUpdater(string updatesDir, string currentVersion, FileLog? log = null, HttpMessageHandler? handler = null)
    {
        _updatesDir = updatesDir;
        _log = log;
        var effectiveHandler = handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        _http = new HttpClient(effectiveHandler, disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(45);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"LiltSpace/{SanitizeUserAgentVersion(currentVersion)}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    private static string SanitizeUserAgentVersion(string version)
    {
        var clean = new string((version ?? "1.0.0").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return string.IsNullOrEmpty(clean) ? "1.0.0" : clean;
    }

    // --- 純粋ロジック（単体テスト可能）---

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var dash = s.IndexOfAny(['-', '+']);
        if (dash >= 0) s = s[..dash];
        var parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;
        if (!int.TryParse(parts[0], out var major) || major < 0) return false;
        if (!int.TryParse(parts[1], out var minor) || minor < 0) return false;
        var build = 0;
        var revision = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out build) || build < 0)) return false;
        if (parts.Length >= 4 && (!int.TryParse(parts[3], out revision) || revision < 0)) return false;
        version = parts.Length == 4 ? new Version(major, minor, build, revision) : new Version(major, minor, build);
        return true;
    }

    public static string NormalizeVersionLabel(string raw)
    {
        if (!TryParseVersion(raw, out var v)) return raw.Trim().TrimStart('v', 'V');
        return v.Revision > 0 ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static bool IsNewerVersion(string currentVersion, string remoteTag)
    {
        if (!TryParseVersion(currentVersion, out var cur) || !TryParseVersion(remoteTag, out var rem))
        {
            return false;
        }
        return CompareVersions(rem, cur) > 0;
    }

    private static int CompareVersions(Version a, Version b)
    {
        var c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        c = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
        if (c != 0) return c;
        return Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
    }

    public static bool IsValidRepoSlug(string? repo) => AutoUpdateSettings.IsValidRepoSlug(repo);

    public static bool IsAllowedRepository(string? repo) =>
        IsValidRepoSlug(repo) && AllowedRepositories.Contains(repo!.Trim());

    public static bool IsAllowedApiUrl(string? url) => IsAllowedHttpsHost(url, AllowedApiHosts);

    public static bool IsAllowedDownloadUrl(string? url) => IsAllowedHttpsHost(url, AllowedDownloadHosts);

    private static bool IsAllowedHttpsHost(string? url, string[] hosts)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var host in hosts)
        {
            if (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsSafeMsiFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return false;
        if (!name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.StartsWith('.') || name.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return false;
        }
        return true;
    }

    public static GitHubReleaseDto? ParseReleaseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize(json, UpdaterJsonContext.Default.GitHubReleaseDto);
    }

    public static (GitHubReleaseAsset? Msi, GitHubReleaseAsset? Sha256) SelectMsiAndHashAssets(IReadOnlyList<GitHubReleaseAsset>? assets)
    {
        if (assets is null || assets.Count == 0) return (null, null);
        var msi = assets.FirstOrDefault(a =>
                      a.Name.EndsWith("-win-x64.msi", StringComparison.OrdinalIgnoreCase))
                  ?? assets.FirstOrDefault(a =>
                      a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
        if (msi is null) return (null, null);

        var exactHashName = msi.Name + ".sha256";
        var hash = assets.FirstOrDefault(a => string.Equals(a.Name, exactHashName, StringComparison.OrdinalIgnoreCase))
                   ?? assets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                   ?? assets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        return (msi, hash);
    }

    public static string? ParseExpectedSha256(string? content, string msiFileName)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        string? hashOnlySingle = null;
        var lines = content.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;
            var candidate = tokens[0].Trim();
            if (!IsHexSha256(candidate)) continue;

            if (tokens.Length == 1)
            {
                hashOnlySingle ??= candidate.ToLowerInvariant();
                continue;
            }

            var fileToken = tokens[^1].Trim().TrimStart('*');
            if (string.Equals(Path.GetFileName(fileToken), msiFileName, StringComparison.OrdinalIgnoreCase))
            {
                return candidate.ToLowerInvariant();
            }
        }
        return lines.Length == 1 ? hashOnlySingle : null;
    }

    public static bool IsHexSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64) return false;
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    public static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !IsHexSha256(expectedHex))
        {
            return false;
        }
        try
        {
            using var fs = File.OpenRead(filePath);
            var hash = SHA256.HashData(fs);
            var actual = Convert.ToHexString(hash).ToLowerInvariant();
            return string.Equals(actual, expectedHex.ToLowerInvariant(), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void CleanupOldMsiFiles(string updatesDir, string? keepFileName = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(updatesDir) || !Directory.Exists(updatesDir)) return;
            foreach (var f in Directory.EnumerateFiles(updatesDir, "*.msi"))
            {
                if (!string.IsNullOrWhiteSpace(keepFileName) &&
                    string.Equals(Path.GetFileName(f), keepFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try { File.Delete(f); } catch { }
            }
            foreach (var f in Directory.EnumerateFiles(updatesDir, "*.part"))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    // --- 非同期確認・ダウンロード・適用 ---

    public void CheckInBackground(string repo, string currentVersion, bool manual, Action<UpdateCheckOutcome, bool> onCompleted)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_checkInFlight)
            {
                // 自動確認の実行中に手動確認が来た場合は、完了通知を手動扱いに昇格する
                if (manual) _pendingManualEscalation = true;
                return;
            }
            _checkInFlight = true;
            _pendingManualEscalation = manual;
        }

        _ = Task.Run(async () =>
        {
            UpdateCheckOutcome outcome;
            var effectiveManual = manual;
            try
            {
                if (_disposed) return;
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                linkedCts.CancelAfter(OverallCheckTimeout);
                outcome = await CheckAndStageAsync(repo, currentVersion, linkedCts.Token).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                if (_disposed) return;
                outcome = new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, ErrorMessage: "更新確認がタイムアウトしました");
            }
            catch (Exception ex)
            {
                _log?.Warn($"自動更新確認で例外が発生しました: {ex.Message}");
                outcome = new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, ErrorMessage: $"更新確認に失敗しました: {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    effectiveManual = _pendingManualEscalation || manual;
                    _pendingManualEscalation = false;
                    _checkInFlight = false;
                }
            }

            if (_disposed) return;
            try
            {
                onCompleted(outcome, effectiveManual);
            }
            catch (Exception ex)
            {
                _log?.Warn($"更新確認コールバックで例外が発生しました: {ex.Message}");
            }
        });
    }

    public async Task<UpdateCheckOutcome> CheckAndStageAsync(string repo, string currentVersion, CancellationToken ct)
    {
        if (!IsAllowedRepository(repo))
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, ErrorMessage: "許可されていない更新リポジトリが指定されています");
        }

        var apiUrl = $"https://api.github.com/repos/{repo.Trim()}/releases/latest";
        string body;
        using (var resp = await SendWithValidatedRedirectsAsync(apiUrl, isApi: true, ct).ConfigureAwait(false))
        {
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, ErrorMessage: $"GitHub Releases API 応答エラー (HTTP {(int)resp.StatusCode})");
            }
            body = await ReadResponseStringWithLimitsAsync(resp, MaxApiResponseBytes, ct).ConfigureAwait(false);
        }

        var release = ParseReleaseJson(body);
        if (release is null || string.IsNullOrWhiteSpace(release.TagName))
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, ErrorMessage: "リリース情報の解析に失敗しました");
        }
        if (release.Draft || release.Prerelease)
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, currentVersion);
        }

        var remoteVersion = NormalizeVersionLabel(release.TagName);
        if (!IsNewerVersion(currentVersion, release.TagName))
        {
            // 自動更新直後にロックで残っていた旧 MSI をここで掃除する
            CleanupOldMsiFiles(_updatesDir);
            return new UpdateCheckOutcome(UpdateCheckStatus.UpToDate, currentVersion, remoteVersion);
        }

        var (msiAsset, hashAsset) = SelectMsiAndHashAssets(release.Assets);
        if (msiAsset is null || hashAsset is null)
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "MSI または SHA-256 検証ファイルがリリースに含まれていません");
        }
        if (!IsAllowedDownloadUrl(msiAsset.BrowserDownloadUrl) || !IsAllowedDownloadUrl(hashAsset.BrowserDownloadUrl))
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "許可されていないダウンロード URL が検出されました");
        }
        if (!IsSafeMsiFileName(msiAsset.Name))
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "配布 MSI ファイル名が不正です");
        }
        if (msiAsset.Size > MaxMsiSizeBytes || hashAsset.Size > MaxHashFileSizeBytes)
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "配布ファイルサイズが上限を超えています");
        }

        string hashText;
        using (var hashResp = await SendWithValidatedRedirectsAsync(hashAsset.BrowserDownloadUrl, isApi: false, ct).ConfigureAwait(false))
        {
            hashResp.EnsureSuccessStatusCode();
            hashText = await ReadResponseStringWithLimitsAsync(hashResp, MaxHashFileSizeBytes, ct).ConfigureAwait(false);
        }

        var expectedSha = ParseExpectedSha256(hashText, msiAsset.Name);
        if (expectedSha is null)
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "SHA-256 ハッシュ値の解析に失敗しました");
        }

        Directory.CreateDirectory(_updatesDir);
        var updatesDirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_updatesDir));
        var targetMsiPath = Path.GetFullPath(Path.Combine(updatesDirFull, msiAsset.Name));
        if (!targetMsiPath.StartsWith(updatesDirFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "保存先パス検証に失敗しました");
        }

        if (!VerifyFileSha256(targetMsiPath, expectedSha))
        {
            var partPath = targetMsiPath + $".{Environment.ProcessId}.part";
            try
            {
                using var msiResp = await SendWithValidatedRedirectsAsync(msiAsset.BrowserDownloadUrl, isApi: false, ct).ConfigureAwait(false);
                msiResp.EnsureSuccessStatusCode();
                await WriteResponseFileWithLimitsAsync(msiResp, partPath, MaxMsiSizeBytes, ct).ConfigureAwait(false);

                if (!VerifyFileSha256(partPath, expectedSha))
                {
                    try { File.Delete(partPath); } catch { }
                    return new UpdateCheckOutcome(UpdateCheckStatus.Failed, currentVersion, remoteVersion, ErrorMessage: "ダウンロードした MSI の SHA-256 検証に失敗しました");
                }
                File.Move(partPath, targetMsiPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            }
        }

        // 旧バージョンの MSI キャッシュを掃除
        CleanupOldMsiFiles(updatesDirFull, keepFileName: msiAsset.Name);

        lock (_gate)
        {
            _readyVersion = remoteVersion;
            _readyMsiPath = targetMsiPath;
            _readyExpectedSha256 = expectedSha;
        }
        _log?.Info($"更新 MSI のダウンロードと SHA-256 検証が完了しました: v{remoteVersion} ({targetMsiPath})");
        return new UpdateCheckOutcome(UpdateCheckStatus.ReadyToInstall, currentVersion, remoteVersion, targetMsiPath);
    }

    public (bool Ok, string? InstallerPath, string? Error) PrepareReadyInstaller()
    {
        lock (_gate)
        {
            var path = _readyMsiPath;
            var sha = _readyExpectedSha256;
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha) || !File.Exists(path))
            {
                return (false, null, "準備済みの更新インストーラが見つかりません。もう一度「更新を確認」をお試しください。");
            }
            if (!VerifyFileSha256(path, sha))
            {
                return (false, null, "更新インストーラの整合性検証に失敗しました。もう一度ダウンロードしてください。");
            }
            return (true, path, null);
        }
    }

    private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(string initialUrl, bool isApi, CancellationToken ct)
    {
        var currentUrl = initialUrl;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            var allowed = isApi ? IsAllowedApiUrl(currentUrl) : IsAllowedDownloadUrl(currentUrl);
            if (!allowed)
            {
                throw new InvalidOperationException("許可ドメイン外への接続が検出されました");
            }

            var resp = await _http.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirectStatus(resp.StatusCode) && resp.Headers.Location is Uri loc)
            {
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(new Uri(currentUrl), loc);
                resp.Dispose();
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }
            return resp;
        }
        throw new InvalidOperationException("リダイレクト回数が上限を超えました");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadResponseStringWithLimitsAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        long total = 0;
        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(StreamReadTimeout);
            var read = await stream.ReadAsync(buf, readCts.Token).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidOperationException("応答サイズが上限を超えています");
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task WriteResponseFileWithLimitsAsync(HttpResponseMessage resp, string destinationPath, long maxBytes, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buf = new byte[65536];
        long total = 0;
        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(StreamReadTimeout);
            var read = await stream.ReadAsync(buf, readCts.Token).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidOperationException("MSI サイズが上限を超えています");
            await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Mutex 解放後に msiexec を直接起動し、Per-User MSI のサイレント上書き更新と自動再起動を実行する。
    /// </summary>
    public static bool LaunchMsiUpgradeAfterExit(string msiPath, FileLog? log = null, string? msiLogPath = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(msiPath) || !File.Exists(msiPath)) return false;
            var fullPath = Path.GetFullPath(msiPath);
            var msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            if (!File.Exists(msiexec)) msiexec = "msiexec.exe";

            var psi = new ProcessStartInfo
            {
                FileName = msiexec,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("/i");
            psi.ArgumentList.Add(fullPath);
            psi.ArgumentList.Add("/passive");
            psi.ArgumentList.Add("/norestart");
            if (!string.IsNullOrWhiteSpace(msiLogPath))
            {
                var logDir = Path.GetDirectoryName(msiLogPath);
                if (!string.IsNullOrEmpty(logDir)) Directory.CreateDirectory(logDir);
                psi.ArgumentList.Add("/l*v");
                psi.ArgumentList.Add(Path.GetFullPath(msiLogPath));
            }
            psi.ArgumentList.Add("LAUNCHAPP=1");
            psi.ArgumentList.Add("LAUNCHARGS=--background");
            using var _ = Process.Start(psi);
            log?.Info($"MSI 自動更新プロセスを起動しました: {fullPath}");
            return true;
        }
        catch (Exception ex)
        {
            log?.Error($"MSI 自動更新プロセスの起動に失敗しました: {ex.Message}", ex);
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }
        _disposeCts.Dispose();
        _http.Dispose();
    }
}
