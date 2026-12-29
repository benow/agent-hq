using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentHQ.Api.Mcp;
using AgentHQ.Core.Auth;
using AgentHQ.Infrastructure.Services;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Reader role over streamable-HTTP MCP (not direct C# tool calls): allow of
/// get_overview / get_build_status, refuse of writes, tools/list shape, agent
/// catalog unchanged, CHECK accepts reader, REST stays closed.
/// </summary>
public sealed class ReaderMcpFixture : AgentHQApp
{
    public ReaderMcpFixture() => StartWatchers = false;
}

public class ReaderMcpTests(ReaderMcpFixture app) : IClassFixture<ReaderMcpFixture>
{
    private const string LanIp = "192.168.0.71";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private HttpClient AsLan(string? token = null)
    {
        var handler = app.Host.GetTestServer().CreateHandler(
            ctx => ctx.Connection.RemoteIpAddress = IPAddress.Parse(LanIp));
        var client = new HttpClient(handler) { BaseAddress = app.Client.BaseAddress };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(HttpResponseMessage Resp, JsonElement Body)> McpAsync(
        HttpClient client, string? session, object body)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        msg.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        if (session is not null) msg.Headers.Add("Mcp-Session-Id", session);
        var resp = await client.SendAsync(msg);
        var text = await resp.Content.ReadAsStringAsync();
        JsonElement doc;
        if (text.TrimStart().StartsWith("event:") || text.Contains("\nevent:") || text.TrimStart().StartsWith("data:"))
        {
            var data = text.Split('\n').First(l => l.TrimStart().StartsWith("data:"));
            doc = JsonDocument.Parse(data.TrimStart()[5..].Trim()).RootElement.Clone();
        }
        else if (string.IsNullOrWhiteSpace(text))
            doc = JsonDocument.Parse("{}").RootElement.Clone();
        else
            doc = JsonDocument.Parse(text).RootElement.Clone();
        return (resp, doc);
    }

    private async Task<(HttpClient Client, string Session)> InitializeAsync(string token)
    {
        var client = AsLan(token);
        var (initResp, init) = await McpAsync(client, null, new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = "2025-03-26", capabilities = new { },
                clientInfo = new { name = "reader-probe", version = "1.0" } }
        });
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        Assert.True(init.TryGetProperty("result", out _), init.ToString());
        var session = initResp.Headers.TryGetValues("Mcp-Session-Id", out var sids) ? sids.First() : "";
        await McpAsync(client, session, new { jsonrpc = "2.0", method = "notifications/initialized" });
        return (client, session);
    }

    private async Task<string> EnsureAndLoginAsync(string username, string password, string role)
    {
        var identities = app.Get<IdentityService>();
        if (!(await identities.ListIdentitiesAsync()).Any(i => i.Username == username))
            await identities.CreateIdentityAsync(username, password, role);
        using var loginClient = AsLan();
        var login = await loginClient.PostAsJsonAsync("/auth/login",
            new { username, password, grant = "token" });
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("token").GetString()!;
    }

    private static HashSet<string> ToolNames(JsonElement listBody)
    {
        var tools = listBody.GetProperty("result").GetProperty("tools");
        return tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
    }

    private static bool CallFailed(JsonElement body)
    {
        if (body.TryGetProperty("error", out _)) return true;
        if (!body.TryGetProperty("result", out var result)) return true;
        if (result.TryGetProperty("isError", out var err) && err.ValueKind == JsonValueKind.True) return true;
        if (result.TryGetProperty("content", out var content) && content.GetArrayLength() > 0)
        {
            var text = content[0].TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            if (text.Contains("reader role cannot call", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    [Fact]
    public async Task Check_Accepts_Reader_Identity()
    {
        var identities = app.Get<IdentityService>();
        var row = await identities.CreateIdentityAsync("reader-check", "reader-check-pass", AuthRoles.Reader);
        Assert.Equal(AuthRoles.Reader, row.Role);
        Assert.Contains(await identities.ListIdentitiesAsync(),
            i => i.Username == "reader-check" && i.Role == AuthRoles.Reader);
    }

    [Fact]
    public async Task Reader_Rest_Overview_Is_Forbidden()
    {
        var token = await EnsureAndLoginAsync("reader-rest", "reader-rest-pass", AuthRoles.Reader);
        using var client = AsLan(token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/plans")).StatusCode);
    }

    [Fact]
    public async Task Reader_Allow_Overview_And_Build_Status()
    {
        var token = await EnsureAndLoginAsync("reader-allow", "reader-allow-pass", AuthRoles.Reader);
        var (client, session) = await InitializeAsync(token);
        using (client)
        {
            var (overviewResp, overview) = await McpAsync(client, session, new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "get_overview", arguments = new { } }
            });
            Assert.Equal(HttpStatusCode.OK, overviewResp.StatusCode);
            Assert.False(CallFailed(overview), overview.ToString());
            Assert.True(overview.TryGetProperty("result", out _), overview.ToString());

            var (buildResp, build) = await McpAsync(client, session, new
            {
                jsonrpc = "2.0", id = 3, method = "tools/call",
                @params = new { name = "get_build_status", arguments = new { } }
            });
            Assert.Equal(HttpStatusCode.OK, buildResp.StatusCode);
            Assert.False(CallFailed(build), build.ToString());

            // fleet-health slice 1: the reader can see the latest half-hour report (here:
            // no report yet, which must read as unknown, never healthy).
            var (fleetResp, fleet) = await McpAsync(client, session, new
            {
                jsonrpc = "2.0", id = 31, method = "tools/call",
                @params = new { name = "get_fleet_health", arguments = new { } }
            });
            Assert.Equal(HttpStatusCode.OK, fleetResp.StatusCode);
            Assert.False(CallFailed(fleet), fleet.ToString());
            var fleetText = fleet.GetProperty("result").GetProperty("content")[0]
                .GetProperty("text").GetString()!;
            Assert.Contains("\"state\":\"unknown\"", fleetText.Replace(" ", ""));

            // plan-report-metadata R7: the reader role can call the read-only daily digest,
            // and it carries the linked completion write-up evidence inline (absolute URLs).
            var (repoId, _) = await app.NewRepoAsync();
            var submitResp = await app.Client.PostAsJsonAsync("/plans", new
            {
                repo = repoId, name = "reader digest evidence",
                markdown = AgentHQApp.PlanMarkdown("reader evidence")
            });
            submitResp.EnsureSuccessStatusCode();
            var planId = (await submitResp.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("id").GetString()!;
            var moved = await app.Client.PostAsJsonAsync($"/plans/{planId}/commands",
                new { command = "start", note = "", by = "andy" });
            moved.EnsureSuccessStatusCode();
            var writeups = app.Get<FeatureWriteupService>();
            var origin = writeups.Options.PublicOrigin.TrimEnd('/');
            var recorded = await writeups.RecordAsync("Reader evidence title", "Reader can see this.",
                "andy", planId: planId, howToView: "Open the video");
            await writeups.AttachVideoAsync(recorded.Id,
                new MemoryStream(new byte[] { 0, 1, 2, 3 }), "video/mp4");
            var (published, _) = await writeups.PublishAsync(recorded.Id);

            var now = DateTimeOffset.UtcNow;
            var (digestResp, digest) = await McpAsync(client, session, new
            {
                jsonrpc = "2.0", id = 4, method = "tools/call",
                @params = new
                {
                    name = "get_daily_digest",
                    arguments = new
                    {
                        since = now.AddHours(-1).ToString("O"),
                        until = now.AddHours(1).ToString("O")
                    }
                }
            });
            Assert.Equal(HttpStatusCode.OK, digestResp.StatusCode);
            Assert.False(CallFailed(digest), digest.ToString());
            var digestText = digest.GetProperty("result").GetProperty("content")[0]
                .GetProperty("text").GetString()!;
            Assert.Contains("\"items\"", digestText);
            using var digestDoc = JsonDocument.Parse(digestText);
            var item = digestDoc.RootElement.GetProperty("items").EnumerateArray()
                .First(i => i.GetProperty("planId").GetString() == planId);
            var linked = item.GetProperty("writeups").EnumerateArray().Single();
            Assert.Equal(recorded.Id, linked.GetProperty("id").GetString());
            Assert.Equal("Open the video", linked.GetProperty("howToView").GetString());
            Assert.Equal($"{origin}/feature-videos/{recorded.Id}", linked.GetProperty("videoUrl").GetString());
            Assert.Equal($"{origin}/summary/{recorded.Id}", linked.GetProperty("summaryUrl").GetString());
            // Read-only: the reader's digest call did not mark the write-up seen or edit it.
            Assert.Equal(published.PublishedAt, (await writeups.GetAsync(recorded.Id))!.PublishedAt);
            Assert.Contains(await writeups.ListUnseenAsync("andy"), v => v.Id == recorded.Id);
        }
    }

    [Fact]
    public async Task Reader_Refuse_Writes_And_ToolsList_Omits_Them()
    {
        var token = await EnsureAndLoginAsync("reader-refuse", "reader-refuse-pass", AuthRoles.Reader);
        var (client, session) = await InitializeAsync(token);
        using (client)
        {
            var (listResp, list) = await McpAsync(client, session, new
            {
                jsonrpc = "2.0", id = 4, method = "tools/list",
                @params = new { }
            });
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            var names = ToolNames(list);
            foreach (var allowed in ReaderMcpCatalog.ReadTools)
                Assert.Contains(allowed, names);
            foreach (var refused in ReaderMcpCatalog.RefusedTools)
                Assert.DoesNotContain(refused, names);
            Assert.Equal(ReaderMcpCatalog.ReadTools.Count, names.Count);

            foreach (var write in new[] { "update_plan_status", "submit_plan" })
            {
                var (_, body) = await McpAsync(client, session, new
                {
                    jsonrpc = "2.0", id = 5, method = "tools/call",
                    @params = new
                    {
                        name = write,
                        arguments = new
                        {
                            planId = "no-such", status = "implementing", sessionId = "",
                            by = "", note = "", repo = "", name = "x", markdown = "x"
                        }
                    }
                });
                Assert.True(CallFailed(body), $"{write} was not refused: {body}");
            }
        }
    }

    [Fact]
    public async Task Agent_ToolsList_Still_Includes_Writes()
    {
        var token = await EnsureAndLoginAsync("agent-catalog", "agent-catalog-pass", AuthRoles.Agent);
        var (client, session) = await InitializeAsync(token);
        using (client)
        {
            var (listResp, list) = await McpAsync(client, session, new
            {
                jsonrpc = "2.0", id = 6, method = "tools/list",
                @params = new { }
            });
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            var names = ToolNames(list);
            Assert.Contains("submit_plan", names);
            Assert.Contains("update_plan_status", names);
            Assert.Contains("update_plan", names);
            Assert.Contains("get_overview", names);
        }
    }
}
