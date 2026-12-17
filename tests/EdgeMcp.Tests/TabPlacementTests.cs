using System.Text.Json;
using EdgeMcp.Core.Browser;

namespace EdgeMcp.Tests;

public sealed class TabPlacementTests
{
    [Theory]
    [InlineData(true, false, "{\"url\":\"https://a.test/\",\"newWindow\":true,\"background\":true}")]
    [InlineData(true, true, "{\"url\":\"https://a.test/\",\"newWindow\":true,\"background\":true}")]
    [InlineData(false, true, "{\"url\":\"https://a.test/\",\"background\":false}")]
    [InlineData(false, false, "{\"url\":\"https://a.test/\",\"background\":true}")]
    [InlineData(null, true, "{\"url\":\"https://a.test/\",\"background\":true}")]
    public void HeadlessTabsGetTheirOwnWindow_OtherBrowsersKeepBackgroundTabs(bool? headless, bool front, string expected) =>
        Assert.Equal(expected, JsonSerializer.Serialize(OwnBrowser.NewTab("https://a.test/", headless, front)));

    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData("own", null, null, true)]
    [InlineData("edge", null, null, false)]
    [InlineData(null, "ws://127.0.0.1:9222/devtools/browser/x", null, false)]
    [InlineData(null, null, "ws://127.0.0.1:9222/devtools/browser/x", false)]
    public void OnlyTheOwnSessionCountsAsOwn(string? browser, string? cdp, string? configured, bool expected) =>
        Assert.Equal(expected, BrowserEndpoints.IsOwn(browser, cdp, name => name == "EDGEMCP_CDP_ENDPOINT" ? configured : null));
}
