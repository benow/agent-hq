using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure.Services;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummaryRetentionTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task Missed_Sweep_Surfaces_Alarm_On_Health()
    {
        var svc = app.Get<FeatureWriteupService>();
        var stale = DateTimeOffset.UtcNow.AddDays(-8).ToUnixTimeMilliseconds();
        await svc.SetLastSweepAtAsync(stale);

        var health = await app.Client.GetFromJsonAsync<JsonElement>("/health");
        var videos = health.GetProperty("featureVideos");
        Assert.True(videos.GetProperty("alarm").GetBoolean());
        Assert.Equal("missed-sweep", videos.GetProperty("alarmReason").GetString());
        Assert.Equal(180, videos.GetProperty("retentionDays").GetInt32());
        Assert.Equal(20L * 1024 * 1024 * 1024, videos.GetProperty("maxDirBytes").GetInt64());
        Assert.Contains("feature-videos", videos.GetProperty("videoDir").GetString());
    }
}
