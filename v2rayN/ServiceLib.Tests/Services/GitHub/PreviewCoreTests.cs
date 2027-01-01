using System.IO.Compression;
using System.Net.Http;
using ServiceLib.Services.GitHub;

namespace ServiceLib.Tests.Services.GitHub;

public class PreviewCoreTests
{
    private const string AlphaBase = "https://github.com/MetaCubeX/mihomo/releases/download/Prerelease-Alpha/";
    private const string AlphaName = "mihomo-windows-amd64-v1-alpha-65f9593.zip";

    [Test]
    public async Task BothChannelsAreOptInAndUseDifferentVersionSchemes()
    {
        foreach (var core in new[] { ECoreType.mihomo, ECoreType.sing_box })
        {
            await CoreInfoManager.Instance.GetCheckPreRelease(core, true).Should().BeTrue();
            await CoreInfoManager.Instance.GetCheckPreRelease(core, false).Should().BeFalse();
        }
        var banner = "Mihomo Meta alpha-65f9593 windows amd64 with go1.26.12";
        var installed = CoreReleaseVersion.ReadInstalled(ECoreType.mihomo, banner);
        await installed.Should().BeEqualTo("alpha-65f9593");
        await CoreReleaseVersion.NeedsUpdate(ECoreType.mihomo, installed, "alpha-65f9593").Should().BeFalse();
        await CoreReleaseVersion.NeedsUpdate(ECoreType.mihomo, installed, "alpha-1234567").Should().BeTrue();
        await CoreReleaseVersion.NeedsUpdate(ECoreType.mihomo, installed, "v1.19.36").Should().BeTrue();
        await CoreReleaseVersion.ReadInstalled(ECoreType.mihomo, "Mihomo Meta v1.19.36 windows amd64 with go1.26.12")
            .Should().BeEqualTo("v1.19.36");
        await CoreReleaseVersion.NeedsUpdate(ECoreType.mihomo, "v1.19.36", "alpha-65f9593").Should().BeTrue();
        var beta = CoreReleaseVersion.ReadInstalled(ECoreType.sing_box, "sing-box version 1.15.0-beta.8\nEnvironment: go1.27.5");
        await beta.Should().BeEqualTo("1.15.0-beta.8");
        await CoreReleaseVersion.NeedsUpdate(ECoreType.sing_box, beta, "v1.15.0-beta.10").Should().BeTrue();
        await CoreReleaseVersion.NeedsUpdate(ECoreType.sing_box, beta, "v1.15.0-beta.7").Should().BeFalse();
        await CoreReleaseVersion.NeedsUpdate(ECoreType.sing_box, beta, "v1.14.13").Should().BeTrue();
        await CoreReleaseVersion.NeedsUpdate(ECoreType.sing_box, "1.15.0", "v1.15.0-beta.8").Should().BeTrue();
        await CoreReleaseVersion.NeedsUpdate(ECoreType.Xray, "26.12.31", "v26.12.22").Should().BeFalse();
    }

