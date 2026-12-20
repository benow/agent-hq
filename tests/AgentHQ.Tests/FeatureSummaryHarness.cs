using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentHQ.Core.Auth;
using AgentHQ.Infrastructure.Services;
using Microsoft.AspNetCore.TestHost;

namespace AgentHQ.Tests;

/// <summary>Shared helpers for the feature-summary tests. Watchers stay off (inotify budget).</summary>
public class FeatureSummaryFixture : AgentHQApp
{
    public FeatureSummaryFixture() => StartWatchers = false;
}

internal static class FeatureSummaryHarness
{
    public const string LanIp = "192.168.0.50";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static async Task SeedAsync(AgentHQApp app)
    {
        var identities = app.Get<IdentityService>();
        if ((await identities.ListIdentitiesAsync()).Count > 0) return;
        await identities.CreateIdentityAsync("andy", "andy-pass-1", AuthRoles.Admin);
        await identities.CreateIdentityAsync("linda", "linda-pass-1", AuthRoles.Agent);
        await identities.CreateIdentityAsync("pat", "pat-pass-1", AuthRoles.Admin);
        await identities.CreateIdentityAsync("worker-bot", "worker-pass-1", AuthRoles.Worker);
        await identities.CreateIdentityAsync("ci-bot", "ci-pass-1", AuthRoles.Ci);
    }

    public static HttpClient AsRemote(AgentHQApp app, string ip = LanIp)
    {
        return new HttpClient(app.Host.GetTestServer().CreateHandler(
            ctx => ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip)))
        { BaseAddress = app.Client.BaseAddress };
    }

    public static async Task<HttpResponseMessage> LanAsync(AgentHQApp app, HttpMethod method, string url,
        object? body = null, Action<HttpRequestMessage>? configure = null, string ip = LanIp)
    {
        var client = AsRemote(app, ip);
        var msg = new HttpRequestMessage(method, url);
        if (body is not null)
            msg.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        configure?.Invoke(msg);
        var resp = await client.SendAsync(msg);
        var text = await resp.Content.ReadAsStringAsync();
        resp.Content = new StringContent(text, Encoding.UTF8, resp.Content.Headers.ContentType?.MediaType ?? "application/json");
        return resp;
    }

    public static async Task<string> LoginTokenAsync(AgentHQApp app, string username, string password, string ip = LanIp)
    {
        var resp = await LanAsync(app, HttpMethod.Post, "/auth/login",
            new { username, password, grant = "token" }, ip: ip);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    public static Action<HttpRequestMessage> Bearer(string token) =>
        m => m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public static async Task<(string Id, string Link)> PublishSampleAsync(AgentHQApp app, string title, string body,
        byte[]? video = null)
    {
        var recorded = await app.Client.PostAsync("/api/feature-writeups",
            new StringContent(JsonSerializer.Serialize(new { title, body }, JsonOpts), Encoding.UTF8, "application/json"));
        recorded.EnsureSuccessStatusCode();
        using var rec = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var id = rec.RootElement.GetProperty("id").GetString()!;
        var bytes = video ?? new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 };
        var upload = new ByteArrayContent(bytes);
        upload.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        var uploaded = await app.Client.PostAsync($"/api/feature-writeups/{id}/video", upload);
        uploaded.EnsureSuccessStatusCode();
        var published = await app.Client.PostAsync($"/api/feature-writeups/{id}/publish", new StringContent(""));
        published.EnsureSuccessStatusCode();
        using var pub = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
        return (id, pub.RootElement.GetProperty("link").GetString()!);
    }
}
