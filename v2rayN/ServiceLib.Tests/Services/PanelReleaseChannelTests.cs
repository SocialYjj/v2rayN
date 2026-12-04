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
}
