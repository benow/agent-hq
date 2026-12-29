using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Api.Mcp;
using AgentHQ.Client;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

public sealed class RestorePlanFixture : AgentHQApp
{
    public RestorePlanFixture() => StartWatchers = false;
}

/// <summary>
/// The audited restore path for an accidentally abandoned plan: an explicit allowlist of
/// lifecycle targets, never done/submitted, mandatory actor + reason, an audit trail, and
/// hub-local + spoke-routed application. The live repair case restores a plan whose code
/// already landed and whose proof already passed to verified, then closes it normally.
/// </summary>
public class RestorePlanTests(RestorePlanFixture app) : IClassFixture<RestorePlanFixture>
{
    private async Task<JsonElement> SubmitAsync(string root, string name)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = root, name, markdown = AgentHQApp.PlanMarkdown(name)
        });
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task AbandonAsync(string planId, string reason = "accidental abandon")
    {
        var resp = await app.Client.PatchAsJsonAsync($"/plans/{planId}/status", new
        {
            status = "abandoned", by = "test-actor", note = reason
        });
        resp.EnsureSuccessStatusCode();
    }

    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        return await McpClient.CreateAsync(transport);
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static JsonDocument Json(CallToolResult result) => JsonDocument.Parse(Text(result));

    [Fact]
    public void RestoreTargets_AreExplicitlyAllowlisted()
    {
        Assert.True(PlanStateMachine.IsRestorableTarget(PlanStatus.Verified));
        Assert.True(PlanStateMachine.IsRestorableTarget(PlanStatus.Refining));
        Assert.False(PlanStateMachine.IsRestorableTarget(PlanStatus.Done));
        Assert.False(PlanStateMachine.IsRestorableTarget(PlanStatus.Submitted));
        Assert.False(PlanStateMachine.IsRestorableTarget(PlanStatus.Abandoned));
        // The normal state machine still has no abandon → anything edge.
        foreach (var status in Enum.GetValues<PlanStatus>())
            Assert.False(PlanStateMachine.CanTransition(PlanStatus.Abandoned, "restore"));
        Assert.False(ReaderMcpCatalog.Allows("restore_plan"));
    }

    [Fact]
    public async Task RestoreHubLocalPlan_ToVerified_RecordsAuditAndClosesThroughDone()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Restore landed work");
        var planId = submitted.GetProperty("id").GetString()!;
        await AbandonAsync(planId, "mistaken lifecycle probe");

        var seq = await app.LastSeqAsync();
        var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/restore", new
        {
            status = "verified", by = "restore-actor", sessionId = "restore-sess",
            note = "code landed in 8d8efe593; proof passed", harness = "dsh"
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("ok").GetBoolean(), body.ToString());
        Assert.Equal("verified", body.GetProperty("status").GetString());

        var detail = await app.GetPlanAsync(planId);
        Assert.Equal("verified", detail.GetProperty("status").GetString());
        var row = detail.GetProperty("history").EnumerateArray()
            .Single(h => h.GetProperty("command").GetString() == "restore_plan");
        Assert.Equal("abandoned", row.GetProperty("fromStatus").GetString());
        Assert.Equal("verified", row.GetProperty("toStatus").GetString());
        Assert.Equal("restore-actor", row.GetProperty("actorType").GetString());
        Assert.Equal("restore-sess", row.GetProperty("actorSessionId").GetString());
        Assert.Equal("local", row.GetProperty("actorHarness").GetString()); // client-supplied harness ignored
        Assert.Equal("code landed in 8d8efe593; proof passed", row.GetProperty("note").GetString());

        var evt = (await app.EventsSinceAsync(seq))
            .Single(e => e.Type == EventTypes.PlanStatusChanged
                && e.Payload.GetProperty("planId").GetString() == planId);
        var p = evt.Payload;
        Assert.Equal("restore_plan", p.GetProperty("command").GetString());
        Assert.Equal("abandoned", p.GetProperty("fromStatus").GetString());
        Assert.Equal("verified", p.GetProperty("toStatus").GetString());
        Assert.Equal("restore-actor", p.GetProperty("actorType").GetString());
        Assert.Equal("restore-sess", p.GetProperty("actorSessionId").GetString());
        Assert.Equal("local", p.GetProperty("actorHarness").GetString());
        Assert.Equal("code landed in 8d8efe593; proof passed", p.GetProperty("note").GetString());

        // The restored verified row closes through the normal lifecycle, not restore.
        var close = await app.Client.PatchAsJsonAsync($"/plans/{planId}/status", new
        {
            status = "done", by = "close-actor", sessionId = "close-sess", note = "normal close"
        });
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        Assert.Equal("done", (await app.GetPlanAsync(planId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task RestoreHubLocalPlan_RefusesNonAbandonedDisallowedTargetsAndMissingReason()
    {
        var (_, root) = await app.NewRepoAsync();

        // A submitted plan is not abandoned yet: restore must not erase its progress.
        var submitted = await SubmitAsync(root, "Not abandoned");
        var submittedId = submitted.GetProperty("id").GetString()!;
        var notAbandoned = await app.Client.PostAsJsonAsync($"/plans/{submittedId}/restore", new
        {
            status = "verified", by = "a", note = "not abandoned"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, notAbandoned.StatusCode);
        Assert.Contains("only revives an abandoned plan",
            (await notAbandoned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal("submitted", (await app.GetPlanAsync(submittedId)).GetProperty("status").GetString());

        var abandoned = await SubmitAsync(root, "Abandoned checks");
        var planId = abandoned.GetProperty("id").GetString()!;
        await AbandonAsync(planId);

        var noReason = await app.Client.PostAsJsonAsync($"/plans/{planId}/restore", new
        {
            status = "verified", by = "a", note = ""
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);
        Assert.Contains("requires a reason",
            (await noReason.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        foreach (var badTarget in new[] { "done", "submitted", "abandoned" })
        {
            var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/restore", new
            {
                status = badTarget, by = "a", note = "should refuse"
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
            Assert.Contains($"cannot restore to '{badTarget}'",
                (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
            Assert.Equal("abandoned", (await app.GetPlanAsync(planId)).GetProperty("status").GetString());
        }

        var unknown = await app.Client.PostAsJsonAsync($"/plans/{planId}/restore", new
        {
            status = "bogus", by = "a", note = "unknown status"
        });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        // The service itself requires an actor (the REST surface supplies 'andy' / the principal).
        var store = app.Get<IPlanStore>();
        var planRow = (await store.GetAsync(planId))!;
        var noActor = await app.Get<PlanService>().RestoreAbandonedAsync(
            planRow, PlanStatus.Refining, "", null, "no actor");
        Assert.False(noActor.Ok);
        Assert.Contains("requires an actor", noActor.Error);
        Assert.Equal("abandoned", (await app.GetPlanAsync(planId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task RestorePlanMcp_IsExposedThroughMcp()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "restore_plan");
        Assert.False(string.IsNullOrWhiteSpace(
            tools.Single(t => t.Name == "restore_plan").Description));
    }

    [Fact]
    public async Task RestorePlanMcp_RevivesAbandonedPlanAndRequiresReason()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "MCP restore");
        var planId = submitted.GetProperty("id").GetString()!;
        await AbandonAsync(planId, "MCP restore test");

        await using var client = await ConnectAsync();
        using (var restored = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
               {
                   ["planId"] = planId, ["status"] = "verified", ["sessionId"] = "mcp-sess",
                   ["by"] = "mcp-actor", ["note"] = "landed + verified proof", ["harness"] = "dsh"
               })))
        {
            Assert.True(restored.RootElement.GetProperty("ok").GetBoolean(), restored.RootElement.ToString());
            Assert.Equal("verified", restored.RootElement.GetProperty("status").GetString());
        }
        var detail = await app.GetPlanAsync(planId);
        Assert.Equal("verified", detail.GetProperty("status").GetString());
        var row = detail.GetProperty("history").EnumerateArray()
            .Single(h => h.GetProperty("command").GetString() == "restore_plan");
        Assert.Equal("mcp-actor", row.GetProperty("actorType").GetString());
        Assert.Equal("mcp-sess", row.GetProperty("actorSessionId").GetString());
        Assert.Equal("landed + verified proof", row.GetProperty("note").GetString());
        Assert.Equal("local", row.GetProperty("actorHarness").GetString()); // client-supplied harness ignored

        // Restore is not reusable as a general transition once the row is active again.
        using var again = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["status"] = "refining", ["sessionId"] = "mcp-sess",
            ["by"] = "mcp-actor", ["note"] = "second restore"
        }));
        Assert.False(again.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("only revives an abandoned plan",
            again.RootElement.GetProperty("error").GetString());

        // A second abandoned plan: missing reason and disallowed target are refused by the tool.
        var second = await SubmitAsync(root, "MCP restore refusal");
        var secondId = second.GetProperty("id").GetString()!;
        await AbandonAsync(secondId);
        using (var noReason = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
               {
                   ["planId"] = secondId, ["status"] = "verified", ["sessionId"] = "mcp-sess",
                   ["by"] = "mcp-actor", ["note"] = ""
               })))
        {
            Assert.False(noReason.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("requires a reason", noReason.RootElement.GetProperty("error").GetString());
        }
        using (var targetDone = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
               {
                   ["planId"] = secondId, ["status"] = "done", ["sessionId"] = "mcp-sess",
                   ["by"] = "mcp-actor", ["note"] = "try done"
               })))
        {
            Assert.False(targetDone.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("cannot restore to 'done'",
                targetDone.RootElement.GetProperty("error").GetString());
        }
        Assert.Equal("abandoned", (await app.GetPlanAsync(secondId)).GetProperty("status").GetString());
    }

    private async Task<(string WorkerId, string RepoId, string PlanId, string RootPath)> SeedSpokeAsync(
        string workerName, string repoName, string planId, string slug, string status, string markdown)
    {
        var identities = app.Get<IdentityService>();
        var workers = app.Get<WorkerService>();
        var username = "spoke-" + Guid.NewGuid().ToString("N")[..8];
        var identity = await identities.CreateIdentityAsync(username, "pw-" + username, "worker");
        var worker = await workers.EnsureForIdentityAsync(identity.Id);
        await workers.RegisterAsync(worker.Id, new RegisterRequest(workerName, "test-machine", "1.0.0",
            [new Capability("plan-engine", repositories: [repoName])]));

        var rootPath = Path.Combine(app.RootDir, "spoke-" + Guid.NewGuid().ToString("N")[..6], repoName);
        Directory.CreateDirectory(Path.Combine(rootPath, "docs", "plans"));
        var repoId = PlanSlug.ForRootPath(rootPath);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            repos: [new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = rootPath }],
            plans:
            [
                new WorkerPlanRow
                {
                    WorkerId = worker.Id, Id = planId, Slug = slug, Name = "Spoke plan",
                    RepositoryId = repoId, FilePath = $"docs/plans/{slug}.md", Status = status,
                    Priority = 3, SessionExternalId = "sess_spoke", ContentHash = "h",
                    Checked = 1, Total = 3, Version = 2,
                    CreatedAt = now - 1000, UpdatedAt = now, Markdown = markdown
                }
            ],
            history: [], sessions: [], lessons: [], eventTail: []);
        return (worker.Id, repoId, planId, rootPath);
    }

    [Fact]
    public async Task SpokeProjectedAbandonedPlan_RoutesRestoreAndRefusesInvalidBeforeQueueing()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var planId = "spoke-restore-" + suffix;
        var slug = "spoke-restore-" + suffix;
        var (workerId, _, _, _) = await SeedSpokeAsync("legion-restore-" + suffix,
            "restore-repo-" + suffix, planId, slug, "abandoned",
            "# Spoke restore\n\n## Goal\nRestore.\n");

        await using var client = await ConnectAsync();
        using (var routed = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
               {
                   ["planId"] = planId, ["status"] = "verified", ["sessionId"] = "spoke-restore-sess",
                   ["by"] = "spoke-restore-actor", ["note"] = "landed 8d8efe593; proof passed",
                   ["harness"] = "dsh"
               })))
        {
            Assert.True(routed.RootElement.GetProperty("ok").GetBoolean(), routed.RootElement.ToString());
            Assert.True(routed.RootElement.GetProperty("routed").GetBoolean());
            Assert.Equal(workerId, routed.RootElement.GetProperty("workerId").GetString());
            Assert.Equal("verified", routed.RootElement.GetProperty("status").GetString());
            var commandId = routed.RootElement.GetProperty("commandId").GetString()!;
            var row = await app.Get<IWorkerStore>().GetCommandAsync(commandId);
            Assert.NotNull(row);
            Assert.Equal(AgentHqContract.CommandKindPlan, row!.Kind);
            using var payload = JsonDocument.Parse(row.Payload);
            var p = payload.RootElement;
            Assert.True(p.GetProperty("restore").GetBoolean());
            Assert.Equal("verified", p.GetProperty("restoreStatus").GetString());
            Assert.Equal(slug, p.GetProperty("slug").GetString());
            Assert.Equal("restore-repo-" + suffix, p.GetProperty("repoName").GetString());
            Assert.Equal("landed 8d8efe593; proof passed", p.GetProperty("note").GetString());
            Assert.Equal("spoke-restore-actor", p.GetProperty("actorType").GetString());
            Assert.Equal("spoke-restore-sess", p.GetProperty("sessionId").GetString());
            Assert.Equal("local", p.GetProperty("harness").GetString()); // server-resolved loopback harness
        }

        // A disallowed target on the abandoned projection is refused before any command queues.
        using (var targetDone = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
               {
                   ["planId"] = planId, ["status"] = "done", ["sessionId"] = "spoke-restore-sess",
                   ["by"] = "spoke-restore-actor", ["note"] = "try done"
               })))
        {
            Assert.False(targetDone.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("cannot restore to 'done'",
                targetDone.RootElement.GetProperty("error").GetString());
            Assert.False(targetDone.RootElement.TryGetProperty("commandId", out _));
        }

        // A projected row that is not abandoned is refused at the hub.
        var activeId = "spoke-active-" + suffix;
        await SeedSpokeAsync("legion-restore-active-" + suffix, "restore-active-" + suffix,
            activeId, "spoke-active-" + suffix, "refining",
            "# Spoke active\n\n## Goal\nNot abandoned.\n");
        using (var notAbandoned = Json(await client.CallToolAsync("restore_plan", new Dictionary<string, object?>
               {
                   ["planId"] = activeId, ["status"] = "verified", ["sessionId"] = "spoke-restore-sess",
                   ["by"] = "spoke-restore-actor", ["note"] = "not abandoned"
               })))
        {
            Assert.False(notAbandoned.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("only revives an abandoned plan",
                notAbandoned.RootElement.GetProperty("error").GetString());
            Assert.False(notAbandoned.RootElement.TryGetProperty("commandId", out _));
        }
    }
}
