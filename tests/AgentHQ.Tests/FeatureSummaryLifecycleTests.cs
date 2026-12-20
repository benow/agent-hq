using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummaryLifecycleTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task Recorded_Only_Is_Hidden_Until_Publish_Notify()
    {
        var recorded = await app.Client.PostAsync("/api/feature-writeups",
            new StringContent(JsonSerializer.Serialize(new { title = "Hidden until publish", body = "Not on the page yet." }),
                Encoding.UTF8, "application/json"));
        recorded.EnsureSuccessStatusCode();
        using var rec = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var id = rec.RootElement.GetProperty("id").GetString()!;

        var hiddenPage = await app.Client.GetStringAsync("/summary?from=2020-01-01&to=2099-01-01");
        Assert.DoesNotContain("Hidden until publish", hiddenPage);
        var unseenBefore = await app.Client.GetFromJsonAsync<JsonElement>("/api/feature-writeups/unseen");
        Assert.DoesNotContain("Hidden until publish", unseenBefore.GetRawText());

        var upload = new ByteArrayContent(new byte[] { 9, 8, 7, 6 });
        upload.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        (await app.Client.PostAsync($"/api/feature-writeups/{id}/video", upload)).EnsureSuccessStatusCode();

        var published = await app.Client.PostAsync($"/api/feature-writeups/{id}/publish", new StringContent(""));
        published.EnsureSuccessStatusCode();
        using var pub = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
        Assert.True(pub.RootElement.GetProperty("notifiedAt").GetInt64() > 0);
        var link = pub.RootElement.GetProperty("link").GetString();
        Assert.Contains("/summary?from=", link);
        Assert.Contains("&to=", link);

        var page = await app.Client.GetStringAsync("/summary?from=2020-01-01&to=2099-01-01");
        Assert.Contains("Hidden until publish", page);
        var unseenAfter = await app.Client.GetFromJsonAsync<JsonElement>("/api/feature-writeups/unseen");
        Assert.Contains("Hidden until publish", unseenAfter.GetRawText());
        Assert.True(unseenAfter.GetProperty("unseenCount").GetInt32() >= 1);
    }
}
