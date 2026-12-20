using System.Net;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummaryPageTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task Item_Shows_Description_And_Embedded_Video()
    {
        var (id, _) = await FeatureSummaryHarness.PublishSampleAsync(app,
            "Phone digest",
            "Andy can open one link and see what landed.");
        var page = await app.Client.GetAsync("/summary?from=2020-01-01&to=2099-01-01");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Andy can open one link and see what landed.", html);
        Assert.Contains("<video playsinline", html);
        Assert.Contains($"src=\"/feature-videos/{id}\"", html);
        Assert.DoesNotContain("## Steps", html);
        Assert.DoesNotContain("plan-table", html);
        Assert.DoesNotContain("Build panel", html);
        Assert.DoesNotContain("session transcript", html);
    }
}