    [Test]
    public async Task AlphaRequiresAnExactPlatformAssetAndItsTrustedUrlAndHash()
    {
        var info = CoreInfoManager.Instance.GetCoreInfo(ECoreType.mihomo)!;
        var archive = Path.GetTempFileName();
        try
        {
            var digest = Convert.ToHexStringLower(SHA256.HashData([]));
            var asset = new GitHubReleaseAsset
            {
                Name = AlphaName, State = "uploaded", BrowserDownloadUrl = AlphaBase + AlphaName, Digest = $"sha256:{digest}",
            };
            var release = new GitHubRelease
            {
                TagName = "Prerelease-Alpha", Prerelease = true, Assets = [asset],
            };
            var update = GitHubReleaseSelector.SelectMihomoAlpha(release, info.DownloadUrlWin64!)!;
            await update.Version.Should().BeEqualTo("alpha-65f9593");
            await update.Url.Should().BeEqualTo(AlphaBase + AlphaName);
            await update.VerifyArchiveAsync(archive, CancellationToken.None);
            await File.WriteAllTextAsync(archive, "different asset");
            await Assert.ThrowsAsync<InvalidDataException>(() => update.VerifyArchiveAsync(archive, CancellationToken.None));
            await GitHubReleaseSelector.SelectMihomoAlpha(release, info.DownloadUrlWinArm64!).Should().BeNull();
            asset.BrowserDownloadUrl = "https://other.invalid/" + AlphaName;
            await GitHubReleaseSelector.SelectMihomoAlpha(release, info.DownloadUrlWin64!).Should().BeNull();
            asset.Name = "mihomo-windows-arm64-alpha-65f9593.zip";
            asset.BrowserDownloadUrl = AlphaBase + asset.Name;
            await GitHubReleaseSelector.SelectMihomoAlpha(release, info.DownloadUrlWinArm64!)!.Version.Should().BeEqualTo("alpha-65f9593");
            asset.Digest = null;
            await GitHubReleaseSelector.SelectMihomoAlpha(release, info.DownloadUrlWinArm64!).Should().BeNull();
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Test]
    public async Task AlphaCheckUsesRollingReleaseInsteadOfSemverTags()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
        var core = CoreInfoManager.Instance.GetCoreInfo(ECoreType.mihomo)!;
        using var handler = new ReleaseHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url != "https://api.github.com/repos/MetaCubeX/mihomo/releases/tags/Prerelease-Alpha")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var releaseJson = $$"""
                {"tag_name":"Prerelease-Alpha","prerelease":true,"assets":[
                  {"name":"{{AlphaName}}","state":"uploaded","digest":"sha256:{{new string('a', 64)}}","browser_download_url":"{{AlphaBase + AlphaName}}"}]}
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson) };
        });
        using var downloader = new DownloadService { Handler = handler };
        var alpha = await new GitHubReleaseSource(downloader).GetMihomoAlpha(core, core.DownloadUrlWin64!, CancellationToken.None);
        await alpha!.Version.Should().BeEqualTo("alpha-65f9593");
        await alpha.Url.Should().BeEqualTo(AlphaBase + AlphaName);
    }

    [Test]
    public async Task SingBoxPreviewSkipsNewerStableAndDraftReleases()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
        var core = CoreInfoManager.Instance.GetCoreInfo(ECoreType.sing_box)!;
        using var handler = new ReleaseHandler(request =>
        {
            var text = request.RequestUri!.AbsoluteUri == core.GitInfoRefsUrl ? "0000" : """
                [{"tag_name":"v1.16.0","prerelease":false},
                 {"tag_name":"v1.16.0-alpha.1","prerelease":true,"draft":true},
                 {"tag_name":"v1.15.0-beta.7","prerelease":true},
                 {"tag_name":"v1.15.0-beta.10","prerelease":true}]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) };
        });
        using var downloader = new DownloadService { Handler = handler };
        var source = new GitHubReleaseSource(downloader);
        var tag = await source.GetLatestTag(core, true);
        await tag.Should().BeEqualTo("v1.15.0-beta.10");
        await string.Format(core.DownloadUrlWin64!, tag, tag!.RemovePrefix("v")).Should().BeEqualTo(
            "https://github.com/SagerNet/sing-box/releases/download/v1.15.0-beta.10/sing-box-1.15.0-beta.10-windows-amd64.zip");
    }

    [Test]
    public async Task InvalidWindowsArchiveLeavesTheInstalledCoreUntouched()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var archive = Path.Combine(directory.FullName, "package.zip");
            var exe = Path.Combine(directory.FullName, "sing-box.exe");
            await File.WriteAllTextAsync(exe, "previous");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                zip.CreateEntry("unrelated.exe");
            }
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                WindowsCorePackage.InstallAsync(ECoreType.sing_box, archive, directory.FullName, null));
            await File.ReadAllText(exe).Should().BeEqualTo("previous");
            await File.Exists(Path.Combine(directory.FullName, "unrelated.exe")).Should().BeFalse();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task LockedWindowsExecutableRollsBackItsAlreadyReplacedLibrary()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var archive = Path.Combine(directory.FullName, "package.zip");
            var bin = directory.CreateSubdirectory("bin");
            var exe = Path.Combine(bin.FullName, "sing-box.exe");
            var dll = Path.Combine(bin.FullName, "wintun.dll");
            await File.WriteAllTextAsync(exe, "original core");
            await File.WriteAllTextAsync(dll, "original library");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                // The current Windows host is a native PE of the right architecture. No executable is launched.
                zip.CreateEntryFromFile(Environment.ProcessPath!, "sing-box.exe");
                zip.CreateEntryFromFile(Environment.ProcessPath!, "wintun.dll");
            }
            using (File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    WindowsCorePackage.InstallAsync(ECoreType.sing_box, archive, bin.FullName, null));
            }
            await File.ReadAllText(exe).Should().BeEqualTo("original core");
            await File.ReadAllText(dll).Should().BeEqualTo("original library");
            await directory.GetFiles("*.previous").Length.Should().BeEqualTo(0);
            await bin.GetDirectories(".upgrade-*").Length.Should().BeEqualTo(0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class ReleaseHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }
}
