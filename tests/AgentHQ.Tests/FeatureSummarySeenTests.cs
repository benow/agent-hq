using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummarySeenTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task Opening_Item_Marks_Seen_For_That_Account_Only()
    {
        await FeatureSummaryHarness.SeedAsync(app);
        var (id, _) = await FeatureSummaryHarness.PublishSampleAsync(app, "Seen once", "Open the item to clear New.");

        var andy = await FeatureSummaryHarness.LoginTokenAsync(app, "andy", "andy-pass-1");
        var pat = await FeatureSummaryHarness.LoginTokenAsync(app, "pat", "pat-pass-1", ip: "192.168.0.51");

        var list = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/summary?from=2020-01-01&to=2099-01-01",
            configure: FeatureSummaryHarness.Bearer(andy));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("New", await list.Content.ReadAsStringAsync());

        var unseenList = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/api/feature-writeups/unseen?username=andy",
            configure: FeatureSummaryHarness.Bearer(andy));
        var unseenJson = await unseenList.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(unseenJson.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == id);

        var opened = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, $"/summary/{id}",
            configure: FeatureSummaryHarness.Bearer(andy));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);

        var unseenAfter = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/api/feature-writeups/unseen?username=andy",
            configure: FeatureSummaryHarness.Bearer(andy));
        var afterJson = await unseenAfter.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(afterJson.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == id);

        var patUnseen = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/api/feature-writeups/unseen?username=pat",
            configure: FeatureSummaryHarness.Bearer(pat), ip: "192.168.0.51");
        var patJson = await patUnseen.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(patJson.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == id);
    }
}
