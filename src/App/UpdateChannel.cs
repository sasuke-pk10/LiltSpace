namespace LiltSpace.App;

public enum UpdateApplyMode
{
    /// <summary>アプリを終了してからインストーラを起動する（MSI 版）。</summary>
    InstallerAfterExit,

    /// <summary>動いたまま更新を始め、インストール時に Windows がアプリを終了させる（Store 版）。</summary>
    InPlace,
}

public enum UpdateInstallStatus
{
    Completed,
    Canceled,
    Failed,
}

public sealed record UpdateInstallOutcome(UpdateInstallStatus Status, string? ErrorMessage = null);

/// <summary>
/// 更新の確認と適用の手段。MSI 版は GitHub Releases、Store 版は Microsoft Store を使う。
/// 完了通知はどのスレッドから呼ばれてもよい（受け手が UI スレッドへ戻す）。
/// </summary>
public interface IAppUpdateChannel
{
    /// <summary>起動後や定期的に、裏で確認してよいか。</summary>
    bool AllowsBackgroundChecks { get; }

    /// <summary>手動でも確認できない理由。確認できるなら null。</summary>
    string? ManualCheckUnavailableMessage { get; }

    UpdateApplyMode ApplyMode { get; }

    /// <summary>
    /// 確認を始める。確認の実行中にもう一度呼ばれたら、新しい確認は始めず、実行中の確認の完了通知だけが届く
    /// （通知の manual は実装によって途中の手動確認を含んだり含まなかったりするので、手動で押されたかの合算は呼び出し側が行う）。
    /// </summary>
    void Check(bool manual, Action<UpdateCheckOutcome, bool> onCompleted);

    /// <summary><see cref="UpdateApplyMode.InstallerAfterExit"/> のとき、終了後に起動するインストーラを用意する。</summary>
    (bool Ok, string? InstallerPath, string? Error) PrepareInstallerForExit();

    /// <summary><see cref="UpdateApplyMode.InPlace"/> のとき、更新を始める。インストールが進めばこのプロセスは終了させられ、戻ってこない。</summary>
    void InstallInPlace(Action<UpdateInstallOutcome> onCompleted);
}

/// <summary>GitHub Releases の MSI で更新する。MSI で導入した版だけが裏で確認・ダウンロードする。</summary>
public sealed class GitHubUpdateChannel : IAppUpdateChannel
{
    public const string PortableMessage =
        "ポータブル版では自動 MSI 更新を行いません。GitHub Releases から最新版または MSI インストーラを取得してください。";

    private readonly GitHubReleaseUpdater? _updater;
    private readonly bool _installed;
    private readonly string _currentVersion;
    private readonly Func<string> _repo;

    public GitHubUpdateChannel(GitHubReleaseUpdater? updater, bool installed, string currentVersion, Func<string> repo)
    {
        _updater = updater;
        _installed = installed;
        _currentVersion = currentVersion;
        _repo = repo;
    }

    public bool AllowsBackgroundChecks => _installed && _updater is not null;

    public string? ManualCheckUnavailableMessage => AllowsBackgroundChecks ? null : PortableMessage;

    public UpdateApplyMode ApplyMode => UpdateApplyMode.InstallerAfterExit;

    public void Check(bool manual, Action<UpdateCheckOutcome, bool> onCompleted)
    {
        if (!AllowsBackgroundChecks) return;
        _updater!.CheckInBackground(_repo(), _currentVersion, manual, onCompleted);
    }

    public (bool Ok, string? InstallerPath, string? Error) PrepareInstallerForExit() =>
        _updater is null ? (false, null, "更新インストーラがありません") : _updater.PrepareReadyInstaller();

    public void InstallInPlace(Action<UpdateInstallOutcome> onCompleted) =>
        onCompleted(new UpdateInstallOutcome(UpdateInstallStatus.Failed, "この版はアプリを終了してから更新します"));
}
