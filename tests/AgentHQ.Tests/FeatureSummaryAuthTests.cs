using System.Net;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummaryAuthTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task NonLoopback_Anonymous_Summary_Is_Gated()
    {
        await FeatureSummaryHarness.SeedAsync(app);

        var html = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/summary", configure: m =>
            m.Headers.Accept.ParseAdd("text/html"));
        Assert.Equal(HttpStatusCode.Found, html.StatusCode);
        Assert.Equal("/login?next=" + Uri.EscapeDataString("/summary"), html.Headers.Location?.ToString());

        var json = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/summary", configure: m =>
            m.Headers.Accept.ParseAdd("application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, json.StatusCode);

        var media = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/feature-videos/00000000-0000-0000-0000-000000000001");
        Assert.Equal(HttpStatusCode.Unauthorized, media.StatusCode);
    }

    [Fact]
    public async Task SignedIn_Andy_Sees_Summary_Page_Not_Plan_Board()
    {
        await FeatureSummaryHarness.SeedAsync(app);
        var token = await FeatureSummaryHarness.LoginTokenAsync(app, "andy", "andy-pass-1");
        var page = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get,
            "/summary?from=2026-12-01&to=2026-12-19",
            configure: m =>
            {
                FeatureSummaryHarness.Bearer(token)(m);
                m.Headers.Accept.ParseAdd("text/html");
            });
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("data-feature-summary", html);
        Assert.Contains("What's new", html);
        Assert.DoesNotContain("id=\"plan-table\"", html);
        Assert.DoesNotContain("Build panel", html);
    }

    [Fact]
    public async Task Worker_Cannot_Open_Summary()
    {
        await FeatureSummaryHarness.SeedAsync(app);
        var token = await FeatureSummaryHarness.LoginTokenAsync(app, "worker-bot", "worker-pass-1");
        var page = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/summary?from=2026-12-01&to=2026-12-19",
            configure: FeatureSummaryHarness.Bearer(token));
        Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
    }
}
