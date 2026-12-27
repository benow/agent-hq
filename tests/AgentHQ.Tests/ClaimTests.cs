using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The implement claim (agent-hq-collision-guards R1): first writer wins, same-session
/// re-entry, refusal names the holder, TTL stale release, ready-queue exclusion, auto-clear
/// on done/abandoned, the implement-command claim path, and the events/history evidence.
/// Runs against the real composition (AgentHQApp) so the store SQL, the service rules and
/// the REST routes are all exercised.
/// </summary>
public class ClaimTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    private async Task<string> NewPlanAsync(string name = "claim me")
    {
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync(name, AgentHQApp.PlanMarkdown());
        return created.GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> ClaimAsync(string id, object body)
    {
        var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/claim", body);
        var text = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException(
                $"claim returned HTTP {(int)resp.StatusCode} with an empty body (unexpected 500/404)");
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    /// <summary>Claim and assert success with the response in the message — a refused claim
    /// must fail the test HERE, not three lines later as a missing "error" property.</summary>
    private async Task<JsonElement> ClaimOkAsync(string id, object body)
    {
        var doc = await ClaimAsync(id, body);
        Assert.True(doc.TryGetProperty("ok", out _) && doc.GetProperty("ok").GetBoolean(), doc.ToString());
        return doc;
    }

    [Fact]
    public async Task FirstWriterWins_UnderConcurrentClaims_ExactlyOneWins()
    {
        var id = await NewPlanAsync("claim race");
        var sessions = Enumerable.Range(1, 8).Select(i => $"race-ses-{i}").ToArray();
        var results = await Task.WhenAll(sessions.Select(s =>
            app.Client.PostAsJsonAsync($"/plans/{id}/claim", new { sessionId = s })));
        var ok = results.Count(r => r.StatusCode == HttpStatusCode.OK);
        var refused = results.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity);
        Assert.Equal(1, ok);
        Assert.Equal(sessions.Length - 1, refused);

        // One winner holds the claim; every other racer sees a refusal naming that holder.
        var holder = (await app.GetPlanAsync(id)).GetProperty("claimedBy").GetString();
        Assert.Contains(holder, sessions);
        var refusedDoc = await results.First(r => r.StatusCode == HttpStatusCode.UnprocessableEntity)
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(holder, refusedDoc.GetProperty("error").GetString());
    }

    [Fact]
    public async Task SameSessionReEntry_IsAllowed_AndRefreshes()
    {
        var id = await NewPlanAsync("claim reentry");
        var first = await ClaimAsync(id, new { sessionId = "ses-a", note = "starting" });
        Assert.True(first.GetProperty("ok").GetBoolean(), first.ToString());
        // Re-entry is a refresh, not a fight with yourself.
        var again = await ClaimAsync(id, new { sessionId = "ses-a", note = "still here" });
        Assert.True(again.GetProperty("ok").GetBoolean(), again.ToString());
        Assert.Equal("ses-a", (await app.GetPlanAsync(id)).GetProperty("claimedBy").GetString());
    }

    [Fact]
    public async Task ForeignLiveClaim_RefusalNamesHolder_Time_And_ReleasePath()
    {
        var id = await NewPlanAsync("claim refusal");
        await ClaimAsync(id, new { sessionId = "ses-holder", note = "mine" });
        var refused = await ClaimAsync(id, new { sessionId = "ses-other" });
        Assert.False(refused.GetProperty("ok").GetBoolean());
        var error = refused.GetProperty("error").GetString() ?? "";
        Assert.Contains("ses-holder", error);
        Assert.Contains("claimed", error);
        // The refusal tells the agent how to get out of it (naming the release surface and TTL).
        Assert.Contains("release", error);
        Assert.Contains("30 minutes", error);
        // And the loser never wrote its name over the holder's.
        Assert.Equal("ses-holder", (await app.GetPlanAsync(id)).GetProperty("claimedBy").GetString());
    }

    [Fact]
    public async Task FreshForeignClaim_ReleaseRefused_StaleClaim_ReleasableByAnyone()
    {
        var id = await NewPlanAsync("claim ttl");
        await ClaimOkAsync(id, new { sessionId = "ses-holder" });

        // A live claim: an outsider cannot release it, holder-typed or not.
        var early = await app.Client.PostAsJsonAsync($"/plans/{id}/release",
            new { sessionId = "ses-outsider", note = "not mine" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
        var earlyDoc = await early.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("ses-holder", earlyDoc.GetProperty("error").GetString());

        // Backdate the claim past the TTL: the same outsider release now succeeds (with a note).
        var plans = app.Get<PlanService>();
        var store = app.Get<IPlanStore>();
        var staleAt = DateTimeOffset.UtcNow.AddMinutes(-(plans.ClaimTtl.TotalMinutes + 1))
            .ToUnixTimeMilliseconds();
        await store.ClaimAsync(id, "ses-holder", staleAt, "wt", "br", long.MinValue);
        var released = await app.Client.PostAsJsonAsync($"/plans/{id}/release",
            new { sessionId = "ses-outsider", note = "holder is gone" });
        Assert.True(released.IsSuccessStatusCode, await released.Content.ReadAsStringAsync());
        // The released claim column is gone (nulls are omitted on the wire).
        Assert.False((await app.GetPlanAsync(id)).TryGetProperty("claimedBy", out _),
            "released claim must be absent");

        // The released plan is claimable again — by a new session.
        var reclaimed = await ClaimOkAsync(id, new { sessionId = "ses-new" });
        Assert.True(reclaimed.GetProperty("ok").GetBoolean(), reclaimed.ToString());
    }

    [Fact]
    public async Task ReadyQueue_ExcludesLiveClaims_UnlessIncludeClaimed()
    {
        var id = await NewPlanAsync("claim ready");
        // in_review is the ready-queue status; the plan needs no dependencies to be ready.
        await app.Client.PostAsJsonAsync($"/plans/{id}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{id}/commands", new { command = "review", note = "", by = "andy" });
        await ClaimOkAsync(id, new { sessionId = "ses-holder" });

        var ready = await app.Client.GetFromJsonAsync<JsonElement>("/plans?ready=true");
        Assert.DoesNotContain(ready.EnumerateArray(), p => p.GetProperty("id").GetString() == id);
        var included = await app.Client.GetFromJsonAsync<JsonElement>("/plans?ready=true&includeClaimed=true");
        Assert.Contains(included.EnumerateArray(), p => p.GetProperty("id").GetString() == id
            && p.GetProperty("claimedBy").GetString() == "ses-holder");

        // Releasing the claim puts the plan back in the default ready queue.
        await app.Client.PostAsJsonAsync($"/plans/{id}/release", new { sessionId = "ses-holder", note = "done" });
        var after = await app.Client.GetFromJsonAsync<JsonElement>("/plans?ready=true");
        Assert.Contains(after.EnumerateArray(), p => p.GetProperty("id").GetString() == id);
    }

    [Fact]
    public async Task Claim_Clears_On_Done_And_Abandon()
    {
        var done = await NewPlanAsync("claim clear done");
        var abandoned = await NewPlanAsync("claim clear abandoned");

        // The implement path claims for the acting session ("andy" here); both plans carry it.
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "review", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "implement", note = "", by = "andy" });
        Assert.Equal("ui", (await app.GetPlanAsync(done)).GetProperty("claimedBy").GetString());

        await app.Client.PostAsJsonAsync($"/plans/{abandoned}/commands",
            new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{abandoned}/commands", new { command = "review", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{abandoned}/commands", new { command = "implement", note = "", by = "andy" });
        Assert.Equal("ui", (await app.GetPlanAsync(abandoned)).GetProperty("claimedBy").GetString());

        // implemented → verifying → verified → done: the close clears the claim.
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "implemented", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "verify", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "pass", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{done}/commands", new { command = "done", note = "", by = "andy" });
        Assert.Equal("done", (await app.GetPlanAsync(done)).GetProperty("status").GetString());
        Assert.False((await app.GetPlanAsync(done)).TryGetProperty("claimedBy", out _),
            "claim must clear on done");

        // abandon from implementing: the claim goes with it.
        await app.Client.PostAsJsonAsync($"/plans/{abandoned}/commands",
            new { command = "abandon", note = "no longer wanted", by = "andy" });
        Assert.Equal("abandoned", (await app.GetPlanAsync(abandoned)).GetProperty("status").GetString());
        Assert.False((await app.GetPlanAsync(abandoned)).TryGetProperty("claimedBy", out _),
            "claim must clear on abandoned");
    }

    [Fact]
    public async Task Implement_Command_Claims_From_Session_And_FileHeader()
    {
        // The plan file carries the house Worktree/Branch header; the implement command must
        // claim from the acting session and read that header when no explicit inputs arrive.
        await app.RegisterRepositoryAsync();
        var markdown = """
            Worktree: collision-guards-wt · Branch: zcode/collision-guards-wt · Started: 2026-12-27

            # Plan

            ## Goal
            header claim

            ## Steps
            - [ ] one

            ## Verification Criteria
            - works

            ## Documentation
            x

            ## Status Log
            """;
        var created = await app.SubmitPlanAsync("header claim", markdown);
        var id = created.GetProperty("id").GetString()!;
        var slug = created.GetProperty("slug").GetString()!;
        var seq = await app.LastSeqAsync();
        // start → refining, review → in_review, then implement from the seeded session sess1.
        await app.HookAsync("sess1", $"/plan start {slug}.md");
        await app.HookAsync("sess1", $"/plan review {slug}.md");
        var resp = await app.HookAsync("sess1", $"/plan implement {slug}.md");
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());

        var plan = await app.GetPlanAsync(id);
        Assert.Equal("implementing", plan.GetProperty("status").GetString());
        Assert.Equal("sess1", plan.GetProperty("claimedBy").GetString());
        Assert.Equal("collision-guards-wt", plan.GetProperty("claimWorktree").GetString());
        Assert.Equal("zcode/collision-guards-wt", plan.GetProperty("claimBranch").GetString());
        await app.WaitForEventAsync(EventTypes.PlanClaimed, seq);
    }

    [Fact]
    public async Task Implement_Refused_For_ForeignLiveClaim()
    {
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("claim gate", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        var slug = created.GetProperty("slug").GetString()!;
        // The holder is the seeded session sess1; sess2 tries to implement over the live claim.
        await ClaimOkAsync(id, new { sessionId = "sess1" });

        await app.HookAsync("sess2", $"/plan start {slug}.md");
        await app.HookAsync("sess2", $"/plan review {slug}.md");
        var resp = await app.HookAsync("sess2", $"/plan implement {slug}.md");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("sess1", doc.GetProperty("error").GetString());
        // Refusal without a half-move: the plan stays in review.
        Assert.Equal("in_review", (await app.GetPlanAsync(id)).GetProperty("status").GetString());

        // The holder's own implement passes the gate.
        await app.HookAsync("sess1", $"/plan implement {slug}.md");
        Assert.Equal("implementing", (await app.GetPlanAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ManualPath_Enforces_TheSame_ClaimGate()
    {
        var id = await NewPlanAsync("claim manual gate");
        await ClaimOkAsync(id, new { sessionId = "ses-first" });
        await app.Client.PostAsJsonAsync($"/plans/{id}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{id}/commands", new { command = "review", note = "", by = "andy" });
        var patch = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { status = "implementing", sessionId = "ses-second", by = "andy" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, patch.StatusCode);
        Assert.Equal("in_review", (await app.GetPlanAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Claim_And_Release_Emit_Events_And_History()
    {
        var id = await NewPlanAsync("claim evidence");
        var seq = await app.LastSeqAsync();
        await ClaimOkAsync(id, new { sessionId = "ses-holder", worktree = "wt-x", branch = "br-x", note = "taking it" });
        await app.Client.PostAsJsonAsync($"/plans/{id}/release", new { sessionId = "ses-holder", note = "stepping back" });

        var events = await app.EventsSinceAsync(seq);
        Assert.Contains(events, e => e.Type == EventTypes.PlanClaimed);
        Assert.Contains(events, e => e.Type == EventTypes.PlanReleased);
        var claimed = events.First(e => e.Type == EventTypes.PlanClaimed);
        Assert.Equal("ses-holder", claimed.Payload.GetProperty("holder").GetString());
        Assert.Equal("wt-x", claimed.Payload.GetProperty("worktree").GetString());

        // History rows record who claimed/released with the worktree/branch (mechanical, not narrative).
        var detail = await app.GetPlanAsync(id);
        var rows = detail.GetProperty("history").EnumerateArray().ToList();
        var claimRow = rows.Single(r => r.GetProperty("command").GetString() == "claim");
        Assert.Equal("ses-holder", claimRow.GetProperty("actorSessionId").GetString());
        Assert.Contains("worktree=wt-x", claimRow.GetProperty("note").GetString());
        Assert.Contains("branch=br-x", claimRow.GetProperty("note").GetString());
        var releaseRow = rows.Single(r => r.GetProperty("command").GetString() == "release");
        Assert.Equal("ses-holder", releaseRow.GetProperty("actorSessionId").GetString());
    }

    [Fact]
    public async Task Claim_Fields_Survive_The_Spoke_Projection()
    {
        // worker_plans mirrors the claim so the hub's lens shows spoke-owned claims.
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repoName = "claim-spoke-" + suffix;
        var identities = app.Get<IdentityService>();
        var workers = app.Get<WorkerService>();
        var identity = await identities.CreateIdentityAsync("claim-spoke-" + suffix,
            "pw-" + suffix, "worker");
        var worker = await workers.EnsureForIdentityAsync(identity.Id);
        await workers.RegisterAsync(worker.Id, new AgentHQ.Client.RegisterRequest(repoName,
            "test-machine", "1.0.0",
            [new AgentHQ.Client.Capability("plan-engine", repositories: [repoName])]));
        await workers.HeartbeatAsync(worker.Id, "1.0.0");

        var planId = Guid.NewGuid().ToString();
        var rootPath = Path.Combine(app.RootDir, "claim-spoke-" + suffix, repoName);
        var repoId = PlanSlug.ForRootPath(rootPath);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            repos: [new AgentHQ.Models.WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = rootPath }],
            plans:
            [
                new AgentHQ.Models.WorkerPlanRow
                {
                    WorkerId = worker.Id, Id = planId, Slug = "claim-projection", Name = "Claim projection",
                    RepositoryId = repoId, FilePath = "docs/plans/claim-projection.md",
                    Status = "implementing", Priority = 3,
                    ClaimedBy = "spoke-ses", ClaimedAt = now, ClaimWorktree = "wt",
                    ClaimBranch = "zcode/wt", WriteScope = "[\"src/x\"]",
                    ContentHash = "h", Checked = 1, Total = 3, Version = 2,
                    CreatedAt = now - 1000, UpdatedAt = now, Markdown = "# claimed"
                }
            ],
            history: [], sessions: [], lessons: [], eventTail: []);

        var rows = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var projected = rows.EnumerateArray().Single(p => p.GetProperty("id").GetString() == planId);
        Assert.Equal("spoke-ses", projected.GetProperty("claimedBy").GetString());
        Assert.Equal("wt", projected.GetProperty("claimWorktree").GetString());
        Assert.Equal("zcode/wt", projected.GetProperty("claimBranch").GetString());
        Assert.Equal(JsonValueKind.Array, projected.GetProperty("writeScope").ValueKind);
    }

    private async Task<McpClient> ConnectMcpAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        return await McpClient.CreateAsync(transport);
    }

    private static string McpText(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static JsonDocument McpJson(CallToolResult result) => JsonDocument.Parse(McpText(result));

    [Fact]
    public async Task Mcp_ClaimReleaseScopeAndSubmit_WireEndToEnd()
    {
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("mcp claim plan", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        var scopePlan = await app.SubmitPlanAsync("mcp scope plan", AgentHQApp.PlanMarkdown());
        var scopeId = scopePlan.GetProperty("id").GetString()!;

        await using var client = await ConnectMcpAsync();

        // claim_plan: first writer wins; a foreign live claim is refused naming the holder.
        using var claimed = McpJson(await client.CallToolAsync("claim_plan", new Dictionary<string, object?>
        {
            ["planId"] = id, ["sessionId"] = "mcp-holder", ["worktree"] = "wt-mcp",
            ["branch"] = "zcode/wt-mcp", ["note"] = "taking via mcp"
        }));
        Assert.True(claimed.RootElement.GetProperty("ok").GetBoolean(), claimed.RootElement.ToString());
        Assert.Equal("mcp-holder", claimed.RootElement.GetProperty("claimedBy").GetString());
        Assert.Equal("wt-mcp", claimed.RootElement.GetProperty("worktree").GetString());

        using var refused = McpJson(await client.CallToolAsync("claim_plan", new Dictionary<string, object?>
        {
            ["planId"] = id, ["sessionId"] = "mcp-other", ["worktree"] = "", ["branch"] = "", ["note"] = ""
        }));
        Assert.False(refused.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("mcp-holder", refused.RootElement.GetProperty("error").GetString());

        // list_plans carries the claim fields + filters; includeClaimed keeps claimed ready rows.
        using var listed = McpJson(await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = app.RepoRoot, ["status"] = "", ["ready"] = "", ["blocked"] = "",
            ["includeClaimed"] = true
        }));
        var row = listed.RootElement.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal("mcp-holder", row.GetProperty("claimedBy").GetString());
        Assert.Equal("wt-mcp", row.GetProperty("claimWorktree").GetString());

        // set_plan_write_scope: claimant updates; a foreign session is refused naming holder.
        using var scopeSet = McpJson(await client.CallToolAsync("set_plan_write_scope", new Dictionary<string, object?>
        {
            ["planId"] = id, ["writeScope"] = "[\"src/mcp\",\"docs/mcp\"]",
            ["sessionId"] = "mcp-holder", ["by"] = ""
        }));
        Assert.True(scopeSet.RootElement.GetProperty("ok").GetBoolean(), scopeSet.RootElement.ToString());
        Assert.Equal(new[] { "src/mcp", "docs/mcp" },
            scopeSet.RootElement.GetProperty("writeScope").EnumerateArray().Select(e => e.GetString()).ToList());

        using var scopeRefused = McpJson(await client.CallToolAsync("set_plan_write_scope", new Dictionary<string, object?>
        {
            ["planId"] = id, ["writeScope"] = "src/other", ["sessionId"] = "mcp-other", ["by"] = ""
        }));
        Assert.False(scopeRefused.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("mcp-holder", scopeRefused.RootElement.GetProperty("error").GetString());

        // release_plan: a live foreign claim is refused; the holder releases it.
        using var earlyRelease = McpJson(await client.CallToolAsync("release_plan", new Dictionary<string, object?>
        {
            ["planId"] = id, ["sessionId"] = "mcp-other", ["note"] = "not mine", ["by"] = ""
        }));
        Assert.False(earlyRelease.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("mcp-holder", earlyRelease.RootElement.GetProperty("error").GetString());
        using var released = McpJson(await client.CallToolAsync("release_plan", new Dictionary<string, object?>
        {
            ["planId"] = id, ["sessionId"] = "mcp-holder", ["note"] = "done", ["by"] = ""
        }));
        Assert.True(released.RootElement.GetProperty("ok").GetBoolean(), released.RootElement.ToString());

        // submit_plan keeps both A (description) and B (writeScope array) on the wire.
        using var submitted = McpJson(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = app.RepoRoot, ["name"] = "mcp both features",
            ["markdown"] = AgentHQApp.PlanMarkdown(),
            ["description"] = "MCP both features",
            ["writeScope"] = new[] { "src/mcp2" }
        }));
        Assert.Equal("MCP both features", submitted.RootElement.GetProperty("description").GetString());
        var bothId = submitted.RootElement.GetProperty("id").GetString()!;
        using var read = McpJson(await client.CallToolAsync("read_plan", new Dictionary<string, object?>
        {
            ["planId"] = bothId
        }));
        Assert.Equal(new[] { "src/mcp2" },
            read.RootElement.GetProperty("writeScope").EnumerateArray().Select(e => e.GetString()).ToList());

        // set_plan_write_scope on the unrelated plan clears cleanly (empty string).
        using var cleared = McpJson(await client.CallToolAsync("set_plan_write_scope", new Dictionary<string, object?>
        {
            ["planId"] = scopeId, ["writeScope"] = "", ["sessionId"] = "", ["by"] = ""
        }));
        Assert.True(cleared.RootElement.GetProperty("ok").GetBoolean(), cleared.RootElement.ToString());
    }

    [Fact]
    public async Task Claim_Clears_On_CloseArchived()
    {
        var id = await NewPlanAsync("claim clear archive");
        await ClaimOkAsync(id, new { sessionId = "ses-archive", note = "owned" });
        var detail = await app.GetPlanAsync(id);
        var file = detail.GetProperty("file").GetString()!;
        var slug = detail.GetProperty("slug").GetString()!;
        var doneDir = Path.Combine(app.PlansDir, "done");
        Directory.CreateDirectory(doneDir);
        var archived = Path.Combine(doneDir, slug + ".md");
        File.Move(file, archived);

        var closed = await app.Client.PostAsJsonAsync($"/plans/{id}/close-archived",
            new { archivedPath = archived, sessionId = "ses-archive", by = "andy", note = "archived" });
        Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
        var after = await app.GetPlanAsync(id);
        Assert.Equal("done", after.GetProperty("status").GetString());
        Assert.False(after.TryGetProperty("claimedBy", out _), "claim must clear when archived/done");
    }
}
