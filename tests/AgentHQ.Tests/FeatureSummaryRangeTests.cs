using System.Net;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummaryRangeTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task DateRange_Lists_Only_Inclusive_Regina_Days()
    {
        var store = app.Get<IFeatureWriteupStore>();
        var (early, _) = await FeatureSummaryHarness.PublishSampleAsync(app, "Early feature", "Landed before the window.");
        var (mid, _) = await FeatureSummaryHarness.PublishSampleAsync(app, "Mid feature", "Landed inside the window.");
        var (late, _) = await FeatureSummaryHarness.PublishSampleAsync(app, "Late feature", "Landed after the window.");

        await store.SetPublishedAsync(early, FeatureWriteupService.ReginaDateStartMs(new DateOnly(2026, 12, 1)) + 3_600_000);
        await store.SetPublishedAsync(mid, FeatureWriteupService.ReginaDateStartMs(new DateOnly(2026, 12, 10)) + 3_600_000);
        await store.SetPublishedAsync(late, FeatureWriteupService.ReginaDateStartMs(new DateOnly(2026, 12, 18)) + 3_600_000);

        var page = await app.Client.GetAsync("/summary?from=2026-12-09&to=2026-12-11");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Mid feature", html);
        Assert.DoesNotContain("Early feature", html);
        Assert.DoesNotContain("Late feature", html);
    }
}
