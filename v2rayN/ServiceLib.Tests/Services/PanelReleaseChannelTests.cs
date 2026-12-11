using System.Net;
using System.Text;
using ServiceLib.Services.GitHub;
using ServiceLib.Services.Panel;

namespace ServiceLib.Tests.Services;

public class PanelReleaseChannelTests
{
    [Test]
    public async Task SelectsPanelReleasesInVersionOrderWithoutTakingOfficialOrDraftTags()
    {
        GitHubRelease[] releases =
        [
            new() { TagName = "8.2.0" },
            new() { TagName = "8.0.2-panel.9" },
            new() { TagName = "8.1.0-panel.2", Draft = true },
            new() { TagName = "8.1.0-panel.1", Prerelease = true },
            new() { TagName = "8.0.2-panel.10" },
        ];

        await PanelReleaseChannel.FindLatestTag(releases, false).Should().BeEqualTo("8.0.2-panel.10");
        await PanelReleaseChannel.FindLatestTag(releases, true).Should().BeEqualTo("8.1.0-panel.1");
        await PanelReleaseChannel.FindLatestTag([releases[0]], false).Should().BeNull();
    }

    [Test]
    public async Task GetLatestPanelTagUsesLatestRedirectWithUserAgentBeforeApi()
    {
        var requests = new List<(string Url, string? UserAgent)>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            requests.Add((url, request.Headers.UserAgent.ToString()));
            if (url == "https://github.test/SocialYjj/v2rayN/releases/latest")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.test/SocialYjj/v2rayN/releases/tag/8.0.3-panel.8"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        using var downloadService = new DownloadService { Handler = handler };
        var source = new GitHubReleaseSource(downloadService);

        var tag = await source.GetLatestPanelTag(PanelCoreInfo(), preRelease: false);

        await tag.Should().BeEqualTo("8.0.3-panel.8");
        await requests.Count.Should().BeEqualTo(1);
        await string.IsNullOrWhiteSpace(requests[0].UserAgent).Should().BeFalse();
    }

    [Test]
    public async Task GetLatestPanelTagFallsBackToApiAndGitRefsWithUserAgent()
    {
        var requests = new List<(HttpMethod Method, string Url, string? UserAgent)>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            var ua = request.Headers.UserAgent.ToString();
            requests.Add((request.Method, url, ua));
            if (string.IsNullOrWhiteSpace(ua))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (url == "https://github.test/SocialYjj/v2rayN/releases/latest")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
            }
            if (url == "https://api.github.test/repos/SocialYjj/v2rayN/releases")
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (url == "https://github.test/SocialYjj/v2rayN.git/info/refs?service=git-upload-pack")
            {
                const string refsBody =
                    "0000" +
                    "0000aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa refs/tags/8.0.3\n" +
                    "0000bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb refs/tags/8.0.3-panel.7\n" +
                    "0000cccccccccccccccccccccccccccccccccccccccc refs/tags/8.0.3-panel.8\n" +
                    "0000dddddddddddddddddddddddddddddddddddddddd refs/tags/8.0.3-panel.9\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(refsBody, Encoding.UTF8, "text/plain"),
                };
            }
            if (request.Method == HttpMethod.Head && url == "https://github.test/SocialYjj/v2rayN/releases/tag/8.0.3-panel.9")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Head && url == "https://github.test/SocialYjj/v2rayN/releases/tag/8.0.3-panel.8")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var downloadService = new DownloadService { Handler = handler };
        var source = new GitHubReleaseSource(downloadService);

        var tag = await source.GetLatestPanelTag(PanelCoreInfo(), preRelease: false);

        await tag.Should().BeEqualTo("8.0.3-panel.8");
        await requests.All(item => !string.IsNullOrWhiteSpace(item.UserAgent)).Should().BeTrue();
        await requests.Any(item => item.Url == "https://api.github.test/repos/SocialYjj/v2rayN/releases").Should().BeTrue();
        await requests.Any(item => item.Method == HttpMethod.Head && item.Url.EndsWith("/tag/8.0.3-panel.8", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Test]
    public async Task GetLatestPanelTagUsesReleasesApiWhenRedirectDoesNotReturnPanelTag()
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (string.IsNullOrWhiteSpace(request.Headers.UserAgent.ToString()))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (url == "https://github.test/SocialYjj/v2rayN/releases/latest")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.test/SocialYjj/v2rayN/releases/tag/8.0.3"),
                };
            }
            if (url == "https://api.github.test/repos/SocialYjj/v2rayN/releases")
            {
                const string json = """[{"tag_name":"8.0.3-panel.7","draft":false,"prerelease":false},{"tag_name":"8.0.3-panel.8","draft":false,"prerelease":false}]""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var downloadService = new DownloadService { Handler = handler };
        var source = new GitHubReleaseSource(downloadService);

        var tag = await source.GetLatestPanelTag(PanelCoreInfo(), preRelease: false);

        await tag.Should().BeEqualTo("8.0.3-panel.8");
    }

    private static CoreInfo PanelCoreInfo() => new()
    {
        CoreType = ECoreType.v2rayN,
        Url = "https://github.test/SocialYjj/v2rayN/releases",
        ReleaseApiUrl = "https://api.github.test/repos/SocialYjj/v2rayN/releases",
        GitInfoRefsUrl = "https://github.test/SocialYjj/v2rayN.git/info/refs?service=git-upload-pack",
    };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
