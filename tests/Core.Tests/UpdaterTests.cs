using System.Net;
using System.Security.Cryptography;
using System.Text;
using LiltSpace.App;

namespace LiltSpace.Core.Tests;

public sealed class UpdaterTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    [Fact]
    public void Version_And_RepoSlug_Validation_Work_Correctly()
    {
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "v1.4.2"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "v1.5.0"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "v2.0.0"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "v1.5.0-rc.1"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "v1.4.1"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "v1.4.0"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("1.4.1", "invalid"));
        Assert.Equal("1.5.0", GitHubReleaseUpdater.NormalizeVersionLabel("v1.5.0-rc.1"));

        Assert.True(GitHubReleaseUpdater.IsValidRepoSlug("sasuke-pk10/LiltSpace"));
        Assert.True(GitHubReleaseUpdater.IsAllowedRepository("sasuke-pk10/LiltSpace"));
        Assert.False(GitHubReleaseUpdater.IsAllowedRepository("attacker/evil"));
        Assert.False(GitHubReleaseUpdater.IsValidRepoSlug("owner/.."));
        Assert.False(GitHubReleaseUpdater.IsValidRepoSlug("../evil"));
        Assert.False(GitHubReleaseUpdater.IsValidRepoSlug("owner/.hidden"));
        Assert.False(GitHubReleaseUpdater.IsValidRepoSlug("オーナー/repo"));

        Assert.True(GitHubReleaseUpdater.IsSafeMsiFileName("LiltSpace-v1.5.0-win-x64.msi"));
        Assert.False(GitHubReleaseUpdater.IsSafeMsiFileName("foo.msi:ads.msi"));
        Assert.False(GitHubReleaseUpdater.IsSafeMsiFileName("../evil.msi"));
        Assert.False(GitHubReleaseUpdater.IsSafeMsiFileName("bad name.msi"));
    }

    [Fact]
    public void DownloadUrl_Allowlist_Blocks_Http_And_Untrusted_Hosts()
    {
        Assert.True(GitHubReleaseUpdater.IsAllowedDownloadUrl("https://github.com/sasuke-pk10/LiltSpace/releases/download/v1.5.0/app.msi"));
        Assert.True(GitHubReleaseUpdater.IsAllowedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/123"));
        Assert.True(GitHubReleaseUpdater.IsAllowedDownloadUrl("https://release-assets.githubusercontent.com/file.msi"));

        Assert.False(GitHubReleaseUpdater.IsAllowedDownloadUrl("http://github.com/sasuke-pk10/LiltSpace/releases/download/v1.5.0/app.msi"));
        Assert.False(GitHubReleaseUpdater.IsAllowedDownloadUrl("https://github.com.evil.example/app.msi"));
        Assert.False(GitHubReleaseUpdater.IsAllowedDownloadUrl("https://evil.example/app.msi"));
        Assert.False(GitHubReleaseUpdater.IsAllowedDownloadUrl(""));
    }

    [Fact]
    public void ParseExpectedSha256_Handles_Standard_And_MultiLine_Sums()
    {
        var hex = new string('a', 64);
        var other = new string('b', 64);
        Assert.Equal(hex, GitHubReleaseUpdater.ParseExpectedSha256($"{hex}  LiltSpace-v1.5.0-win-x64.msi\n", "LiltSpace-v1.5.0-win-x64.msi"));
        Assert.Equal(hex, GitHubReleaseUpdater.ParseExpectedSha256($"{other}  LiltSpace.exe\n{hex} *LiltSpace-v1.5.0-win-x64.msi\n", "LiltSpace-v1.5.0-win-x64.msi"));
        Assert.Equal(hex, GitHubReleaseUpdater.ParseExpectedSha256(hex, "LiltSpace-v1.5.0-win-x64.msi"));
        // 1 行でも別ファイル名が明記されていれば不一致で拒否すること
        Assert.Null(GitHubReleaseUpdater.ParseExpectedSha256($"{hex}  LiltSpace.exe\n", "LiltSpace-v1.5.0-win-x64.msi"));
        Assert.Null(GitHubReleaseUpdater.ParseExpectedSha256("not-a-hash  LiltSpace-v1.5.0-win-x64.msi", "LiltSpace-v1.5.0-win-x64.msi"));
    }

    [Fact]
    public async Task CheckAndStageAsync_Downloads_Verifies_Sha256_And_Rejects_Tamper()
    {
        var dir = Path.Combine(Path.GetTempPath(), "LiltSpaceUpdaterTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var msiBytes = Encoding.UTF8.GetBytes("FAKE-MSI-PAYLOAD-V150");
            var goodSha = Convert.ToHexString(SHA256.HashData(msiBytes)).ToLowerInvariant();
            var msiName = "LiltSpace-v1.5.0-win-x64.msi";
            var releaseJson = $$"""
            {
              "tag_name": "v1.5.0",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "{{msiName}}",
                  "browser_download_url": "https://github.com/sasuke-pk10/LiltSpace/releases/download/v1.5.0/{{msiName}}",
                  "size": {{msiBytes.Length}}
                },
                {
                  "name": "{{msiName}}.sha256",
                  "browser_download_url": "https://github.com/sasuke-pk10/LiltSpace/releases/download/v1.5.0/{{msiName}}.sha256",
                  "size": 120
                }
              ]
            }
            """;

            using var okUpdater = new GitHubReleaseUpdater(dir, "1.4.1", handler: new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/releases/latest", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
                if (u.EndsWith(".sha256", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{goodSha}  {msiName}\n", Encoding.UTF8, "text/plain") };
                if (u.EndsWith(".msi", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(msiBytes) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var outcome = await okUpdater.CheckAndStageAsync("sasuke-pk10/LiltSpace", "1.4.1", CancellationToken.None);
            Assert.Equal(UpdateCheckStatus.ReadyToInstall, outcome.Status);
            Assert.Equal("1.5.0", outcome.RemoteVersion);
            Assert.NotNull(outcome.InstallerPath);
            Assert.True(File.Exists(outcome.InstallerPath));

            var (ok, path, err) = okUpdater.PrepareReadyInstaller();
            Assert.True(ok, err);
            Assert.Equal(outcome.InstallerPath, path);

            // 改ざんされた場合は PrepareReadyInstaller が拒否すること
            File.WriteAllBytes(outcome.InstallerPath!, Encoding.UTF8.GetBytes("TAMPERED"));
            var (okTamper, _, errTamper) = okUpdater.PrepareReadyInstaller();
            Assert.False(okTamper);
            Assert.False(string.IsNullOrWhiteSpace(errTamper));

            // ダウンロード時の SHA-256 不一致も拒否されること
            using var badUpdater = new GitHubReleaseUpdater(dir, "1.4.1", handler: new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/releases/latest", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
                if (u.EndsWith(".sha256", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{new string('0', 64)}  {msiName}\n", Encoding.UTF8, "text/plain") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(msiBytes) };
            }));

            var badOutcome = await badUpdater.CheckAndStageAsync("sasuke-pk10/LiltSpace", "1.4.1", CancellationToken.None);
            Assert.Equal(UpdateCheckStatus.Failed, badOutcome.Status);
            Assert.Contains("SHA-256", badOutcome.ErrorMessage);

            // 許可外ホストへのリダイレクトは接続前に拒否されること
            var touchedEvil = false;
            using var redirectUpdater = new GitHubReleaseUpdater(dir, "1.4.1", handler: new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.Contains("evil.example"))
                {
                    touchedEvil = true;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (u.EndsWith("/releases/latest", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
                if (u.EndsWith(".sha256", StringComparison.Ordinal))
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri("https://evil.example/evil.sha256");
                    return r;
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                redirectUpdater.CheckAndStageAsync("sasuke-pk10/LiltSpace", "1.4.1", CancellationToken.None));
            Assert.False(touchedEvil);

            // 公式外リポジトリ指定は拒否されること
            var unauth = await okUpdater.CheckAndStageAsync("attacker/evil", "1.4.1", CancellationToken.None);
            Assert.Equal(UpdateCheckStatus.Failed, unauth.Status);

            // 末尾セパレータ付き updatesDir でもパス検証が通ること
            using var trailingUpdater = new GitHubReleaseUpdater(dir + Path.DirectorySeparatorChar, "1.4.1", handler: new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/releases/latest", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
                if (u.EndsWith(".sha256", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{goodSha}  {msiName}\n", Encoding.UTF8, "text/plain") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(msiBytes) };
            }));
            var trailingOutcome = await trailingUpdater.CheckAndStageAsync("sasuke-pk10/LiltSpace", "1.4.1", CancellationToken.None);
            Assert.Equal(UpdateCheckStatus.ReadyToInstall, trailingOutcome.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
