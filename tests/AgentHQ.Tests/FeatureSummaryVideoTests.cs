using System.Net;
using System.Net.Http.Headers;
using AgentHQ.Infrastructure.Exchange;
using AgentHQ.Infrastructure.FeatureWriteups;
using AgentHQ.Infrastructure.Services;
using Xunit;

namespace AgentHQ.Tests;

public class FeatureSummaryVideoTests(FeatureSummaryFixture app) : IClassFixture<FeatureSummaryFixture>
{
    [Fact]
    public async Task Video_Lives_Outside_Image_And_BlobStore_And_Honours_Range()
    {
        var videos = app.Get<FeatureVideoStore>();
        var blobs = app.Get<BlobStore>();
        var (id, _) = await FeatureSummaryHarness.PublishSampleAsync(app, "Range clip", "A short demo.");
        var path = videos.FindExisting(id);
        Assert.NotNull(path);
        Assert.StartsWith(videos.Dir, path);
        Assert.Contains("feature-videos", path);
        Assert.DoesNotContain($"{Path.DirectorySeparatorChar}blobs{Path.DirectorySeparatorChar}", path);
        Assert.False(path!.StartsWith(blobs.Dir, StringComparison.Ordinal));
        Assert.True(File.Exists(path));

        var req = new HttpRequestMessage(HttpMethod.Get, $"/feature-videos/{id}");
        req.Headers.Range = new RangeHeaderValue(0, 1);
        var ranged = await app.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, ranged.StatusCode);
        var body = await ranged.Content.ReadAsByteArrayAsync();
        Assert.Equal(2, body.Length);
    }

    [Fact]
    public void Cap_Is_512_MiB_Not_Exchange_Blob_Cap()
    {
        var videos = app.Get<FeatureVideoStore>();
        Assert.Equal(FeatureWriteupOptions.DefaultMaxVideoBytes, videos.MaxBytes);
        Assert.True(videos.MaxBytes > 52_428_800);
        var svc = app.Get<FeatureWriteupService>();
        Assert.Equal(512L * 1024 * 1024, svc.Options.MaxVideoBytes);
    }
}
