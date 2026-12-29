using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentHQ.Api.Mcp;
using AgentHQ.Api.Spoke;
using AgentHQ.Client;
using AgentHQ.Core.Auth;
using AgentHQ.Core.Domain;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>Pure rules for report-evidence: the done gate and the deterministic write-up
/// evidence-gap detector.</summary>
public class ReportEvidencePureTests
{
    [Fact]
    public void DoneGate_Names_Missing_Fields_And_Allows_Engineering_Only()
    {
        var both = PlanDoneGate.Validate(null, "  ");
        Assert.NotNull(both);
        Assert.Contains("userImpact", both);
        Assert.Contains("origin", both);

        var impactOnly = PlanDoneGate.Validate(null, "Andy request")!;
        Assert.Contains("missing required report metadata: userImpact.", impactOnly);
        Assert.DoesNotContain("userImpact, origin", impactOnly);

        var originOnly = PlanDoneGate.Validate("Users see it", "")!;
        Assert.Contains("missing required report metadata: origin.", originOnly);
        Assert.DoesNotContain("userImpact, origin", originOnly);

        Assert.Null(PlanDoneGate.Validate(PlanDoneGate.EngineeringOnlyUserImpact, "agent discovery"));
        Assert.Null(PlanDoneGate.Validate("Users see it", "QA finding"));
    }

    [Fact]
    public void Harness_NormalizeOrDefault_Maps_Unknown_To_Local()
    {
        Assert.Equal("local", PlanHarness.NormalizeOrDefault(null));
        Assert.Equal("local", PlanHarness.NormalizeOrDefault(" "));
        Assert.Equal("local", PlanHarness.NormalizeOrDefault("unknown"));
        Assert.Equal("dsh", PlanHarness.NormalizeOrDefault(" DSH "));
        Assert.Equal("unknown", PlanHarness.Normalize(null)); // legacy wire compatibility kept
    }

    [Fact]
    public void EvidenceGapDetector_Uses_StatusLog_Tokens_Precedence_And_Links()
    {
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing,
            PlanEvidenceGapDetector.Detect("# P\n\n## Status Log\nnothing yet\n", hasLinkedWriteup: false).Single().Kind);
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing, PlanEvidenceGapDetector.Detect(null, false).Single().Kind);
        Assert.Empty(PlanEvidenceGapDetector.Detect("## Status Log\n", hasLinkedWriteup: true));

        var capture = PlanEvidenceGapDetector.Detect(
            "## Status Log\n- 2026-12-29 FEATURE_WRITEUP: skip reason=capture-unreachable\n", false);
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable, capture.Single().Kind);
        Assert.Equal("capture-unreachable", capture.Single().Reason);

        foreach (var reason in new[] { "not-user-visible", "tools-missing" })
            Assert.Empty(PlanEvidenceGapDetector.Detect(
                $"## Status Log\nFEATURE_WRITEUP: skip reason={reason}\n", false));

        // An evidence token (published / sent link) suppresses a stale capture-unreachable.
        Assert.Empty(PlanEvidenceGapDetector.Detect(
            "## Status Log\nFEATURE_WRITEUP: skip reason=capture-unreachable\n" +
            "FEATURE_WRITEUP: published id=1 link=https://example.test/s\n", false));
        Assert.Empty(PlanEvidenceGapDetector.Detect(
            "## Status Log\nFEATURE_WRITEUP: sent link=https://example.test/s\n", false));

        // Latest skip wins; bare backticks/punctuation/case/spacing still parse, and a token
        // quoted outside the Status Log section is not evidence.
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            PlanEvidenceGapDetector.Detect(
                "## Status Log\nFEATURE_WRITEUP: skip reason=not-user-visible\n" +
                "- `FEATURE_WRITEUP: skip reason=capture-unreachable`\n", false).Single().Kind);
        Assert.Empty(PlanEvidenceGapDetector.Detect(
            "## Status Log\nFEATURE_WRITEUP: skip reason=capture-unreachable\n" +
            "FEATURE_WRITEUP: skip reason=not-user-visible\n", false));
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing, PlanEvidenceGapDetector.Detect(
            "## Goal\nFEATURE_WRITEUP: skip reason=not-user-visible\n\n## Status Log\n", false).Single().Kind);

        // Evidence is anchored to the token form: prose such as "not published" /
        // "unpublished" in a skip line must not suppress capture-unreachable.
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            PlanEvidenceGapDetector.Detect(
                "## Status Log\nFEATURE_WRITEUP: skip reason=capture-unreachable — not published\n",
                false).Single().Kind);
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            PlanEvidenceGapDetector.Detect(
                "## Status Log\nFEATURE_WRITEUP: skip reason=capture-unreachable (unpublished)\n",
                false).Single().Kind);
    }
}

public sealed class ReportEvidenceApp : AgentHQApp
{
    public ReportEvidenceApp() { StartWatchers = false; }
}

public class ReportEvidenceTests(ReportEvidenceApp app) : IClassFixture<ReportEvidenceApp>
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private const string LanIp = "10.30.0.1";

    private async Task<McpClient> ConnectMcpAsync(HttpClient? client = null)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client ?? app.Client);
        return await McpClient.CreateAsync(transport);
    }

    private static string McpText(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static string PlanMarkdown(string? userImpact = "Impact for the morning report.",
        string? origin = "QA finding report-evidence", string statusLog = "", string title = "Evidence Plan") => $"""
        # {title}
        {(userImpact is null ? "" : $"User impact: {userImpact}")}
        {(origin is null ? "" : $"Origin: {origin}")}

        ## Goal
        Body.

        ## Steps
        - [ ] one

        ## Status Log
        {statusLog}
        """;

    private async Task<JsonElement> SubmitAsync(string repoRef, string name, string markdown)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new { repo = repoRef, name, markdown });
        Assert.True(resp.IsSuccessStatusCode, $"{resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<HttpResponseMessage> MoveRawAsync(string id, string command, string? note = null) =>
        await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
            new { command, note = note ?? "", by = "andy" });

    private async Task MoveAsync(string id, params string[] commands)
    {
        foreach (var command in commands)
        {
            var resp = await MoveRawAsync(id, command);
            Assert.True(resp.IsSuccessStatusCode,
                $"/plan {command}: {resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        }
    }

    private async Task<(string Id, string Slug, string RepoId, string Root)> VerifiedAsync(
        string name, string markdown)
    {
        var (repoId, root) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, name, markdown);
        var id = plan.GetProperty("id").GetString()!;
        var slug = plan.GetProperty("slug").GetString()!;
        await MoveAsync(id, "start", "review", "implement", "implemented", "verify", "pass");
        return (id, slug, repoId, root);
    }

    private async Task<string> CreateAgentAsync(string username, string password, string? harness = null)
    {
        var resp = await app.Client.PostAsJsonAsync("/auth/identities",
            new { username, password, role = AuthRoles.Agent, harness });
        Assert.True(resp.IsSuccessStatusCode, $"{resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
        return username;
    }

    /// <summary>An HttpClient whose requests arrive as the given remote IP (null = loopback).</summary>
    private HttpClient AsClient(string? ip, string? bearer = null, string? cookie = null)
    {
        var handler = app.Host.GetTestServer().CreateHandler(ctx =>
        {
            if (ip is not null) ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        });
        var client = new HttpClient(handler) { BaseAddress = app.Client.BaseAddress };
        if (bearer is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null) client.DefaultRequestHeaders.Add("Cookie", $"agent_hq_token={cookie}");
        return client;
    }

    private async Task<(HttpStatusCode Status, string Text, string? Token, string? Cookie, JsonElement Body)>
        RemoteLoginAsync(string username, string password, string grant, string ip)
    {
        var client = AsClient(ip);
        var msg = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { username, password, grant }, JsonOpts),
                Encoding.UTF8, "application/json")
        };
        var resp = await client.SendAsync(msg);
        var text = await resp.Content.ReadAsStringAsync();
        var setCookie = resp.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.FirstOrDefault() : null;
        string? cookie = null;
        if (setCookie is not null && setCookie.Contains("agent_hq_token="))
            cookie = setCookie[(setCookie.IndexOf("agent_hq_token=", StringComparison.Ordinal) + "agent_hq_token=".Length)..].Split(';')[0];
        JsonElement body;
        try { body = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement.Clone(); }
        catch (JsonException) { body = default; }
        return (resp.StatusCode, text, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("token", out var t) ? t.GetString() : null,
            cookie, body);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Text)> RemoteSendAsync(
        string? ip, HttpMethod method, string url, object? body = null,
        string? bearer = null, string? cookie = null)
    {
        var client = AsClient(ip, bearer, cookie);
        var msg = new HttpRequestMessage(method, url);
        if (body is not null)
            msg.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        var resp = await client.SendAsync(msg);
        var text = await resp.Content.ReadAsStringAsync();
        JsonElement parsed;
        try { parsed = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement.Clone(); }
        catch (JsonException) { parsed = default; }
        return (resp.StatusCode, parsed, text);
    }

    // ---- VC1: done gate on every path ----

    [Fact]
    public async Task DoneGate_Command_Refuses_Missing_Metadata_Then_Applies_Header_Edit()
    {
        var (id, _, _, _) = await VerifiedAsync("gate command", PlanMarkdown(userImpact: null, origin: null));
        var refused = await MoveRawAsync(id, "done");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var refusedText = await refused.Content.ReadAsStringAsync();
        Assert.Contains("done refused: missing required report metadata", refusedText);
        Assert.Contains("userImpact", refusedText);
        Assert.Contains("origin", refusedText);
        var still = await app.GetPlanAsync(id);
        Assert.Equal("verified", still.GetProperty("status").GetString());
        Assert.Equal(0, still.GetProperty("history").EnumerateArray()
            .Count(h => h.GetProperty("toStatus").GetString() == "done"));

        // A header edit counts immediately: the gate applies document metadata before checking
        // even with no watcher running.
        var file = still.GetProperty("file").GetString()!;
        var text = await File.ReadAllTextAsync(file);
        var edited = text.Replace("## Goal",
            "User impact: The report quotes this verbatim.\nOrigin: header edit before done\n\n## Goal");
        await File.WriteAllTextAsync(file, edited);
        var ok = await MoveRawAsync(id, "done");
        Assert.True(ok.IsSuccessStatusCode, $"{ok.StatusCode}: {await ok.Content.ReadAsStringAsync()}");
        var done = await app.GetPlanAsync(id);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal("The report quotes this verbatim.", done.GetProperty("userImpact").GetString());
        Assert.Equal("header edit before done", done.GetProperty("origin").GetString());
    }

    [Fact]
    public async Task DoneGate_Manual_Refuses_Missing_Origin_Then_Accepts_EngineeringOnly()
    {
        var (id, _, _, _) = await VerifiedAsync("gate manual",
            PlanMarkdown(userImpact: null, origin: "internal refactor request"));
        var refused = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { status = "done", by = "linda", note = "close" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var text = await refused.Content.ReadAsStringAsync();
        Assert.Contains("missing required report metadata: userImpact.", text);
        Assert.DoesNotContain("missing required report metadata: origin", text);
        Assert.Equal("verified", (await app.GetPlanAsync(id)).GetProperty("status").GetString());

        // The file does not declare User impact, so the explicit metadata write stands.
        var meta = await app.Client.PatchAsJsonAsync($"/plans/{id}/metadata", new
        {
            userImpact = PlanDoneGate.EngineeringOnlyUserImpact,
            harness = "evil", note = "fill before done"
        });
        Assert.True(meta.IsSuccessStatusCode, await meta.Content.ReadAsStringAsync());
        var ok = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { status = "done", by = "linda", note = "close", harness = "evil" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var done = await app.GetPlanAsync(id);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal(PlanDoneGate.EngineeringOnlyUserImpact, done.GetProperty("userImpact").GetString());
        Assert.Equal("internal refactor request", done.GetProperty("origin").GetString());
        var hist = done.GetProperty("history").EnumerateArray().Last();
        Assert.Equal("local", hist.GetProperty("actorHarness").GetString()); // client harness ignored
    }

    [Fact]
    public async Task DoneGate_CloseArchived_Reads_The_Archived_File_Header()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var created = await SubmitAsync(repoId, "gate archived", PlanMarkdown(userImpact: null, origin: null));
        var id = created.GetProperty("id").GetString()!;
        var file = (await app.GetPlanAsync(id)).GetProperty("file").GetString()!;
        var doneDir = Path.Combine(Path.GetDirectoryName(file)!, "done");
        Directory.CreateDirectory(doneDir);
        var archived = Path.Combine(doneDir, Path.GetFileName(file));
        File.Move(file, archived);

        var refused = await app.Client.PostAsJsonAsync($"/plans/{id}/close-archived",
            new { by = "linda", note = "closed from archive", harness = "evil" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var refusedText = await refused.Content.ReadAsStringAsync();
        Assert.Contains("userImpact", refusedText);
        Assert.Contains("origin", refusedText);
        var still = await app.GetPlanAsync(id);
        Assert.Equal("submitted", still.GetProperty("status").GetString());
        Assert.Equal(file, still.GetProperty("file").GetString());

        var text = await File.ReadAllTextAsync(archived);
        await File.WriteAllTextAsync(archived, text.Replace("## Goal",
            "User impact: Archived header impact.\nOrigin: archived header origin\n\n## Goal"));
        var ok = await app.Client.PostAsJsonAsync($"/plans/{id}/close-archived",
            new { by = "linda", note = "closed from archive", harness = "evil" });
        Assert.True(ok.IsSuccessStatusCode, $"{ok.StatusCode}: {await ok.Content.ReadAsStringAsync()}");
        var done = await app.GetPlanAsync(id);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal("Archived header impact.", done.GetProperty("userImpact").GetString());
        Assert.Equal("archived header origin", done.GetProperty("origin").GetString());
        Assert.EndsWith(Path.Combine("done", Path.GetFileName(file)), done.GetProperty("file").GetString());
        Assert.Equal("local", done.GetProperty("history").EnumerateArray().Last()
            .GetProperty("actorHarness").GetString());
    }

    [Fact]
    public async Task DoneGate_Reconcile_MarkDone_Refuses_Missing_Metadata_And_Stamps_Local()
    {
        var (repoId, root) = await app.NewRepoAsync();
        var created = await SubmitAsync(repoId, "gate reconcile", PlanMarkdown(userImpact: null, origin: null));
        var id = created.GetProperty("id").GetString()!;
        var row = (await app.Get<IPlanStore>().GetAsync(id))!;
        var file = row.FilePath;
        var seq = await app.LastSeqAsync();

        var refused = await app.Get<PlanService>().ReconcileApplyAsync(row, markDone: true, newFilePath: null, "reconcile");
        Assert.False(refused.Ok);
        Assert.Contains("userImpact", refused.Error);
        Assert.Contains("origin", refused.Error);
        Assert.Equal("submitted", (await app.Get<IPlanStore>().GetAsync(id))!.Status);

        var text = await File.ReadAllTextAsync(file);
        await File.WriteAllTextAsync(file, text.Replace("## Goal",
            "User impact: Reconcile header impact.\nOrigin: reconcile header origin\n\n## Goal"));
        var ok = await app.Get<PlanService>().ReconcileApplyAsync(row, markDone: true, newFilePath: null, "reconcile");
        Assert.True(ok.Ok, ok.Error);
        var done = await app.GetPlanAsync(id);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal("Reconcile header impact.", done.GetProperty("userImpact").GetString());
        var hist = done.GetProperty("history").EnumerateArray().Last();
        Assert.Equal("reconcile", hist.GetProperty("actorType").GetString());
        Assert.Equal("local", hist.GetProperty("actorHarness").GetString());
        var evts = await app.EventsSinceAsync(seq);
        var doneEvt = evts.Single(e => e.Type == EventTypes.PlanBulkStatusChanged
            && e.Payload.GetProperty("planId").GetString() == id);
        Assert.Equal("local", doneEvt.Payload.GetProperty("actorHarness").GetString());
        Assert.True(doneEvt.Payload.GetProperty("bulk").GetBoolean());
        _ = root;
    }

    [Fact]
    public async Task DoneGate_Uses_Stored_Metadata_When_File_Is_Unreadable_Or_Missing()
    {
        // A verified plan whose file disappears still closes using stored metadata; gap
        // detection skips classification (logged warning), never records a false writeup-missing.
        var (id, _, _, _) = await VerifiedAsync("gate missing file", PlanMarkdown());
        var file = (await app.GetPlanAsync(id)).GetProperty("file").GetString()!;
        File.Delete(file);
        var ok = await MoveRawAsync(id, "done");
        Assert.True(ok.IsSuccessStatusCode, $"{ok.StatusCode}: {await ok.Content.ReadAsStringAsync()}");
        var done = await app.GetPlanAsync(id);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.False(done.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Empty(done.GetProperty("evidenceGaps").EnumerateArray());
    }

    // ---- VC2/VC3: server-side harness ----

    [Fact]
    public async Task Harness_Bearer_Reads_Identity_Row_And_Client_Harness_Is_Ignored()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var username = "bearer-" + suffix;
        await CreateAgentAsync(username, "pw-bearer-1", "glm");
        var (status, _, _, _, body) = await RemoteLoginAsync(username, "pw-bearer-1", "token", "10.31.0.1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("glm", body.GetProperty("identity").GetProperty("harness").GetString());
        Assert.Equal("glm", body.GetProperty("identity").GetProperty("resolvedHarness").GetString());
        var token = body.GetProperty("token").GetString()!;

        async Task<string> StartAsync(string name, string? bearer = null)
        {
            var (repoId, _) = await app.NewRepoAsync();
            var created = await SubmitAsync(repoId, name, PlanMarkdown());
            var id = created.GetProperty("id").GetString()!;
            var seq = await app.LastSeqAsync();
            var (st, parsed, text) = await RemoteSendAsync("10.31.0.2", HttpMethod.Post,
                $"/plans/{id}/commands", new { command = "start", note = "", by = "andy", harness = "evil" },
                bearer: bearer);
            Assert.True(st == HttpStatusCode.OK, $"{st}: {text}");
            var detail = await app.GetPlanAsync(id);
            var hist = detail.GetProperty("history").EnumerateArray().Last();
            var evt = (await app.EventsSinceAsync(seq)).Single(e => e.Type == EventTypes.PlanStatusChanged);
            Assert.Equal(hist.GetProperty("actorHarness").GetString(), evt.Payload.GetProperty("actorHarness").GetString());
            return hist.GetProperty("actorHarness").GetString()!;
        }

        Assert.Equal("glm", await StartAsync("bearer harness A", token));

        // The harness is read from the identity row on each request, not embedded in the token.
        var patch = await app.Client.PatchAsJsonAsync($"/auth/identities/{username}", new { harness = "dsh" });
        Assert.True(patch.IsSuccessStatusCode, await patch.Content.ReadAsStringAsync());
        Assert.Equal("dsh", (await patch.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("harness").GetString());
        Assert.Equal("dsh", await StartAsync("bearer harness B", token));

        // A loopback request that presents a valid bearer also resolves its identity harness.
        var loopbackClient = AsClient(ip: null, bearer: token);
        {
            var (repoId, _) = await app.NewRepoAsync();
            var created = await SubmitAsync(repoId, "bearer loopback explicit", PlanMarkdown());
            var id = created.GetProperty("id").GetString()!;
            var msg = new HttpRequestMessage(HttpMethod.Post, $"/plans/{id}/commands")
            {
                Content = new StringContent(JsonSerializer.Serialize(
                    new { command = "start", note = "", by = "andy", harness = "evil" }, JsonOpts),
                    Encoding.UTF8, "application/json")
            };
            var resp = await loopbackClient.SendAsync(msg);
            Assert.True(resp.IsSuccessStatusCode, $"{resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
            var hist = (await app.GetPlanAsync(id)).GetProperty("history").EnumerateArray().Last();
            Assert.Equal("dsh", hist.GetProperty("actorHarness").GetString());
        }

        // Clearing the identity harness makes bearer calls fall back to the username.
        var clear = await app.Client.PatchAsJsonAsync($"/auth/identities/{username}", new { harness = "" });
        Assert.True(clear.IsSuccessStatusCode, await clear.Content.ReadAsStringAsync());
        Assert.Equal("", (await clear.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("harness").GetString());
        Assert.Equal(username, await StartAsync("bearer harness C", token));

        // list exposes the stored harness (empty after clearing).
        var list = await app.Client.GetFromJsonAsync<JsonElement>("/auth/identities");
        var row = list.EnumerateArray().Single(i => i.GetProperty("username").GetString() == username);
        Assert.Equal("", row.GetProperty("harness").GetString());

        // Invalid update is refused with 422.
        var tooLong = await app.Client.PatchAsJsonAsync($"/auth/identities/{username}",
            new { harness = new string('h', 41) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);

        // Login reports the raw and resolved harness for the current row.
        var (_, _, _, _, login2) = await RemoteLoginAsync(username, "pw-bearer-1", "token", "10.31.0.3");
        Assert.Equal("", login2.GetProperty("identity").GetProperty("harness").GetString());
        Assert.Equal(username, login2.GetProperty("identity").GetProperty("resolvedHarness").GetString());
    }

    [Fact]
    public async Task Harness_Cookie_Session_Stores_Human_Over_Identity_Harness()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var username = "cookie-" + suffix;
        await CreateAgentAsync(username, "pw-cookie-1", "dsh");
        var (status, _, _, cookie, body) = await RemoteLoginAsync(username, "pw-cookie-1", "cookie", "10.32.0.1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.TryGetProperty("token", out _)); // the cookie grant never echoes the secret
        Assert.Equal("dsh", body.GetProperty("identity").GetProperty("harness").GetString());
        Assert.Equal("human", body.GetProperty("identity").GetProperty("resolvedHarness").GetString()); // cookie is transport-based
        Assert.NotNull(cookie);

        var (repoId, _) = await app.NewRepoAsync();
        var created = await SubmitAsync(repoId, "cookie harness", PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        var (st, _, text) = await RemoteSendAsync("10.32.0.2", HttpMethod.Post, $"/plans/{id}/commands",
            new { command = "start", note = "", by = "andy" }, cookie: cookie);
        Assert.True(st == HttpStatusCode.OK, $"{st}: {text}");
        var hist = (await app.GetPlanAsync(id)).GetProperty("history").EnumerateArray().Last();
        Assert.Equal("human", hist.GetProperty("actorHarness").GetString());
    }

    [Fact]
    public async Task Harness_Hook_Feed_Session_Stores_Provider_And_Legacy_Unknown_Survives()
    {
        var (repoId, root) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "hook harness", PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        var slug = plan.GetProperty("slug").GetString()!;
        var sessionId = "hook-sess-" + Guid.NewGuid().ToString("N")[..6];
        var now = DateTimeOffset.UtcNow;
        await app.Get<ISessionStore>().UpsertAsync(new SessionInfo(
            sessionId, root, "hook harness session", "build", null,
            now.AddMinutes(-2), now.AddMinutes(-1), Archived: false, Deleted: false), repoId, excerpt: null);

        var seq = await app.LastSeqAsync();
        var hook = await app.HookAsync(sessionId, $"/plan start docs/plans/{slug}.md", cwd: root);
        Assert.True(hook.IsSuccessStatusCode, $"{hook.StatusCode}: {await hook.Content.ReadAsStringAsync()}");
        var hist = (await app.GetPlanAsync(id)).GetProperty("history").EnumerateArray().Last();
        Assert.Equal("zcode", hist.GetProperty("actorHarness").GetString());
        var evt = (await app.EventsSinceAsync(seq)).Single(e => e.Type == EventTypes.PlanStatusChanged);
        Assert.Equal("zcode", evt.Payload.GetProperty("actorHarness").GetString());

        // A legacy stored "unknown" history row is untouched; new writes are never unknown.
        var plan2 = await SubmitAsync(repoId, "legacy unknown row", PlanMarkdown());
        var id2 = plan2.GetProperty("id").GetString()!;
        await app.Get<IPlanStore>().AddHistoryAsync(new HistoryRow
        {
            PlanId = id2, FromStatus = "submitted", ToStatus = "submitted", ActorType = "legacy",
            ActorSessionId = "old", ActorHarness = PlanHarness.Unknown, Command = "legacy",
            At = now.AddDays(-2).ToUnixTimeMilliseconds()
        });
        await MoveAsync(id2, "start");
        var rows = (await app.GetPlanAsync(id2)).GetProperty("history").EnumerateArray().ToList();
        Assert.Contains(rows, h => h.GetProperty("actorHarness").GetString() == "unknown"
            && h.GetProperty("command").GetString() == "legacy");
        Assert.Equal("local", rows.Last().GetProperty("actorHarness").GetString());
        Assert.DoesNotContain(rows.Where(h => h.GetProperty("command").GetString() == "/plan start"),
            h => h.GetProperty("actorHarness").GetString() == "unknown");
    }

    [Fact]
    public async Task Harness_No_Harness_Bearer_Resolves_To_Username()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var username = "plain-" + suffix;
        await CreateAgentAsync(username, "pw-plain-1");
        var (status, _, _, _, body) = await RemoteLoginAsync(username, "pw-plain-1", "token", "10.33.0.1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("", body.GetProperty("identity").GetProperty("harness").GetString());
        Assert.Equal(username, body.GetProperty("identity").GetProperty("resolvedHarness").GetString());
        var token = body.GetProperty("token").GetString()!;

        var (repoId, _) = await app.NewRepoAsync();
        var created = await SubmitAsync(repoId, "plain bearer", PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        var (st, _, text) = await RemoteSendAsync("10.33.0.2", HttpMethod.Post, $"/plans/{id}/commands",
            new { command = "start", note = "", by = "andy" }, bearer: token);
        Assert.True(st == HttpStatusCode.OK, $"{st}: {text}");
        var hist = (await app.GetPlanAsync(id)).GetProperty("history").EnumerateArray().Last();
        Assert.Equal(username, hist.GetProperty("actorHarness").GetString());
        Assert.NotEqual("unknown", hist.GetProperty("actorHarness").GetString());
    }

    [Fact]
    public async Task Harness_Routed_Spoke_Command_Carries_Server_Resolved_Harness()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var username = "routed-" + suffix;
        await CreateAgentAsync(username, "pw-routed-1", "glm");
        var (_, _, _, _, loginBody) = await RemoteLoginAsync(username, "pw-routed-1", "token", "10.34.0.1");
        var token = loginBody.GetProperty("token").GetString()!;

        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(
            (await app.Get<IdentityService>().CreateIdentityAsync("route-worker-" + suffix,
                "pw-route-worker", AuthRoles.Worker)).Id);
        var root = Path.Combine(app.RootDir, "spoke-route-" + suffix);
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans"));
        var workerPlan = new WorkerPlanRow
        {
            WorkerId = worker.Id, Id = "route-plan-" + suffix, Slug = "route-plan-" + suffix, Name = "route plan",
            Title = "Route Plan", Description = "d", RepositoryId = PlanSlug.ForRootPath(root),
            FilePath = "docs/plans/route-plan.md", Status = "submitted",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Markdown = "# Route Plan\n"
        };
        var repoName = "route-repo-" + suffix;
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = root }],
            [workerPlan], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());

        // A bearer MCP call with a client-supplied harness "evil" must queue the caller's
        // identity harness, resolved on the hub.
        var remoteMcp = AsClient("10.34.0.2", bearer: token);
        await using var mcp = await ConnectMcpAsync(remoteMcp);
        using var respDoc = JsonDocument.Parse(McpText(await mcp.CallToolAsync("set_plan_metadata",
            new Dictionary<string, object?>
            {
                ["planId"] = workerPlan.Id, ["title"] = "", ["summary"] = "Routed summary", ["userImpact"] = "",
                ["origin"] = "", ["waitingOn"] = "", ["dependsOn"] = "", ["supersedes"] = "",
                ["supersededBy"] = "", ["sessionId"] = "", ["by"] = "", ["note"] = "routed", ["harness"] = "evil"
            })));
        Assert.True(respDoc.RootElement.GetProperty("ok").GetBoolean(), respDoc.RootElement.ToString());
        Assert.True(respDoc.RootElement.GetProperty("routed").GetBoolean());
        var commandId = respDoc.RootElement.GetProperty("commandId").GetString()!;
        var command = await app.Get<IWorkerStore>().GetCommandAsync(commandId);
        Assert.NotNull(command);
        using var payload = JsonDocument.Parse(command!.Payload);
        Assert.Equal("glm", payload.RootElement.GetProperty("harness").GetString());
    }

    // ---- VC4: native facts vs backfill ----

    [Fact]
    public async Task Native_Done_Facts_Not_Backfilled_And_Post_Done_Outcome_Is_Flagged()
    {
        var (id, slug, repoId, _) = await VerifiedAsync("native facts",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=not-user-visible"));
        var since = DateTimeOffset.UtcNow.AddSeconds(-2);
        await using var mcp = await ConnectMcpAsync();
        using var done = JsonDocument.Parse(McpText(await mcp.CallToolAsync("update_plan_status",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "done", ["sessionId"] = "", ["by"] = "linda",
                ["note"] = "native done", ["harness"] = "evil", ["verifiedBy"] = "linda",
                ["verifiedAt"] = "", ["landedSha"] = "aaaa1111", ["deployedSha"] = "bbbb2222",
                ["deployRunId"] = "run-7", ["doneAt"] = ""
            })));
        Assert.True(done.RootElement.GetProperty("ok").GetBoolean(), done.RootElement.ToString());
        var afterDone = await app.GetPlanAsync(id);
        Assert.Equal("done", afterDone.GetProperty("status").GetString());
        Assert.Equal("aaaa1111", afterDone.GetProperty("landedSha").GetString());
        Assert.Equal("bbbb2222", afterDone.GetProperty("deployedSha").GetString());
        Assert.Equal("run-7", afterDone.GetProperty("deployRunId").GetString());
        Assert.Equal("linda", afterDone.GetProperty("verifiedBy").GetString());
        Assert.False(afterDone.GetProperty("factsBackfilled").GetBoolean());
        var doneHist = afterDone.GetProperty("history").EnumerateArray().Last();
        Assert.Equal("local", doneHist.GetProperty("actorHarness").GetString());
        Assert.False(afterDone.GetProperty("hasEvidenceGap").GetBoolean()); // deliberate skip: no gap

        // Recording facts on an already-done plan is the flagged backfill exception.
        using var backfill = JsonDocument.Parse(McpText(await mcp.CallToolAsync("record_plan_outcome",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "", ["verifiedBy"] = "", ["verifiedAt"] = "",
                ["landedSha"] = "", ["deployedSha"] = "cccc3333", ["deployRunId"] = "", ["doneAt"] = "",
                ["sessionId"] = "", ["by"] = "linda", ["note"] = "late deploy", ["harness"] = "evil"
            })));
        Assert.True(backfill.RootElement.GetProperty("ok").GetBoolean(), backfill.RootElement.ToString());
        var afterBackfill = await app.GetPlanAsync(id);
        Assert.Equal("cccc3333", afterBackfill.GetProperty("deployedSha").GetString());
        Assert.Equal("aaaa1111", afterBackfill.GetProperty("landedSha").GetString());
        Assert.True(afterBackfill.GetProperty("factsBackfilled").GetBoolean());
        var outcomeEvt = (await app.EventsSinceAsync(0)).Last(e => e.Type == EventTypes.PlanOutcomeRecorded
            && e.Payload.GetProperty("planId").GetString() == id);
        Assert.True(outcomeEvt.Payload.GetProperty("backfill").GetBoolean());
        Assert.True(outcomeEvt.Payload.GetProperty("factsBackfilled").GetBoolean());
        Assert.Equal("local", outcomeEvt.Payload.GetProperty("actorHarness").GetString());

        // A second outcome on the same done plan stays flagged.
        using var again = JsonDocument.Parse(McpText(await mcp.CallToolAsync("record_plan_outcome",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "", ["verifiedBy"] = "linda", ["verifiedAt"] = "",
                ["landedSha"] = "", ["deployedSha"] = "", ["deployRunId"] = "", ["doneAt"] = "",
                ["sessionId"] = "", ["by"] = "linda", ["note"] = "still backfilled"
            })));
        Assert.True(again.RootElement.GetProperty("ok").GetBoolean());
        Assert.True((await app.GetPlanAsync(id)).GetProperty("factsBackfilled").GetBoolean());

        // Digest separates the native transition from the backfill and carries the plan flag.
        var until = DateTimeOffset.UtcNow.AddSeconds(2);
        var digest = await app.Get<DailyDigestService>().BuildAsync(since, until);
        var nativeItem = digest.Items.Single(i => i.PlanId == id
            && i.Transition.Type == EventTypes.PlanStatusChanged && i.Transition.ToStatus == "done");
        Assert.False(nativeItem.Transition.Backfill);
        Assert.True(nativeItem.Plan!.FactsBackfilled);
        var outcomeItems = digest.Items.Where(i => i.PlanId == id && i.Transition.Type == EventTypes.PlanOutcomeRecorded).ToList();
        Assert.NotEmpty(outcomeItems);
        Assert.All(outcomeItems, i => Assert.True(i.Transition.Backfill));
        Assert.Equal(slug, nativeItem.Slug);

        // Leaving done clears the backfill flag and terminal facts.
        var deferred = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { status = "deferred", by = "linda", note = "reopened" });
        Assert.Equal(HttpStatusCode.OK, deferred.StatusCode);
        var reopened = await app.GetPlanAsync(id);
        Assert.Equal("deferred", reopened.GetProperty("status").GetString());
        Assert.False(reopened.GetProperty("factsBackfilled").GetBoolean());
        Assert.False(reopened.TryGetProperty("landedSha", out _));
        Assert.False(reopened.GetProperty("hasEvidenceGap").GetBoolean());
        _ = repoId;
    }

    [Fact]
    public async Task Facts_On_Verified_Plan_Are_Not_Backfill()
    {
        var (id, _, _, _) = await VerifiedAsync("verified facts", PlanMarkdown());
        // Record verified facts on the verified plan (not done yet): native, not a backfill.
        var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/outcome",
            new { verifiedBy = "linda", by = "linda" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var detail = await app.GetPlanAsync(id);
        Assert.Equal("linda", detail.GetProperty("verifiedBy").GetString());
        Assert.False(detail.GetProperty("factsBackfilled").GetBoolean());
        var evt = (await app.EventsSinceAsync(0)).Last(e => e.Type == EventTypes.PlanOutcomeRecorded
            && e.Payload.GetProperty("planId").GetString() == id);
        Assert.False(evt.Payload.TryGetProperty("backfill", out var backfill) && backfill.GetBoolean());

        // Entering done later is still a native done transition, not a backfill.
        var done = await MoveRawAsync(id, "done");
        Assert.True(done.IsSuccessStatusCode, await done.Content.ReadAsStringAsync());
        var closed = await app.GetPlanAsync(id);
        Assert.Equal("done", closed.GetProperty("status").GetString());
        Assert.Equal("linda", closed.GetProperty("verifiedBy").GetString());
        Assert.False(closed.GetProperty("factsBackfilled").GetBoolean());
    }

    // ---- VC5: evidence gaps ----

    [Fact]
    public async Task EvidenceGaps_Detected_Exposed_Idempotent_And_Cleared()
    {
        var (id, slug, _, _) = await VerifiedAsync("gap missing", PlanMarkdown());
        var ok = await MoveRawAsync(id, "done");
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        var detail = await app.GetPlanAsync(id);
        Assert.True(detail.GetProperty("hasEvidenceGap").GetBoolean());
        var gap = detail.GetProperty("evidenceGaps").EnumerateArray().Single();
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing, gap.GetProperty("kind").GetString());
        Assert.Equal("no-writeup", gap.GetProperty("reason").GetString());
        Assert.Equal("ui", gap.GetProperty("recordedBy").GetString());
        Assert.Equal("local", gap.GetProperty("actorHarness").GetString());
        Assert.True(gap.TryGetProperty("recordedAt", out _));

        // Idempotent store record (same plan_id+kind never duplicates).
        var store = app.Get<IPlanStore>();
        await store.RecordEvidenceGapsAsync(id,
            [new PlanEvidenceGapInfo(PlanEvidenceGapKinds.WriteupMissing, "no-writeup", "repeat")],
            "tester", "local");
        Assert.Single(await store.EvidenceGapsAsync(id));

        // list_plans and read_plan expose the same gap data.
        await using var mcp = await ConnectMcpAsync();
        using var read = JsonDocument.Parse(McpText(await mcp.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = id })));
        Assert.True(read.RootElement.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing,
            read.RootElement.GetProperty("evidenceGaps").EnumerateArray().Single().GetProperty("kind").GetString());
        using var list = JsonDocument.Parse(McpText(await mcp.CallToolAsync("list_plans",
            new Dictionary<string, object?>
            {
                ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = "", ["includeClaimed"] = ""
            })));
        var listed = list.RootElement.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.True(listed.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing,
            listed.GetProperty("evidenceGaps").EnumerateArray().Single().GetProperty("kind").GetString());

        // /overview byStatus carries the gap too.
        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        var overviewRow = overview.GetProperty("plans").GetProperty("done").EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == id);
        Assert.True(overviewRow.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Equal(PlanEvidenceGapKinds.WriteupMissing,
            overviewRow.GetProperty("evidenceGaps").EnumerateArray().Single().GetProperty("kind").GetString());

        // Deleting the plan deletes its gaps (no orphan rows).
        var deleted = await app.Client.DeleteAsync($"/plans/{id}?by=tester");
        Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.Empty(await store.EvidenceGapsAsync(id));
        _ = slug;
    }

    [Fact]
    public async Task EvidenceGaps_Capture_Unreachable_Links_Skips_And_Reopen()
    {
        async Task<(string Id, string Slug)> DoneAsync(string name, string markdown)
        {
            var (id, slug, _, _) = await VerifiedAsync(name, markdown);
            var ok = await MoveRawAsync(id, "done");
            Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
            return (id, slug);
        }

        var (captureId, _) = await DoneAsync("gap capture",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=capture-unreachable"));
        var capture = await app.GetPlanAsync(captureId);
        var captureGap = capture.GetProperty("evidenceGaps").EnumerateArray().Single();
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable, captureGap.GetProperty("kind").GetString());
        Assert.Equal("capture-unreachable", captureGap.GetProperty("reason").GetString());

        var (skipId, _) = await DoneAsync("gap deliberate",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=not-user-visible"));
        Assert.False((await app.GetPlanAsync(skipId)).GetProperty("hasEvidenceGap").GetBoolean());

        // A linked write-up present before done suppresses the gap.
        var (linkedBeforeId, _, _, _) = await VerifiedAsync("gap linked before", PlanMarkdown());
        var writeup2 = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "Linked before done", body = "Body", planId = linkedBeforeId,
            howToView = "Open the plan."
        });
        Assert.Equal(HttpStatusCode.OK, writeup2.StatusCode);
        var linkedDone = await MoveRawAsync(linkedBeforeId, "done");
        Assert.True(linkedDone.IsSuccessStatusCode, await linkedDone.Content.ReadAsStringAsync());
        var linked = await app.GetPlanAsync(linkedBeforeId);
        Assert.False(linked.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Empty(linked.GetProperty("evidenceGaps").EnumerateArray());

        // Published evidence in the Status Log suppresses a gap without a link table row.
        var (publishedId, _) = await DoneAsync("gap published", PlanMarkdown(
            statusLog: "FEATURE_WRITEUP: published id=1 link=https://example.test/s\nFEATURE_WRITEUP: sent link=https://example.test/s"));
        Assert.False((await app.GetPlanAsync(publishedId)).GetProperty("hasEvidenceGap").GetBoolean());

        // Reopening clears gaps (and a later done re-detects from the then-current file).
        var (reopenId, _) = await DoneAsync("gap reopen",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=capture-unreachable"));
        Assert.True((await app.GetPlanAsync(reopenId)).GetProperty("hasEvidenceGap").GetBoolean());
        var defer = await MoveRawAsync(reopenId, "defer", "reopening");
        Assert.True(defer.IsSuccessStatusCode, await defer.Content.ReadAsStringAsync());
        Assert.False((await app.GetPlanAsync(reopenId)).GetProperty("hasEvidenceGap").GetBoolean());
        var file = (await app.GetPlanAsync(reopenId)).GetProperty("file").GetString()!;
        var text = await File.ReadAllTextAsync(file);
        await File.WriteAllTextAsync(file, text.Replace("FEATURE_WRITEUP: skip reason=capture-unreachable",
            "FEATURE_WRITEUP: skip reason=tools-missing"));
        await MoveAsync(reopenId, "reactivate", "review", "implement", "implemented", "verify", "pass", "done");
        var redeon = await app.GetPlanAsync(reopenId);
        Assert.Equal("done", redeon.GetProperty("status").GetString());
        Assert.False(redeon.GetProperty("hasEvidenceGap").GetBoolean());
    }

    [Fact]
    public async Task EvidenceGaps_Digest_Flattens_Gaps_Pins_Writeups_And_Backfill()
    {
        var since = DateTimeOffset.UtcNow.AddSeconds(-2);
        var (gapId, gapSlug, _, _) = await VerifiedAsync("digest gap",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=capture-unreachable"));
        Assert.True((await MoveRawAsync(gapId, "done")).IsSuccessStatusCode);

        var (cleanId, cleanSlug, _, _) = await VerifiedAsync("digest clean",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=not-user-visible"));
        Assert.True((await MoveRawAsync(cleanId, "done")).IsSuccessStatusCode);

        // A linked write-up (published so URLs are present) rides the digest item.
        var (linkedId, linkedSlug, _, _) = await VerifiedAsync("digest linked", PlanMarkdown());
        var writeup = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "Digest proof", body = "Body", planId = linkedId, howToView = "Open the plan."
        });
        var writeupId = (await writeup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var upload = new ByteArrayContent(new byte[] { 1, 2, 3 });
        upload.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        (await app.Client.PostAsync($"/api/feature-writeups/{writeupId}/video", upload)).EnsureSuccessStatusCode();
        (await app.Client.PostAsync($"/api/feature-writeups/{writeupId}/publish", new StringContent("")))
            .EnsureSuccessStatusCode();
        Assert.True((await MoveRawAsync(linkedId, "done")).IsSuccessStatusCode);

        // Backfill on the clean plan: digest transition carries backfill=true and plan flag.
        var outcome = await app.Client.PostAsJsonAsync($"/plans/{cleanId}/outcome",
            new { deployedSha = "eeee5555", by = "linda" });
        Assert.Equal(HttpStatusCode.OK, outcome.StatusCode);

        var until = DateTimeOffset.UtcNow.AddSeconds(2);
        var digest = await app.Get<DailyDigestService>().BuildAsync(since, until);
        var gapItem = digest.Items.Single(i => i.PlanId == gapId && i.Transition.ToStatus == "done");
        Assert.Equal(gapSlug, gapItem.Slug);
        Assert.False(gapItem.Transition.Backfill);
        Assert.True(gapItem.Plan!.HasEvidenceGap);
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            gapItem.Plan.EvidenceGaps!.Single().Kind);
        Assert.Empty(gapItem.Writeups);

        var cleanItem = digest.Items.Single(i => i.PlanId == cleanId
            && i.Transition.Type == EventTypes.PlanStatusChanged && i.Transition.ToStatus == "done");
        Assert.False(cleanItem.Transition.Backfill);
        Assert.True(cleanItem.Plan!.FactsBackfilled);
        Assert.False(cleanItem.Plan.HasEvidenceGap);
        var outcomeItem = digest.Items.Single(i => i.PlanId == cleanId && i.Transition.Type == EventTypes.PlanOutcomeRecorded);
        Assert.True(outcomeItem.Transition.Backfill);

        var linkedItem = digest.Items.Single(i => i.PlanId == linkedId
            && i.Transition.Type == EventTypes.PlanStatusChanged && i.Transition.ToStatus == "done");
        Assert.False(linkedItem.Plan!.HasEvidenceGap);
        var refWriteup = linkedItem.Writeups.Single();
        Assert.Equal(writeupId, refWriteup.Id);
        Assert.Equal("Digest proof", refWriteup.Title);
        Assert.Equal("Open the plan.", refWriteup.HowToView);
        Assert.NotNull(refWriteup.SummaryUrl); // published URLs only

        // Top-level flattened evidenceGaps contains the gap plan (deduped, ordered); the
        // digest is global, so other tests' plans can contribute gaps in the same window.
        var ourIds = new HashSet<string> { gapId, cleanId, linkedId };
        var ourGaps = digest.EvidenceGaps.Where(g => ourIds.Contains(g.PlanId)).ToList();
        Assert.Equal([gapSlug], ourGaps.Select(g => g.Slug).ToList());
        var flat = ourGaps.Single();
        Assert.Equal(gapId, flat.PlanId);
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable, flat.Gap.Kind);

        // MCP digest carries the same fields and flattened query result.
        await using var mcp = await ConnectMcpAsync();
        using var mcpDigest = JsonDocument.Parse(McpText(await mcp.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = since.ToString("O"), ["until"] = until.ToString("O")
            })));
        var items = mcpDigest.RootElement.GetProperty("items").EnumerateArray().ToList();
        var mcpGap = items.Single(i => i.GetProperty("planId").GetString() == gapId
            && i.GetProperty("transition").GetProperty("toStatus").GetString() == "done");
        Assert.True(mcpGap.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            mcpGap.GetProperty("evidenceGaps").EnumerateArray().Single().GetProperty("kind").GetString());
        Assert.False(mcpGap.GetProperty("factsBackfilled").GetBoolean());
        Assert.False(mcpGap.GetProperty("transition").GetProperty("backfill").GetBoolean());

        var mcpClean = items.Single(i => i.GetProperty("planId").GetString() == cleanId
            && i.GetProperty("transition").GetProperty("type").GetString() == EventTypes.PlanStatusChanged
            && i.GetProperty("transition").GetProperty("toStatus").GetString() == "done");
        Assert.True(mcpClean.GetProperty("factsBackfilled").GetBoolean());
        Assert.False(mcpClean.GetProperty("transition").GetProperty("backfill").GetBoolean());
        var mcpOutcome = items.Single(i => i.GetProperty("planId").GetString() == cleanId
            && i.GetProperty("transition").GetProperty("type").GetString() == EventTypes.PlanOutcomeRecorded);
        Assert.True(mcpOutcome.GetProperty("transition").GetProperty("backfill").GetBoolean());

        var mcpLinked = items.Single(i => i.GetProperty("planId").GetString() == linkedId
            && i.GetProperty("transition").GetProperty("type").GetString() == EventTypes.PlanStatusChanged
            && i.GetProperty("transition").GetProperty("toStatus").GetString() == "done");
        Assert.False(mcpLinked.GetProperty("hasEvidenceGap").GetBoolean());
        var mcpWriteup = mcpLinked.GetProperty("writeups").EnumerateArray().Single();
        Assert.Equal(writeupId, mcpWriteup.GetProperty("id").GetString());
        Assert.Equal("Digest proof", mcpWriteup.GetProperty("title").GetString());
        Assert.NotNull(mcpWriteup.GetProperty("summaryUrl").GetString());

        var mcpGaps = mcpDigest.RootElement.GetProperty("evidenceGaps").EnumerateArray()
            .Where(g => ourIds.Contains(g.GetProperty("planId").GetString()!)).ToList();
        Assert.Equal([gapSlug], mcpGaps.Select(g => g.GetProperty("slug").GetString()).ToList());
        Assert.Equal(gapId, mcpGaps.Single().GetProperty("planId").GetString());
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            mcpGaps.Single().GetProperty("kind").GetString());
        _ = cleanSlug; _ = linkedSlug;
    }

    [Fact]
    public async Task EvidenceGaps_Spoke_Snapshot_Round_Trip_And_Projected_Read()
    {
        var (id, slug, _, _) = await VerifiedAsync("spoke gaps",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: skip reason=capture-unreachable"));
        var done = await MoveRawAsync(id, "done");
        Assert.True(done.IsSuccessStatusCode, await done.Content.ReadAsStringAsync());
        // Make it a backfilled plan so both new projection columns are exercised.
        var outcome = await app.Client.PostAsJsonAsync($"/plans/{id}/outcome",
            new { deployedSha = "ffff6666", by = "linda" });
        Assert.Equal(HttpStatusCode.OK, outcome.StatusCode);

        var builder = new SpokeSnapshotBuilder(
            app.Get<IPlanStore>(), app.Get<ISessionStore>(), app.Get<IRepositoryStore>(),
            app.Get<AgentHQ.Infrastructure.Events.IEventStore>(),
            path => File.Exists(path) ? File.ReadAllText(path) : null);
        var (snapshot, _) = await builder.BuildAsync("worker-report-evidence");
        var serialized = snapshot.plans.Single(p => p.plan.GetProperty("id").GetString() == id);
        var projected = JsonSerializer.Deserialize<WorkerPlanRow>(serialized.plan.GetRawText(), JsonOpts)!;
        Assert.NotEqual(0, projected.FactsBackfilled);
        Assert.False(string.IsNullOrWhiteSpace(projected.EvidenceGaps));
        var gapViews = JsonSerializer.Deserialize<List<PlanEvidenceGapView>>(projected.EvidenceGaps!, JsonOpts)!;
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable, gapViews.Single().Kind);

        // Apply the snapshot to a worker and read the projected plan back through the hub lens.
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var identity = await app.Get<IdentityService>().CreateIdentityAsync("gap-worker-" + suffix,
            "pw-gap-worker", AuthRoles.Worker);
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        static WorkerPlanRow Clone(WorkerPlanRow row) =>
            JsonSerializer.Deserialize<WorkerPlanRow>(JsonSerializer.Serialize(row, JsonOpts), JsonOpts)!;
        var workerRow = Clone(projected);
        workerRow.WorkerId = worker.Id;
        workerRow.RepositoryId = PlanSlug.ForRootPath("/spoke-gap/" + suffix);
        var extraId = "spoke-gap-extra-" + suffix;
        var extraRow = Clone(workerRow);
        extraRow.Id = extraId;
        extraRow.Slug = "spoke-gap-extra-" + suffix;
        extraRow.FilePath = "docs/plans/spoke-gap-extra.md";
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = "gap-repo-" + suffix, RootPath = "/spoke-gap/" + suffix }],
            [workerRow, extraRow], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());

        var list = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var listed = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.True(listed.GetProperty("factsBackfilled").GetBoolean());
        Assert.True(listed.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            listed.GetProperty("evidenceGaps").EnumerateArray().Single().GetProperty("kind").GetString());
        var extraListed = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == extraId);
        Assert.True(extraListed.GetProperty("hasEvidenceGap").GetBoolean()); // same slug/id? unique id row

        // read_plan on the projected id parses the projected JSON into gap views.
        await using var mcp = await ConnectMcpAsync();
        using var read = JsonDocument.Parse(McpText(await mcp.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = extraId })));
        Assert.True(read.RootElement.GetProperty("factsBackfilled").GetBoolean());
        Assert.True(read.RootElement.GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
            read.RootElement.GetProperty("evidenceGaps").EnumerateArray().Single().GetProperty("kind").GetString());
        _ = slug;
    }
    [Fact]
    public async Task DoneGate_Reconcile_With_NewFilePath_Refuses_Before_Repoint()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var created = await SubmitAsync(repoId, "gate reconcile move",
            PlanMarkdown(userImpact: null, origin: null));
        var id = created.GetProperty("id").GetString()!;
        var row = (await app.Get<IPlanStore>().GetAsync(id))!;
        var liveFile = row.FilePath;
        var archived = Path.Combine(Path.GetDirectoryName(liveFile)!, "done", Path.GetFileName(liveFile));
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        await File.WriteAllTextAsync(archived, "# Moved\n\n## Goal\nBody.\n");
        var seq = await app.LastSeqAsync();

        // Destination markdown lacks metadata: refused BEFORE re-point / plan.file_changed.
        var refused = await app.Get<PlanService>().ReconcileApplyAsync(row, markDone: true,
            newFilePath: archived, "move");
        Assert.False(refused.Ok);
        Assert.Contains("userImpact", refused.Error);
        Assert.Contains("origin", refused.Error);
        var afterRefusal = (await app.Get<IPlanStore>().GetAsync(id))!;
        Assert.Equal("submitted", afterRefusal.Status);
        Assert.Equal(liveFile, afterRefusal.FilePath);
        Assert.DoesNotContain(await app.EventsSinceAsync(seq), e => e.Type == EventTypes.PlanFileChanged);

        // Fix the archived header; the same call now re-points, gates and closes.
        await File.WriteAllTextAsync(archived,
            "# Moved\nUser impact: Moved impact.\nOrigin: Moved origin\n\n## Goal\nBody.\n");
        var ok = await app.Get<PlanService>().ReconcileApplyAsync(row, markDone: true,
            newFilePath: archived, "move");
        Assert.True(ok.Ok, ok.Error);
        var done = await app.GetPlanAsync(id);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal("Moved impact.", done.GetProperty("userImpact").GetString());
        Assert.Equal("Moved origin", done.GetProperty("origin").GetString());
        Assert.EndsWith(Path.Combine("done", Path.GetFileName(liveFile)),
            done.GetProperty("file").GetString());
    }

    [Fact]
    public async Task DoneGate_Moved_Archived_Copy_Satisfies_Header_And_Gap_Detection()
    {
        // Watchers off: the file is moved into done/ before the watcher re-points. The done
        // gate and gap detection must resolve the archived copy, not the stale live path.
        var repo = await app.NewRepoAsync();
        var plan = await SubmitAsync(repo.Id, "archived race metadata", PlanMarkdown());
        var id1 = plan.GetProperty("id").GetString()!;
        await MoveAsync(id1, "start", "review", "implement", "implemented", "verify", "pass");
        var live = (await app.GetPlanAsync(id1)).GetProperty("file").GetString()!;
        var archived = Path.Combine(Path.GetDirectoryName(live)!, "done", Path.GetFileName(live));
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        File.Move(live, archived);
        var text = await File.ReadAllTextAsync(archived);
        await File.WriteAllTextAsync(archived,
            text.Replace("## Status Log",
                "## Status Log\nFEATURE_WRITEUP: sent link=https://example.test/s\n"));
        var ok = await MoveRawAsync(id1, "done");
        Assert.True(ok.IsSuccessStatusCode, $"{ok.StatusCode}: {await ok.Content.ReadAsStringAsync()}");
        var done = await app.GetPlanAsync(id1);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.False(done.GetProperty("hasEvidenceGap").GetBoolean()); // sent-link read from the archived copy
        Assert.Empty(done.GetProperty("evidenceGaps").EnumerateArray());

        // Fresh User impact:/Origin: in the archived copy satisfies the gate when the stored
        // metadata is empty.
        var plan2 = await SubmitAsync(repo.Id, "archived race header",
            PlanMarkdown(userImpact: null, origin: null));
        var id2 = plan2.GetProperty("id").GetString()!;
        await MoveAsync(id2, "start", "review", "implement", "implemented", "verify", "pass");
        var live2 = (await app.GetPlanAsync(id2)).GetProperty("file").GetString()!;
        var archived2 = Path.Combine(Path.GetDirectoryName(live2)!, "done", Path.GetFileName(live2));
        Directory.CreateDirectory(Path.GetDirectoryName(archived2)!);
        File.Move(live2, archived2);
        await File.WriteAllTextAsync(archived2,
            "# Archived race header\nUser impact: Archived copy impact.\nOrigin: Archived copy origin\n\n" +
            "## Goal\nBody.\n\n## Status Log\nFEATURE_WRITEUP: sent link=https://example.test/s2\n");
        var ok2 = await MoveRawAsync(id2, "done");
        Assert.True(ok2.IsSuccessStatusCode, $"{ok2.StatusCode}: {await ok2.Content.ReadAsStringAsync()}");
        var done2 = await app.GetPlanAsync(id2);
        Assert.Equal("done", done2.GetProperty("status").GetString());
        Assert.Equal("Archived copy impact.", done2.GetProperty("userImpact").GetString());
        Assert.Equal("Archived copy origin", done2.GetProperty("origin").GetString());
        Assert.False(done2.GetProperty("hasEvidenceGap").GetBoolean());
        _ = repo.Root;
    }

    [Fact]
    public async Task Workflow_Colon_Done_Hook_Does_Not_Move_And_Facts_Close_Is_Native()
    {
        var (repoId, root) = await app.NewRepoAsync();
        var sessionId = "done-sess-" + Guid.NewGuid().ToString("N")[..6];
        var now = DateTimeOffset.UtcNow;
        await app.Get<ISessionStore>().UpsertAsync(new SessionInfo(
            sessionId, root, "done workflow", "build", null,
            now.AddMinutes(-2), now.AddMinutes(-1), Archived: false, Deleted: false), repoId, excerpt: null);

        var planA = await SubmitAsync(repoId, "workflow colon done",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: sent link=https://example.test/a"));
        var idA = planA.GetProperty("id").GetString()!;
        var slugA = planA.GetProperty("slug").GetString()!;
        await MoveAsync(idA, "start", "review", "implement", "implemented", "verify", "pass");

        // Colon workflow prompt: ignored by the hook feed (matched=false), no state move.
        var colonHook = await app.HookAsync(sessionId, $"/plan:done docs/plans/{slugA}.md", cwd: root);
        Assert.True(colonHook.IsSuccessStatusCode, $"{colonHook.StatusCode}: {await colonHook.Content.ReadAsStringAsync()}");
        var colonBody = await colonHook.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(colonBody.GetProperty("ok").GetBoolean());
        Assert.False(colonBody.GetProperty("matched").GetBoolean());
        var stillVerified = await app.GetPlanAsync(idA);
        Assert.Equal("verified", stillVerified.GetProperty("status").GetString());
        Assert.DoesNotContain(stillVerified.GetProperty("history").EnumerateArray(),
            h => h.GetProperty("toStatus").GetString() == "done");

        // The workflow close passes the done facts in the transition entering done: native.
        await using var mcp = await ConnectMcpAsync();
        using var done = JsonDocument.Parse(McpText(await mcp.CallToolAsync("update_plan_status",
            new Dictionary<string, object?>
            {
                ["planId"] = idA, ["status"] = "done", ["sessionId"] = "", ["by"] = "linda",
                ["note"] = "workflow close", ["verifiedBy"] = "linda", ["verifiedAt"] = "",
                ["landedSha"] = "1111aaaa", ["deployedSha"] = "2222bbbb", ["deployRunId"] = "run-w",
                ["doneAt"] = ""
            })));
        Assert.True(done.RootElement.GetProperty("ok").GetBoolean(), done.RootElement.ToString());
        var nativeDone = await app.GetPlanAsync(idA);
        Assert.Equal("done", nativeDone.GetProperty("status").GetString());
        Assert.Equal("1111aaaa", nativeDone.GetProperty("landedSha").GetString());
        Assert.False(nativeDone.GetProperty("factsBackfilled").GetBoolean());
        var nativeOutcomeEvt = await app.EventsSinceAsync(0);
        Assert.DoesNotContain(nativeOutcomeEvt, e => e.Type == EventTypes.PlanOutcomeRecorded
            && e.Payload.GetProperty("planId").GetString() == idA);

        // The space form remains the explicit no-facts state command: done at hook time,
        // and facts added later are the flagged backfill exception.
        var planB = await SubmitAsync(repoId, "workflow space done",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: sent link=https://example.test/b"));
        var idB = planB.GetProperty("id").GetString()!;
        var slugB = planB.GetProperty("slug").GetString()!;
        await MoveAsync(idB, "start", "review", "implement", "implemented", "verify", "pass");
        var spaceHook = await app.HookAsync(sessionId, $"/plan done docs/plans/{slugB}.md", cwd: root);
        Assert.True(spaceHook.IsSuccessStatusCode, $"{spaceHook.StatusCode}: {await spaceHook.Content.ReadAsStringAsync()}");
        var spaceDone = await app.GetPlanAsync(idB);
        Assert.Equal("done", spaceDone.GetProperty("status").GetString());
        Assert.False(spaceDone.GetProperty("factsBackfilled").GetBoolean());
        using var late = JsonDocument.Parse(McpText(await mcp.CallToolAsync("record_plan_outcome",
            new Dictionary<string, object?>
            {
                ["planId"] = idB, ["status"] = "", ["verifiedBy"] = "", ["verifiedAt"] = "",
                ["landedSha"] = "3333cccc", ["deployedSha"] = "", ["deployRunId"] = "", ["doneAt"] = "",
                ["sessionId"] = "", ["by"] = "linda", ["note"] = "late facts"
            })));
        Assert.True(late.RootElement.GetProperty("ok").GetBoolean(), late.RootElement.ToString());
        Assert.True((await app.GetPlanAsync(idB)).GetProperty("factsBackfilled").GetBoolean());
    }

    [Fact]
    public async Task PostDone_Empty_Outcome_Default_DoneAt_Is_Flagged_Backfill()
    {
        var (id, _, _, _) = await VerifiedAsync("empty outcome default",
            PlanMarkdown(statusLog: "FEATURE_WRITEUP: sent link=https://example.test/e"));
        Assert.True((await MoveRawAsync(id, "done")).IsSuccessStatusCode);
        Assert.False((await app.GetPlanAsync(id)).GetProperty("factsBackfilled").GetBoolean());

        // A done row with no doneAt: an empty outcome writes the doneAt default, so it is a
        // written fact and must be flagged (not an unflagged default).
        await using (var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = app.AgentHqDbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE plans SET done_at = NULL WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
        }
        await using var mcp = await ConnectMcpAsync();
        using var first = JsonDocument.Parse(McpText(await mcp.CallToolAsync("record_plan_outcome",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "", ["verifiedBy"] = "", ["verifiedAt"] = "",
                ["landedSha"] = "", ["deployedSha"] = "", ["deployRunId"] = "", ["doneAt"] = "",
                ["sessionId"] = "", ["by"] = "linda", ["note"] = "empty outcome"
            })));
        Assert.True(first.RootElement.GetProperty("ok").GetBoolean(), first.RootElement.ToString());
        var detail = await app.GetPlanAsync(id);
        Assert.True(detail.TryGetProperty("doneAt", out var doneAt) && doneAt.ValueKind == JsonValueKind.String);
        Assert.True(detail.GetProperty("factsBackfilled").GetBoolean());
        var evt = (await app.EventsSinceAsync(0)).Last(e => e.Type == EventTypes.PlanOutcomeRecorded
            && e.Payload.GetProperty("planId").GetString() == id);
        Assert.True(evt.Payload.GetProperty("backfill").GetBoolean());

        // With doneAt already present, an empty outcome writes no fact and is not a backfill.
        using var second = JsonDocument.Parse(McpText(await mcp.CallToolAsync("record_plan_outcome",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "", ["verifiedBy"] = "", ["verifiedAt"] = "",
                ["landedSha"] = "", ["deployedSha"] = "", ["deployRunId"] = "", ["doneAt"] = "",
                ["sessionId"] = "", ["by"] = "linda", ["note"] = "empty again"
            })));
        Assert.True(second.RootElement.GetProperty("ok").GetBoolean());
        var evt2 = (await app.EventsSinceAsync(0)).Last(e => e.Type == EventTypes.PlanOutcomeRecorded
            && e.Payload.GetProperty("planId").GetString() == id);
        Assert.False(evt2.Payload.TryGetProperty("backfill", out var backfill) && backfill.GetBoolean());
    }

    [Fact]
    public async Task Overview_Projected_GapFlag_Uses_Parsed_Gaps_Not_Raw_Json()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(
            (await app.Get<IdentityService>().CreateIdentityAsync("ov-gap-worker-" + suffix,
                "pw-ov-gap-worker", AuthRoles.Worker)).Id);
        var repoName = "ov-gap-repo-" + suffix;
        var root = "/spoke-overview-gap/" + suffix;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        WorkerPlanRow Row(string id, string gaps) => new()
        {
            WorkerId = worker.Id, Id = id, Slug = id, Name = id, Title = id,
            RepositoryId = PlanSlug.ForRootPath(root), FilePath = $"docs/plans/{id}.md",
            Status = "done", CreatedAt = now, UpdatedAt = now, Markdown = "# x\n", EvidenceGaps = gaps
        };
        var validJson = JsonSerializer.Serialize(new[]
        {
            new PlanEvidenceGapView(PlanEvidenceGapKinds.WriteupMissing, "no-writeup", "detail",
                DateTimeOffset.FromUnixTimeMilliseconds(now), "linda", "dsh")
        }, Dtos.Json);
        var validId = "gap-valid-" + suffix;
        var emptyId = "gap-empty-" + suffix;
        var badId = "gap-bad-" + suffix;
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = root }],
            [Row(validId, validJson), Row(emptyId, "[]"), Row(badId, "not-json")],
            Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());

        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        var workerObj = overview.GetProperty("spokes").EnumerateArray()
            .Single(w => w.GetProperty("workerId").GetString() == worker.Id);
        var plans = workerObj.GetProperty("plans").EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!);
        Assert.True(plans[validId].GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Single(plans[validId].GetProperty("evidenceGaps").EnumerateArray());
        Assert.False(plans[emptyId].GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Empty(plans[emptyId].GetProperty("evidenceGaps").EnumerateArray());
        Assert.False(plans[badId].GetProperty("hasEvidenceGap").GetBoolean());
        Assert.Empty(plans[badId].GetProperty("evidenceGaps").EnumerateArray());
    }

}
