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

/// <summary>Pure rules for plan-report-metadata: document parser, validation, summary
/// fallback inputs, and the merge contract (declared fields only).</summary>
public class PlanReportMetadataPureTests
{
    [Fact]
    public void Title_From_First_H1_And_Fallback_Truncation()
    {
        Assert.Equal("My Report Plan", PlanDocument.Title("# My Report Plan\n\n## Summary\nx"));
        Assert.Null(PlanDocument.Title("## No H1\n\nbody"));
        Assert.Null(PlanDocument.Title("```\n# not a heading\n```"));
        Assert.Equal("real", PlanDocument.Title("```\n# not a heading\n```\n# real"));
        var longTitle = "# " + new string('t', 250);
        var parsed = PlanDocument.Title(longTitle);
        Assert.NotNull(parsed);
        Assert.Equal(PlanMetadataLimits.TitleMax, parsed!.Length);
    }

    [Fact]
    public void Document_Metadata_Parses_Header_Block_And_Dependencies_Section()
    {
        var md = """
            Worktree: demo · Branch: zcode/demo · Started: 2026-12-27
            Summary: One-line author summary.
            User impact: Andy can read the report in one call.
            Origin: QA finding F63.2
            Depends on: dep-a, `dep-b`
            Supersedes: old-plan
            Waiting on: Andy

            # Demo title

            ## Steps
            - [ ] one
            """;
        var meta = PlanDocument.Metadata(md);
        Assert.Equal("Demo title", meta.Title);
        Assert.True(meta.DeclaresSummary);
        Assert.Equal("One-line author summary.", meta.Summary);
        Assert.True(meta.DeclaresUserImpact);
        Assert.Equal("Andy can read the report in one call.", meta.UserImpact);
        Assert.True(meta.DeclaresOrigin);
        Assert.Equal("QA finding F63.2", meta.Origin);
        Assert.True(meta.DeclaresWaitingOn);
        Assert.Equal("Andy", meta.WaitingOn);
        Assert.True(meta.DeclaresDependsOn);
        Assert.Equal(new[] { "dep-a", "dep-b" }, meta.DependsOn);
        Assert.True(meta.DeclaresSupersedes);
        Assert.Equal(new[] { "old-plan" }, meta.Supersedes);
        Assert.False(meta.DeclaresSupersededBy);

        var section = """
            # Plan

            ## Dependencies
            - dep-a — needs the schema
            - dep-b
            - dep-c, dep-d

            ## Steps
            - [ ] one
            """;
        var sec = PlanDocument.Metadata(section);
        Assert.True(sec.DeclaresDependsOn);
        Assert.Equal(new[] { "dep-a", "dep-b", "dep-c", "dep-d" }, sec.DependsOn);

        // A document declaring no metadata leaves every field untouched.
        var bare = PlanDocument.Metadata("# Bare\n\n## Goal\nDo it.\n");
        Assert.False(bare.DeclaresSummary);
        Assert.False(bare.DeclaresUserImpact);
        Assert.False(bare.DeclaresDependsOn);
        Assert.Null(bare.Title is null ? "fallback" : null);
        Assert.Equal("Bare", bare.Title);
    }

    [Fact]
    public void Explicit_Validation_Refuses_OverLength_And_Normalizes_WaitingOn_Harness()
    {
        Assert.Equal("x", PlanMetadataValidation.ValidateTitle("  x  "));
        Assert.Null(PlanMetadataValidation.ValidateTitle("   "));
        Assert.Throws<ArgumentException>(() => PlanMetadataValidation.ValidateTitle(new string('a', PlanMetadataLimits.TitleMax + 1)));
        Assert.Throws<ArgumentException>(() => PlanMetadataValidation.ValidateSummary(new string('a', PlanMetadataLimits.SummaryMax + 1)));
        Assert.Throws<ArgumentException>(() => PlanMetadataValidation.ValidateUserImpact(new string('a', PlanMetadataLimits.UserImpactMax + 1)));
        Assert.Throws<ArgumentException>(() => PlanMetadataValidation.ValidateOrigin(new string('a', PlanMetadataLimits.OriginMax + 1)));

        Assert.Equal("andy", PlanWaitingOn.Normalize(" ANDY "));
        Assert.Equal("agent", PlanWaitingOn.Normalize("Agent"));
        Assert.Equal("external", PlanWaitingOn.Normalize("external"));
        Assert.Null(PlanWaitingOn.Normalize(""));
        var ex = Assert.Throws<ArgumentException>(() => PlanWaitingOn.Normalize("boss"));
        Assert.Contains("andy|agent|external", ex.Message);

        Assert.Equal("unknown", PlanHarness.Normalize(null));
        Assert.Equal("unknown", PlanHarness.Normalize("  "));
        Assert.Equal("dsh", PlanHarness.Normalize(" DSH "));
    }
}

public sealed class ReportMetadataApp : AgentHQApp
{
    public ReportMetadataApp() { StartWatchers = false; }
}

public class PlanReportMetadataTests(ReportMetadataApp app) : IClassFixture<ReportMetadataApp>
{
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

    private async Task<JsonElement> SubmitAsync(string repoRef, string name, string markdown)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new { repo = repoRef, name, markdown });
        Assert.True(resp.IsSuccessStatusCode, $"{resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task MoveAsync(string id, params string[] commands)
    {
        foreach (var command in commands)
        {
            var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
                new { command, note = "", by = "andy" });
            Assert.True(resp.IsSuccessStatusCode, $"/plan {command}: {resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        }
    }

    private static string HeaderMarkdown(string body = "Body.") => $"""
        Worktree: report-demo · Branch: zcode/report-demo · Started: 2026-12-27
        Summary: Author summary line.
        User impact: The morning report is one read instead of many.
        Origin: QA finding F63.2

        # Report Demo Title

        ## Goal
        {body}

        ## Steps
        - [ ] one
        - [ ] two

        ## Verification Criteria
        - tests pass

        ## Documentation
        README

        ## Status Log
        """;

    [Fact]
    public async Task Title_Summary_Origin_Relationships_Round_Trip_And_Merge()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var dep = await SubmitAsync(repoId, "dependency plan", "# Dependency Plan\n\n## Goal\nx\n");
        var old = await SubmitAsync(repoId, "old plan", "# Old Plan\n\n## Goal\nx\n");
        var depSlug = dep.GetProperty("slug").GetString()!;
        var oldSlug = old.GetProperty("slug").GetString()!;

        var markdown = HeaderMarkdown() + "\n";
        // Insert relationship header lines before the first ## section.
        markdown = markdown.Replace("Origin: QA finding F63.2", $"Origin: QA finding F63.2\nDepends on: {depSlug}\nSupersedes: {oldSlug}\nWaiting on: Andy");
        var created = await SubmitAsync(repoId, "report metadata plan", markdown);
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("Report Demo Title", created.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", created.GetProperty("summary").GetString());
        Assert.Equal("The morning report is one read instead of many.", created.GetProperty("userImpact").GetString());
        Assert.Equal("QA finding F63.2", created.GetProperty("origin").GetString());
        Assert.Equal("andy", created.GetProperty("waitingOn").GetString());

        var detail = await app.GetPlanAsync(id);
        Assert.Equal("Report Demo Title", detail.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", detail.GetProperty("summary").GetString());
        Assert.Equal("The morning report is one read instead of many.", detail.GetProperty("userImpact").GetString());
        Assert.Equal(dep.GetProperty("id").GetString(),
            detail.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal(old.GetProperty("id").GetString(),
            detail.GetProperty("supersedes").EnumerateArray().Single().GetProperty("id").GetString());
        var oldDetail = await app.GetPlanAsync(oldSlug is null ? "" : old.GetProperty("id").GetString()!);
        Assert.Equal(id, oldDetail.GetProperty("supersededBy").EnumerateArray().Single().GetProperty("id").GetString());
        // Unblocks is the inverse of dependsOn.
        var depDetail = await app.GetPlanAsync(dep.GetProperty("id").GetString()!);
        Assert.Equal(id, depDetail.GetProperty("unblocks").EnumerateArray().Single().GetProperty("id").GetString());

        // List and overview carry title/summary/userImpact/relationships/waitingOn.
        var list = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal("Report Demo Title", row.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", row.GetProperty("summary").GetString());
        Assert.Equal("andy", row.GetProperty("waitingOn").GetString());
        Assert.Equal(dep.GetProperty("id").GetString(),
            row.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        Assert.Contains(overview.GetProperty("plans").GetProperty("submitted").EnumerateArray(),
            p => p.GetProperty("id").GetString() == id && p.GetProperty("title").GetString() == "Report Demo Title");
        await using var mcpRead = await ConnectMcpAsync();
        using var mcpList = JsonDocument.Parse(McpText(await mcpRead.CallToolAsync("list_plans",
            new Dictionary<string, object?> { ["repo"] = "", ["status"] = "" })));
        var mcpRow = mcpList.RootElement.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal("Report Demo Title", mcpRow.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", mcpRow.GetProperty("summary").GetString());
        Assert.Equal("The morning report is one read instead of many.", mcpRow.GetProperty("userImpact").GetString());
        Assert.Equal(dep.GetProperty("id").GetString(),
            mcpRow.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
        using var mcpDetail = JsonDocument.Parse(McpText(await mcpRead.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = id })));
        Assert.Equal("Report Demo Title", mcpDetail.RootElement.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", mcpDetail.RootElement.GetProperty("summary").GetString());
        Assert.Equal(old.GetProperty("id").GetString(),
            mcpDetail.RootElement.GetProperty("supersedes").EnumerateArray().Single().GetProperty("id").GetString());
        var dashboard = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard");
        Assert.True(dashboard.TryGetProperty("queued", out _));

        // Explicit metadata write through MCP; harness recorded in history + event.
        await using var client = await ConnectMcpAsync();
        using var setDoc = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_metadata",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["title"] = "Explicit Title",
                ["summary"] = "Explicit summary stays.", ["userImpact"] = "Explicit impact.",
                ["origin"] = "Andy request 2026-12-27", ["waitingOn"] = "agent",
                ["harness"] = "dsh", ["note"] = "authored metadata"
            })));
        Assert.True(setDoc.RootElement.GetProperty("ok").GetBoolean(), setDoc.RootElement.ToString());
        Assert.Equal("Explicit Title", setDoc.RootElement.GetProperty("title").GetString());

        // A later document parse with NO Summary/Origin declarations does not revert the
        // explicit writes; a declared User impact DOES update.
        var updatedMd = HeaderMarkdown("updated body")
            .Replace("User impact: The morning report is one read instead of many.",
                "User impact: Documented impact wins.");
        updatedMd = updatedMd.Replace("Summary: Author summary line.\n", "");
        updatedMd = updatedMd.Replace("Origin: QA finding F63.2\n", "");
        (await app.Client.PutAsJsonAsync($"/plans/{id}/content", new { markdown = updatedMd }))
            .EnsureSuccessStatusCode();
        var after = await app.GetPlanAsync(id);
        Assert.Equal("Explicit summary stays.", after.GetProperty("summary").GetString());
        Assert.Equal("Andy request 2026-12-27", after.GetProperty("origin").GetString());
        Assert.Equal("Documented impact wins.", after.GetProperty("userImpact").GetString());
        // Metadata still survives name fallback title? Explicit title stays because no H1? The doc keeps H1.
        Assert.Equal("Report Demo Title", after.GetProperty("title").GetString());

        var history = after.GetProperty("history").EnumerateArray().ToList();
        var metaRow = history.Single(h => h.GetProperty("command").GetString() == "metadata");
        Assert.Equal("local", metaRow.GetProperty("actorHarness").GetString()); // client-supplied harness ignored
        Assert.Equal("authored metadata", metaRow.GetProperty("note").GetString());

        // Validation: over-long summary and invalid waitingOn refused; unresolved slug warned.
        using var badSummary = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_metadata",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["summary"] = new string('s', PlanMetadataLimits.SummaryMax + 1)
            })));
        Assert.False(badSummary.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("240", badSummary.RootElement.GetProperty("error").GetString());
        using var badWaiting = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_metadata",
            new Dictionary<string, object?> { ["planId"] = id, ["waitingOn"] = "boss" })));
        Assert.False(badWaiting.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("andy|agent|external", badWaiting.RootElement.GetProperty("error").GetString());
        using var unresolved = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_metadata",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["dependsOn"] = "no-such-slug"
            })));
        Assert.True(unresolved.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(unresolved.RootElement.GetProperty("warnings").EnumerateArray(),
            w => w.GetString()!.Contains("no-such-slug"));
        Assert.Empty((await app.GetPlanAsync(id)).GetProperty("dependsOn").EnumerateArray());

        // REST metadata validation (422, never truncated).
        var longTitle = await app.Client.PatchAsJsonAsync($"/plans/{id}/metadata",
            new { title = new string('t', PlanMetadataLimits.TitleMax + 1) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, longTitle.StatusCode);
        var restMeta = await app.Client.PatchAsJsonAsync($"/plans/{id}/metadata",
            new { origin = "REST origin", dependsOn = new[] { depSlug } });
        Assert.Equal(HttpStatusCode.OK, restMeta.StatusCode);
        var restAfter = await app.GetPlanAsync(id);
        Assert.Equal("REST origin", restAfter.GetProperty("origin").GetString());
        Assert.Equal(dep.GetProperty("id").GetString(),
            restAfter.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
    }

    [Fact]
    public async Task Metadata_And_Relationships_Survive_Spoke_Snapshot_RoundTrip()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var dep = await SubmitAsync(repoId, "snap dep", "# Snap Dep\n\n## Goal\nx\n");
        var md = HeaderMarkdown().Replace("Origin: QA finding F63.2",
            $"Origin: QA finding F63.2\nDepends on: {dep.GetProperty("slug").GetString()}\nWaiting on: external");
        var created = await SubmitAsync(repoId, "snap meta", md);
        var planId = created.GetProperty("id").GetString()!;

        var builder = new AgentHQ.Api.Spoke.SpokeSnapshotBuilder(
            app.Get<IPlanStore>(), app.Get<ISessionStore>(), app.Get<IRepositoryStore>(),
            app.Get<AgentHQ.Infrastructure.Events.IEventStore>(),
            path => File.Exists(path) ? File.ReadAllText(path) : null);
        var (snapshot, _) = await builder.BuildAsync("worker-report-test");
        var serialized = snapshot.plans.Single(p => p.plan.GetProperty("id").GetString() == planId);
        var projected = JsonSerializer.Deserialize<WorkerPlanRow>(serialized.plan.GetRawText(), Dtos.Json)!;
        Assert.Equal("Report Demo Title", projected.Title);
        Assert.Equal("Author summary line.", projected.Summary);
        Assert.Equal("The morning report is one read instead of many.", projected.UserImpact);
        Assert.Equal("QA finding F63.2", projected.Origin);
        Assert.Equal("external", projected.WaitingOn);
        Assert.Contains(dep.GetProperty("id").GetString()!, projected.DependsOn);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var identity = await app.Get<IdentityService>()
            .CreateIdentityAsync("report-worker-" + suffix, "pw-report-worker", AgentHQ.Core.Auth.AuthRoles.Worker);
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        projected.WorkerId = worker.Id;
        projected.RepositoryId = PlanSlug.ForRootPath("/spoke/" + suffix);
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = "report-repo-" + suffix, RootPath = "/spoke/" + suffix }],
            [projected], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        var rest = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = rest.EnumerateArray().Single(p => p.GetProperty("id").GetString() == planId);
        Assert.Equal("Report Demo Title", row.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", row.GetProperty("summary").GetString());
        Assert.Equal("The morning report is one read instead of many.", row.GetProperty("userImpact").GetString());
        Assert.Equal("external", row.GetProperty("waitingOn").GetString());
        Assert.Equal(dep.GetProperty("id").GetString(),
            row.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
    }

    [Fact]
    public async Task Blocked_Reason_WaitingOn_And_Summary_Counts_Work_Rest_Mcp()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "blocked report", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;

        // Block through REST with reason + waitingOn.
        var blocked = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
        {
            blocked = true, blockedReason = "waiting on API credentials", waitingOn = "ANDY",
            by = "andy", harness = "cursor", note = "blocked note"
        });
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        var bdoc = await blocked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("waiting on API credentials", bdoc.GetProperty("blockedReason").GetString());
        Assert.Equal("andy", bdoc.GetProperty("waitingOn").GetString());

        var row = (await app.Client.GetFromJsonAsync<JsonElement>("/plans")).EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == id);
        Assert.True(row.GetProperty("blocked").GetBoolean());
        Assert.Equal("waiting on API credentials", row.GetProperty("blockedReason").GetString());
        Assert.Equal("andy", row.GetProperty("waitingOn").GetString());

        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        var ob = overview.GetProperty("blocked").EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal("waiting on API credentials", ob.GetProperty("blockedReason").GetString());
        Assert.Equal("andy", ob.GetProperty("waitingOn").GetString());
        Assert.True(overview.GetProperty("waitingOn").GetProperty("andy").GetInt32() >= 1);

        // Invalid waitingOn refused clearly (REST 422 + MCP ok=false).
        var bad = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
        {
            blocked = true, blockedReason = "x", waitingOn = "boss", by = "andy"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Contains("andy|agent|external",
            (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        await using var client = await ConnectMcpAsync();
        using var badMcp = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_blocked",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["blocked"] = true, ["reason"] = "x", ["waitingOn"] = "boss",
                ["sessionId"] = "", ["by"] = "", ["note"] = ""
            })));
        Assert.False(badMcp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("andy|agent|external", badMcp.RootElement.GetProperty("error").GetString());

        // MCP blocked path with harness updates waitingOn; listing and overview agree.
        using var setBlocked = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_blocked",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["blocked"] = true, ["reason"] = "needs fixture",
                ["waitingOn"] = "external", ["sessionId"] = "ses-block", ["by"] = "",
                ["note"] = "waiting", ["harness"] = "glm"
            })));
        // Already blocked => same-flag refusal is clear.
        Assert.False(setBlocked.RootElement.GetProperty("ok").GetBoolean());
        // Invalid waitingOn on UNBLOCK is a clear error too, never silently ignored, and the
        // plan stays blocked (REST + MCP).
        var badUnblockRest = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
        {
            blocked = false, waitingOn = "boss", by = "andy"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badUnblockRest.StatusCode);
        Assert.Contains("andy|agent|external",
            (await badUnblockRest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        using var badUnblockMcp = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_blocked",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["blocked"] = false, ["reason"] = "", ["waitingOn"] = "boss",
                ["sessionId"] = "", ["by"] = "", ["note"] = ""
            })));
        Assert.False(badUnblockMcp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("andy|agent|external", badUnblockMcp.RootElement.GetProperty("error").GetString());
        Assert.True((await app.GetPlanAsync(id)).GetProperty("blocked").GetBoolean());

        var unblockOk = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new { blocked = false, by = "andy" });
        Assert.Equal(HttpStatusCode.OK, unblockOk.StatusCode);
        // The plan wording's blockedReason argument is accepted (reason stays an alias).
        using var setBlocked2 = JsonDocument.Parse(McpText(await client.CallToolAsync("set_plan_blocked",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["blocked"] = true, ["reason"] = "", ["blockedReason"] = "needs fixture",
                ["waitingOn"] = "external", ["sessionId"] = "ses-block", ["by"] = "",
                ["note"] = "waiting", ["harness"] = "glm"
            })));
        Assert.True(setBlocked2.RootElement.GetProperty("ok").GetBoolean(), setBlocked2.RootElement.ToString());
        Assert.Equal("external", setBlocked2.RootElement.GetProperty("waitingOn").GetString());
        var after = await app.GetPlanAsync(id);
        Assert.Equal("needs fixture", after.GetProperty("blockedReason").GetString());
        Assert.Equal("external", after.GetProperty("waitingOn").GetString());
        var history = after.GetProperty("history").EnumerateArray().ToList();
        Assert.Contains(history, h => h.GetProperty("command").GetString() == "block"
            && h.GetProperty("actorHarness").GetString() == "local");

        // Unblocking clears reason and waitingOn (documented behaviour).
        var unblocked = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { blocked = false, note = "cleared", by = "andy" });
        Assert.Equal(HttpStatusCode.OK, unblocked.StatusCode);
        var afterUnblock = await app.GetPlanAsync(id);
        Assert.False(afterUnblock.TryGetProperty("waitingOn", out _));
        Assert.False(afterUnblock.TryGetProperty("blockedReason", out _));
    }

    [Fact]
    public async Task Done_Facts_Set_Clear_And_Never_Inferred()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "outcome facts", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        await MoveAsync(id, "start", "review", "implement", "implemented", "verify");
        var verifiedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var doneAt = DateTimeOffset.UtcNow.AddMinutes(-2);

        // Verified transition with supplied facts.
        var verify = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
        {
            status = "verified", by = "linda", note = "criteria checked", harness = "dsh",
            verifiedBy = "linda", verifiedAt
        });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var verified = await app.GetPlanAsync(id);
        Assert.Equal("linda", verified.GetProperty("verifiedBy").GetString());
        Assert.Equal(verifiedAt.ToUnixTimeMilliseconds(),
            verified.GetProperty("verifiedAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.False(verified.TryGetProperty("doneAt", out _));

        // Done facts only apply to done; doneAt/landed/deployed recorded only when supplied.
        var badDone = await app.Client.PostAsJsonAsync($"/plans/{id}/outcome", new
        {
            landedSha = "abc1234", by = "linda"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badDone.StatusCode);

        var done = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
        {
            status = "done", by = "andy", harness = "cursor",
            landedSha = "abcdef1234567890", deployedSha = "fedcba0987654321",
            deployRunId = "run-42", doneAt
        });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var doneDetail = await app.GetPlanAsync(id);
        Assert.Equal("done", doneDetail.GetProperty("status").GetString());
        Assert.Equal("linda", doneDetail.GetProperty("verifiedBy").GetString()); // preserved
        Assert.Equal("abcdef1234567890", doneDetail.GetProperty("landedSha").GetString());
        Assert.Equal("fedcba0987654321", doneDetail.GetProperty("deployedSha").GetString());
        Assert.Equal("run-42", doneDetail.GetProperty("deployRunId").GetString());
        Assert.Equal(doneAt.ToUnixTimeMilliseconds(),
            doneDetail.GetProperty("doneAt").GetDateTimeOffset().ToUnixTimeMilliseconds());

        // Facts-only record_plan_outcome through MCP updates supplied fields, keeps others.
        await using var client = await ConnectMcpAsync();
        using var outcomeDoc = JsonDocument.Parse(McpText(await client.CallToolAsync("record_plan_outcome",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "", ["verifiedBy"] = "", ["verifiedAt"] = "",
                ["landedSha"] = "", ["deployedSha"] = "1111222233334444", ["deployRunId"] = "run-43",
                ["doneAt"] = "", ["sessionId"] = "", ["by"] = "", ["note"] = "deployed"
            })));
        Assert.True(outcomeDoc.RootElement.GetProperty("ok").GetBoolean(), outcomeDoc.RootElement.ToString());
        var afterOutcome = await app.GetPlanAsync(id);
        Assert.Equal("abcdef1234567890", afterOutcome.GetProperty("landedSha").GetString());
        Assert.Equal("1111222233334444", afterOutcome.GetProperty("deployedSha").GetString());
        Assert.Equal("run-43", afterOutcome.GetProperty("deployRunId").GetString());

        // MCP record_plan_outcome with a target status follows the same state machine.
        {
            var plan2 = await SubmitAsync(repoId, "outcome transition", AgentHQApp.PlanMarkdown());
            var id2 = plan2.GetProperty("id").GetString()!;
            await MoveAsync(id2, "start", "review");
            using var rec = JsonDocument.Parse(McpText(await client.CallToolAsync("record_plan_outcome",
                new Dictionary<string, object?>
                {
                    ["planId"] = id2, ["status"] = "abandoned",
                    ["verifiedBy"] = "", ["verifiedAt"] = "", ["landedSha"] = "",
                    ["deployedSha"] = "", ["deployRunId"] = "", ["doneAt"] = "",
                    ["sessionId"] = "", ["by"] = "", ["note"] = "superseded"
                })));
            Assert.True(rec.RootElement.GetProperty("ok").GetBoolean(), rec.RootElement.ToString());
            Assert.Equal("abandoned", (await app.GetPlanAsync(id2)).GetProperty("status").GetString());
        }

        // Leaving a terminal status clears the terminal-only facts.
        var deferred = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { status = "deferred", by = "andy", note = "reopened" });
        Assert.Equal(HttpStatusCode.OK, deferred.StatusCode);
        var cleared = await app.GetPlanAsync(id);
        Assert.Equal("deferred", cleared.GetProperty("status").GetString());
        Assert.False(cleared.TryGetProperty("verifiedBy", out _));
        Assert.False(cleared.TryGetProperty("verifiedAt", out _));
        Assert.False(cleared.TryGetProperty("landedSha", out _));
        Assert.False(cleared.TryGetProperty("deployedSha", out _));
        Assert.False(cleared.TryGetProperty("deployRunId", out _));
        Assert.False(cleared.TryGetProperty("doneAt", out _));
    }

    [Fact]
    public async Task Event_Shape_Harness_Note_And_Bulk_Supersede_Typing()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "event shape", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        await using var client = await ConnectMcpAsync();

        var seq = await app.LastSeqAsync();
        using var response = JsonDocument.Parse(McpText(await client.CallToolAsync("update_plan_status",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "refining", ["sessionId"] = "ses-shape",
                ["by"] = "openclaw", ["note"] = "line one\nline two", ["harness"] = "dsh"
            })));
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean(), response.RootElement.ToString());
        var events = await app.EventsSinceAsync(seq);
        var evt = events.Single(e => e.Type == EventTypes.PlanStatusChanged);
        var p = evt.Payload;
        Assert.Equal(evt.Seq, p.GetProperty("seq").GetInt64());
        Assert.True(p.TryGetProperty("at", out _));
        Assert.Equal(EventTypes.PlanStatusChanged, p.GetProperty("type").GetString());
        Assert.Equal(id, p.GetProperty("planId").GetString());
        Assert.Equal("event-shape", p.GetProperty("slug").GetString());
        Assert.Equal("submitted", p.GetProperty("fromStatus").GetString());
        Assert.Equal("refining", p.GetProperty("toStatus").GetString());
        Assert.Equal("ses-shape", p.GetProperty("actor").GetString());
        Assert.Equal("local", p.GetProperty("actorHarness").GetString()); // client-supplied harness ignored
        Assert.Equal("line one line two", p.GetProperty("note").GetString());

        // Omitted harness on a loopback call => local on history and event (never unknown).
        using var first = JsonDocument.Parse(McpText(await client.CallToolAsync("update_plan_status",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["status"] = "in_review", ["sessionId"] = "",
                ["by"] = "openclaw", ["note"] = ""
            })));
        Assert.True(first.RootElement.GetProperty("ok").GetBoolean(), first.RootElement.ToString());
        var hist = (await app.GetPlanAsync(id)).GetProperty("history").EnumerateArray().ToList();
        Assert.Equal("local", hist.Last().GetProperty("actorHarness").GetString());

        // Blocked/unblocked events carry the same envelope + harness + one-line note.
        var blockSeq = await app.LastSeqAsync();
        var block = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
        {
            blocked = true, blockedReason = "needs owner", by = "andy", harness = "cursor", note = "blocked note"
        });
        Assert.Equal(HttpStatusCode.OK, block.StatusCode);
        var blockedEvt = (await app.EventsSinceAsync(blockSeq)).Single(e => e.Type == EventTypes.PlanBlocked);
        var bp = blockedEvt.Payload;
        Assert.Equal(blockedEvt.Seq, bp.GetProperty("seq").GetInt64());
        Assert.Equal(id, bp.GetProperty("planId").GetString());
        Assert.Equal("in_review", bp.GetProperty("fromStatus").GetString());
        Assert.Equal("in_review", bp.GetProperty("toStatus").GetString());
        Assert.Equal("local", bp.GetProperty("actorHarness").GetString());
        Assert.Equal("blocked note", bp.GetProperty("note").GetString());

        // Claim tool accepts optional harness; event and history record it explicitly.
        var claimSeq = await app.LastSeqAsync();
        using var claimResult = JsonDocument.Parse(McpText(await client.CallToolAsync("claim_plan",
            new Dictionary<string, object?>
            {
                ["planId"] = id, ["sessionId"] = "ses-claim", ["worktree"] = "",
                ["branch"] = "", ["note"] = "claiming", ["harness"] = "grok"
            })));
        Assert.True(claimResult.RootElement.GetProperty("ok").GetBoolean(), claimResult.RootElement.ToString());
        var claimedEvt = (await app.EventsSinceAsync(claimSeq)).Single(e => e.Type == EventTypes.PlanClaimed);
        Assert.Equal("local", claimedEvt.Payload.GetProperty("actorHarness").GetString());
        var claimHistory = (await app.GetPlanAsync(id)).GetProperty("history").EnumerateArray()
            .Last(h => h.GetProperty("command").GetString() == "claim");
        Assert.Equal("local", claimHistory.GetProperty("actorHarness").GetString());

        // Supersede housekeeping emits plan.superseded (not a fake status change).
        var successor = await SubmitAsync(repoId, "successor plan", AgentHQApp.PlanMarkdown());
        var successorSlug = successor.GetProperty("slug").GetString()!;
        var supSeq = await app.LastSeqAsync();
        var setSup = await app.Client.PatchAsJsonAsync($"/plans/{successor.GetProperty("id").GetString()}/metadata",
            new { supersedes = new[] { plan.GetProperty("slug").GetString()! }, harness = "dsh", note = "replaced" });
        Assert.Equal(HttpStatusCode.OK, setSup.StatusCode);
        var supEvents = await app.EventsSinceAsync(supSeq);
        var supEvt = supEvents.Single(e => e.Type == EventTypes.PlanSuperseded);
        Assert.Equal(id, supEvt.Payload.GetProperty("planId").GetString());
        Assert.True(supEvt.Payload.GetProperty("bulk").GetBoolean());
        Assert.Equal(successorSlug, supEvt.Payload.GetProperty("supersededBy").GetProperty("slug").GetString());

        // Archive close is housekeeping too: plan.bulk_status_changed, never plan.status_changed.
        var archivePlan = await SubmitAsync(repoId, "archive bulk", AgentHQApp.PlanMarkdown());
        var archiveId = archivePlan.GetProperty("id").GetString()!;
        var archiveSlug = archivePlan.GetProperty("slug").GetString()!;
        // Find the actual file from GET detail.
        var archiveDetail = await app.GetPlanAsync(archiveId);
        var actualFile = archiveDetail.GetProperty("file").GetString()!;
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(actualFile)!, "done"));
        var archivedPath = Path.Combine(Path.GetDirectoryName(actualFile)!, "done", Path.GetFileName(actualFile));
        File.Move(actualFile, archivedPath);
        var closeSeq = await app.LastSeqAsync();
        var close = await app.Client.PostAsJsonAsync($"/plans/{archiveId}/close-archived",
            new { by = "reconcile", note = "already archived" });
        Assert.True(close.IsSuccessStatusCode, await close.Content.ReadAsStringAsync());
        var closeEvents = await app.EventsSinceAsync(closeSeq);
        var bulkEvt = closeEvents.Single(e => e.Type == EventTypes.PlanBulkStatusChanged);
        Assert.True(bulkEvt.Payload.GetProperty("bulk").GetBoolean());
        Assert.Equal("done", bulkEvt.Payload.GetProperty("toStatus").GetString());
        Assert.DoesNotContain(closeEvents, e => e.Type == EventTypes.PlanStatusChanged
            && e.Payload.TryGetProperty("planId", out var pid) && pid.GetString() == archiveId);
    }

    [Fact]
    public async Task Daily_Digest_Window_Ordering_Housekeeping_And_Validation()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var planA = await SubmitAsync(repoId, "digest alpha", HeaderMarkdown("alpha"));
        var planB = await SubmitAsync(repoId, "digest beta", HeaderMarkdown("beta"));
        var aId = planA.GetProperty("id").GetString()!;
        var bId = planB.GetProperty("id").GetString()!;
        var slugA = planA.GetProperty("slug").GetString()!;
        var slugB = planB.GetProperty("slug").GetString()!;

        var since = DateTimeOffset.UtcNow.AddSeconds(-2);
        await MoveAsync(bId, "start");
        await MoveAsync(aId, "start");
        var until = DateTimeOffset.UtcNow.AddSeconds(2);

        await using var client = await ConnectMcpAsync();
        using var doc = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = since.ToString("O"), ["until"] = until.ToString("O")
            })));
        Assert.True(doc.RootElement.TryGetProperty("items", out var items), doc.RootElement.ToString());
        var list = items.EnumerateArray().ToList();
        var aItem = list.First(i => i.GetProperty("planId").GetString() == aId);
        var bItem = list.First(i => i.GetProperty("planId").GetString() == bId);
        Assert.Equal("Report Demo Title", aItem.GetProperty("title").GetString());
        Assert.Equal("Author summary line.", aItem.GetProperty("summary").GetString());
        Assert.Equal("The morning report is one read instead of many.", aItem.GetProperty("userImpact").GetString());
        Assert.Equal("refining", aItem.GetProperty("transition").GetProperty("toStatus").GetString());
        Assert.Equal("submitted", aItem.GetProperty("transition").GetProperty("fromStatus").GetString());
        Assert.False(aItem.GetProperty("housekeeping").GetBoolean());
        Assert.False(aItem.TryGetProperty("content", out _));
        Assert.Equal("refining", aItem.GetProperty("status").GetString());
        // Ordering: time then slug; B happened first.
        Assert.True(list.IndexOf(bItem) < list.IndexOf(aItem), "expected beta before alpha by time");
        // Deterministic ordering key check: non-decreasing (at, slug).
        var keys = list.Select(i => (at: i.GetProperty("transition").GetProperty("at").GetDateTimeOffset(),
            slug: i.GetProperty("slug").GetString()!)).ToList();
        for (var i = 1; i < keys.Count; i++)
        {
            var cmp = keys[i - 1].at.CompareTo(keys[i].at);
            Assert.True(cmp < 0 || (cmp == 0 && string.CompareOrdinal(keys[i - 1].slug, keys[i].slug) <= 0),
                $"digest order broken at {i}");
        }

        // Epoch milliseconds are accepted as numeric STRINGS (the MCP parameters are strings).
        using var epochDoc = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = since.ToUnixTimeMilliseconds().ToString(),
                ["until"] = until.ToUnixTimeMilliseconds().ToString()
            })));
        Assert.Contains(epochDoc.RootElement.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("planId").GetString() == aId);

        // Boundary: half-open [since, until).
        var at = aItem.GetProperty("transition").GetProperty("at").GetDateTimeOffset();
        using var exactSince = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = at.ToString("O"), ["until"] = at.AddMilliseconds(1).ToString("O")
            })));
        Assert.Contains(exactSince.RootElement.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("planId").GetString() == aId);
        using var afterAt = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = at.AddMilliseconds(1).ToString("O"),
                ["until"] = at.AddSeconds(5).ToString("O")
            })));
        Assert.DoesNotContain(afterAt.RootElement.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("planId").GetString() == aId);

        // Validation: since < until and max range.
        using var badRange = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = until.ToString("O"), ["until"] = since.ToString("O")
            })));
        Assert.Contains("since must be before until", badRange.RootElement.GetProperty("error").GetString());
        using var tooLong = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = "2026-01-01T00:00:00Z", ["until"] = "2026-03-01T00:00:00Z"
            })));
        Assert.Contains("31 days", tooLong.RootElement.GetProperty("error").GetString());

        // Housekeeping: supersede metadata emits a marked plan.superseded item.
        var hkSince = DateTimeOffset.UtcNow.AddSeconds(-1);
        var supResp = await app.Client.PatchAsJsonAsync($"/plans/{aId}/metadata",
            new { supersedes = new[] { slugB }, harness = "dsh" });
        Assert.Equal(HttpStatusCode.OK, supResp.StatusCode);
        var hkUntil = DateTimeOffset.UtcNow.AddSeconds(1);
        using var hkDoc = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = hkSince.ToString("O"), ["until"] = hkUntil.ToString("O")
            })));
        var hkItems = hkDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(hkItems, i => i.GetProperty("transition").GetProperty("type").GetString() == EventTypes.PlanSuperseded
            && i.GetProperty("planId").GetString() == bId
            && i.GetProperty("housekeeping").GetBoolean());
        Assert.Equal("local", hkItems.First(i => i.GetProperty("transition").GetProperty("type").GetString() == EventTypes.PlanSuperseded)
            .GetProperty("transition").GetProperty("actorHarness").GetString());
        Assert.Equal(slugA, hkItems.First(i => i.GetProperty("planId").GetString() == bId)
            .GetProperty("supersededBy").EnumerateArray().Single().GetProperty("slug").GetString());
    }

    [Fact]
    public async Task Metadata_Setter_Routes_Spoke_Projected_Plan()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "routed metadata", HeaderMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        var slug = plan.GetProperty("slug").GetString()!;
        var repo = (await app.Get<IRepositoryStore>().GetAsync(repoId))!;
        // Claim the repo name with a worker and project the plan, mirroring the spoke test.
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(
            (await app.Get<IdentityService>().CreateIdentityAsync("meta-worker-" + Guid.NewGuid().ToString("N")[..6],
                "pw-meta-worker", AgentHQ.Core.Auth.AuthRoles.Worker)).Id);
        var repoName = Path.GetFileName(repo.RootPath.TrimEnd('/'));
        // A unique path is required: create a dedicated repo directory for the spoke claim.
        var root = Path.Combine(app.RootDir, "spoke-meta-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans"));
        var spokeRepoId = PlanSlug.ForRootPath(root);
        var workerPlan = new WorkerPlanRow
        {
            WorkerId = worker.Id, Id = "routed-meta-plan", Slug = "routed-meta-plan", Name = "routed meta",
            Title = "Routed Meta", Description = "d", RepositoryId = spokeRepoId, FilePath = "docs/plans/routed-meta-plan.md",
            Status = "submitted", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Markdown = "# Routed Meta\n"
        };
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = "spoke-meta-repo-" + Guid.NewGuid().ToString("N")[..6], RootPath = root }],
            [workerPlan], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        // The snapshot's repo claim drives FindClaimAsync; use the stored repo name.
        var claims = await app.Get<FleetService>().ClaimsAsync();
        var claim = claims.First(c => c.WorkerId == worker.Id);
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = claim.RepoName, RootPath = root }],
            [workerPlan], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        var fleet = app.Get<FleetService>();
        var outcome = await fleet.SetPlanMetadataAsync("routed-meta-plan",
            new PlanMetadataPatch { HasSummary = true, Summary = "Routed summary" },
            "openclaw", "ses-route", "dsh", "routed note");
        Assert.True(outcome.Ok, outcome.Error);
        Assert.True(outcome.Routed);
        var command = await app.Get<IWorkerStore>().GetCommandAsync(outcome.CommandId!);
        Assert.NotNull(command);
        using var payload = JsonDocument.Parse(command!.Payload);
        Assert.True(payload.RootElement.GetProperty("metadata").GetBoolean());
        Assert.Equal("routed-meta-plan", payload.RootElement.GetProperty("slug").GetString());
        Assert.Equal("Routed summary", payload.RootElement.GetProperty("patch").GetProperty("summary").GetString());
        Assert.Equal("dsh", payload.RootElement.GetProperty("harness").GetString()); // direct service call passes the resolved harness

        // D1: scalar validation runs on the hub BEFORE routing — an over-long scalar or an
        // invalid waitingOn is refused synchronously and queues nothing for the spoke.
        await using (var mcp = await ConnectMcpAsync())
        {
            var pendingBefore = await app.Get<IWorkerStore>().PendingCountAsync(worker.Id,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            foreach (var (field, value, expected) in new (string Field, string Value, string Expected)[]
                     {
                         ("title", new string('t', PlanMetadataLimits.TitleMax + 1), "200"),
                         ("summary", new string('s', PlanMetadataLimits.SummaryMax + 1), "240"),
                         ("userImpact", new string('u', PlanMetadataLimits.UserImpactMax + 1), "400"),
                         ("origin", new string('o', PlanMetadataLimits.OriginMax + 1), "240"),
                         ("waitingOn", "boss", "andy|agent|external")
                     })
            {
                using var bad = JsonDocument.Parse(McpText(await mcp.CallToolAsync("set_plan_metadata",
                    new Dictionary<string, object?> { ["planId"] = "routed-meta-plan", [field] = value })));
                Assert.False(bad.RootElement.GetProperty("ok").GetBoolean(), $"{field}: {bad.RootElement}");
                Assert.Contains(expected, bad.RootElement.GetProperty("error").GetString());
            }
            var pendingAfter = await app.Get<IWorkerStore>().PendingCountAsync(worker.Id,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert.Equal(pendingBefore, pendingAfter);
        }

        // Outcome tool on a spoke projection routes with facts + harness and no status transition.
        var outcomeResult = await fleet.RecordPlanOutcomeAsync("routed-meta-plan", null,
            new PlanOutcomeFacts { VerifiedBy = "linda" }, "openclaw", "ses-route", "dsh",
            "outcome routed");
        Assert.True(outcomeResult.Ok, outcomeResult.Error);
        Assert.True(outcomeResult.Routed);
        var outcomeCmd = await app.Get<IWorkerStore>().GetCommandAsync(outcomeResult.CommandId!);
        Assert.NotNull(outcomeCmd);
        using var outcomePayload = JsonDocument.Parse(outcomeCmd!.Payload);
        Assert.True(outcomePayload.RootElement.GetProperty("outcome").GetBoolean());
        Assert.Equal("linda", outcomePayload.RootElement.GetProperty("facts").GetProperty("verifiedBy").GetString());
        Assert.Equal("dsh", outcomePayload.RootElement.GetProperty("harness").GetString()); // direct service call passes the resolved harness
        _ = id; _ = slug; _ = repoName;
    }

    [Fact]
    public void Reader_Catalog_Allows_Daily_Digest_And_Refuses_New_Writes()
    {
        Assert.Contains("get_daily_digest", ReaderMcpCatalog.ReadTools);
        Assert.True(ReaderMcpCatalog.Allows("get_daily_digest"));
        foreach (var write in new[] { "set_plan_metadata", "set_plan_blocked", "record_plan_outcome" })
        {
            Assert.False(ReaderMcpCatalog.Allows(write));
            Assert.Contains(write, ReaderMcpCatalog.RefusedTools);
        }
    }

    [Fact]
    public async Task Summary_Fallback_Backfills_Empty_And_UserImpact_Stays_Empty()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var md = "# Legacy Title\n\n## Summary\nDerived sentence one. More.\n\n## Goal\nx\n";
        var created = await SubmitAsync(repoId, "legacy fallback", md);
        var id = created.GetProperty("id").GetString()!;
        var detail = await app.GetPlanAsync(id);
        Assert.Equal("Legacy Title", detail.GetProperty("title").GetString());
        Assert.Equal("Derived sentence one.", detail.GetProperty("summary").GetString());
        Assert.Equal("", detail.GetProperty("userImpact").GetString());

        // Simulate a row that predates the columns: insert with nulls then backfill idempotently.
        var repo = (await app.Get<IRepositoryStore>().GetAsync(repoId))!;
        var path = Path.Combine(repo.RootPath, "docs", "plans", "legacy-row.md");
        await File.WriteAllTextAsync(path, "# H1 Backfilled\n\nBody sentence.\n");
        var row = new PlanRow
        {
            Id = Guid.NewGuid().ToString(), Slug = "legacy-row", Name = "legacy row name",
            RepositoryId = repoId, FilePath = path, Status = "submitted", Description = "Existing description.",
            ContentHash = "h", Checked = 0, Total = 0,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        await app.Get<IPlanStore>().InsertAsync(row);
        var filled = await app.Get<PlanService>().BackfillMetadataAsync();
        Assert.True(filled >= 1);
        var after = await app.Get<IPlanStore>().GetAsync(row.Id);
        Assert.Equal("H1 Backfilled", after!.Title);
        Assert.Equal("Existing description.", after.Summary);
        Assert.Null(after.UserImpact);
        // Idempotent second run; explicit values (title/summary) stay.
        Assert.Equal(0, await app.Get<PlanService>().BackfillMetadataAsync());
        Assert.Equal("Legacy Title", (await app.Get<IPlanStore>().GetAsync(id))!.Title);
    }

    [Fact]
    public async Task Watcher_Parses_Declared_Metadata_On_File_Edit()
    {
        var (repoId, root) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "watcher metadata", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        var path = (await app.GetPlanAsync(id)).GetProperty("file").GetString()!;
        var seq = await app.LastSeqAsync();
        var text = await File.ReadAllTextAsync(path);
        var edited = text.Replace("# Plan", "# Watcher Metadata Title")
            .Replace("User impact: Test fixture impact for Do the thing",
                "Summary: Parsed by the watcher.\nUser impact: Watcher impact.\nWaiting on: agent");
        await File.WriteAllTextAsync(path, edited);
        await app.WaitForEventAsync(EventTypes.PlanUpdated, seq);
        var detail = await app.GetPlanAsync(id);
        Assert.Equal("Watcher Metadata Title", detail.GetProperty("title").GetString());
        Assert.Equal("Parsed by the watcher.", detail.GetProperty("summary").GetString());
        Assert.Equal("Watcher impact.", detail.GetProperty("userImpact").GetString());
        Assert.Equal("agent", detail.GetProperty("waitingOn").GetString());
        _ = root;
    }

    [Fact]
    public async Task ReadPlan_And_Rest_Detail_Return_Projected_Relationships()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(
            (await app.Get<IdentityService>().CreateIdentityAsync("proj-rel-worker-" + suffix,
                "pw-proj-rel", AgentHQ.Core.Auth.AuthRoles.Worker)).Id);
        var root = Path.Combine(app.RootDir, "proj-rel-" + suffix);
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans"));
        var repoName = "proj-rel-repo-" + suffix;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static string Links(params (string Id, string Slug, string Status)[] links) =>
            JsonSerializer.Serialize(links.Select(l => new { id = l.Id, slug = l.Slug, status = l.Status }));
        var projected = new WorkerPlanRow
        {
            WorkerId = worker.Id, Id = "proj-rel-plan-" + suffix, Slug = "proj-rel-plan", Name = "projected relations",
            Title = "Projected Relations", Summary = "Projected summary.", UserImpact = "Projected impact.",
            Origin = "agent discovery", WaitingOn = "andy", Description = "projected desc",
            RepositoryId = PlanSlug.ForRootPath(root), FilePath = "docs/plans/proj-rel-plan.md",
            Status = "in_review", Markdown = "# Projected Relations\n", CreatedAt = now, UpdatedAt = now,
            DependsOn = Links(("dep-id", "dep-plan", "done")),
            Unblocks = Links(("unb-id", "unblocked-plan", "submitted")),
            Supersedes = Links(("old-id", "old-plan", "abandoned")),
            SupersededBy = Links(("new-id", "new-plan", "in_review"))
        };
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = root }],
            [projected], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());

        // REST GET /plans/{id}: dependsOn and its compatibility alias dependencies agree on
        // the projected relation list; unblocks/supersedes/supersededBy come from the snapshot.
        var detail = await app.GetPlanAsync(projected.Id);
        Assert.Equal("Projected Relations", detail.GetProperty("title").GetString());
        Assert.Equal("Projected summary.", detail.GetProperty("summary").GetString());
        Assert.Equal("Projected impact.", detail.GetProperty("userImpact").GetString());
        Assert.Equal("agent discovery", detail.GetProperty("origin").GetString());
        Assert.Equal("andy", detail.GetProperty("waitingOn").GetString());
        Assert.Equal("dep-id", detail.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("dep-id", detail.GetProperty("dependencies").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("unb-id", detail.GetProperty("unblocks").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("old-id", detail.GetProperty("supersedes").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("new-id", detail.GetProperty("supersededBy").EnumerateArray().Single().GetProperty("id").GetString());

        // MCP read_plan returns the same projected dependsOn/unblocks/supersedes/supersededBy
        // (previously dependsOn read detail.Dependencies, which was empty for projections).
        await using var client = await ConnectMcpAsync();
        using var read = JsonDocument.Parse(McpText(await client.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = projected.Id })));
        var rootEl = read.RootElement;
        Assert.Equal("dep-id", rootEl.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("dep-id", rootEl.GetProperty("dependencies").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("unb-id", rootEl.GetProperty("unblocks").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("old-id", rootEl.GetProperty("supersedes").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("new-id", rootEl.GetProperty("supersededBy").EnumerateArray().Single().GetProperty("id").GetString());
    }

    [Fact]
    public async Task Rest_Outcome_Transition_And_Facts_RoundTrip()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "rest outcome", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        await MoveAsync(id, "start", "review", "implement", "implemented", "verify", "pass");
        var verifiedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        var doneAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/outcome", new
        {
            status = "done", landedSha = "aaaabbbbccccdddd", deployedSha = "1111222233334444",
            deployRunId = "run-77", verifiedBy = "linda", verifiedAt, doneAt, by = "andy",
            harness = "dsh", note = "landed and live"
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("done", body.GetProperty("status").GetString());
        Assert.Equal("aaaabbbbccccdddd", body.GetProperty("landedSha").GetString());
        var detail = await app.GetPlanAsync(id);
        Assert.Equal("done", detail.GetProperty("status").GetString());
        Assert.Equal("aaaabbbbccccdddd", detail.GetProperty("landedSha").GetString());
        Assert.Equal("1111222233334444", detail.GetProperty("deployedSha").GetString());
        Assert.Equal("run-77", detail.GetProperty("deployRunId").GetString());
        Assert.Equal("linda", detail.GetProperty("verifiedBy").GetString());
        Assert.Equal(verifiedAt.ToUnixTimeMilliseconds(),
            detail.GetProperty("verifiedAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.Equal(doneAt.ToUnixTimeMilliseconds(),
            detail.GetProperty("doneAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        var hist = detail.GetProperty("history").EnumerateArray().Last();
        Assert.Equal("local", hist.GetProperty("actorHarness").GetString());
        Assert.Equal("landed and live", hist.GetProperty("note").GetString());

        // Facts-only outcome on an already-done plan merges supplied fields.
        var factsOnly = await app.Client.PostAsJsonAsync($"/plans/{id}/outcome", new
        {
            deployedSha = "9999888877776666", deployRunId = "run-78", by = "andy"
        });
        Assert.Equal(HttpStatusCode.OK, factsOnly.StatusCode);
        var afterFacts = await app.GetPlanAsync(id);
        Assert.Equal("aaaabbbbccccdddd", afterFacts.GetProperty("landedSha").GetString());
        Assert.Equal("9999888877776666", afterFacts.GetProperty("deployedSha").GetString());
        Assert.Equal("run-78", afterFacts.GetProperty("deployRunId").GetString());

        // doneAt defaults to now when a plan enters done without a supplied timestamp.
        var plan2 = await SubmitAsync(repoId, "rest outcome default doneAt", AgentHQApp.PlanMarkdown());
        var id2 = plan2.GetProperty("id").GetString()!;
        await MoveAsync(id2, "start", "review", "implement", "implemented", "verify", "pass");
        var before = DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds();
        var toDone = await app.Client.PatchAsJsonAsync($"/plans/{id2}/status",
            new { status = "done", by = "andy", harness = "cursor" });
        Assert.Equal(HttpStatusCode.OK, toDone.StatusCode);
        var after = DateTimeOffset.UtcNow.AddSeconds(10).ToUnixTimeMilliseconds();
        var doneDetail = await app.GetPlanAsync(id2);
        var doneAtMs = doneDetail.GetProperty("doneAt").GetDateTimeOffset().ToUnixTimeMilliseconds();
        Assert.InRange(doneAtMs, before, after);
        Assert.False(doneDetail.TryGetProperty("landedSha", out _)); // omitted = not inferred
        Assert.False(doneDetail.TryGetProperty("deployedSha", out _));
    }

    [Fact]
    public async Task CloseArchived_Facts_And_Harness_Rest_Mcp_With_DoneAt_Default()
    {
        var (repoId, _) = await app.NewRepoAsync();

        async Task<string> PlantArchivedAsync(string name)
        {
            var created = await SubmitAsync(repoId, name, AgentHQApp.PlanMarkdown());
            var id = created.GetProperty("id").GetString()!;
            var file = (await app.GetPlanAsync(id)).GetProperty("file").GetString()!;
            var doneDir = Path.Combine(Path.GetDirectoryName(file)!, "done");
            Directory.CreateDirectory(doneDir);
            File.Move(file, Path.Combine(doneDir, Path.GetFileName(file)));
            return id;
        }

        // REST close with full facts + harness persists them on the done transition.
        var restId = await PlantArchivedAsync("rest close facts");
        var verifiedAt = DateTimeOffset.UtcNow.AddMinutes(-4);
        var doneAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var restClose = await app.Client.PostAsJsonAsync($"/plans/{restId}/close-archived", new
        {
            by = "linda", note = "archived and deployed", harness = "dsh",
            landedSha = "deadbeef12345678", deployedSha = "cafebabe87654321",
            deployRunId = "run-99", verifiedBy = "linda", verifiedAt, doneAt
        });
        Assert.Equal(HttpStatusCode.OK, restClose.StatusCode);
        var restBody = await restClose.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("done", restBody.GetProperty("status").GetString());
        var restDetail = await app.GetPlanAsync(restId);
        Assert.Equal("deadbeef12345678", restDetail.GetProperty("landedSha").GetString());
        Assert.Equal("cafebabe87654321", restDetail.GetProperty("deployedSha").GetString());
        Assert.Equal("run-99", restDetail.GetProperty("deployRunId").GetString());
        Assert.Equal("linda", restDetail.GetProperty("verifiedBy").GetString());
        Assert.Equal(verifiedAt.ToUnixTimeMilliseconds(),
            restDetail.GetProperty("verifiedAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.Equal(doneAt.ToUnixTimeMilliseconds(),
            restDetail.GetProperty("doneAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        var closeHist = restDetail.GetProperty("history").EnumerateArray()
            .Last(h => h.GetProperty("command").GetString() == "close_archived_plan");
        Assert.Equal("local", closeHist.GetProperty("actorHarness").GetString());

        // MCP close: facts supplied are persisted; the event is bulk housekeeping.
        var mcpId = await PlantArchivedAsync("mcp close facts");
        await using var client = await ConnectMcpAsync();
        var seq = await app.LastSeqAsync();
        var mcpDoneAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        using var closed = JsonDocument.Parse(McpText(await client.CallToolAsync("close_archived_plan",
            new Dictionary<string, object?>
            {
                ["planId"] = mcpId, ["archivedPath"] = "", ["sessionId"] = "", ["by"] = "linda",
                ["note"] = "close via mcp", ["harness"] = "cursor",
                ["landedSha"] = "1111aaaa2222bbbb", ["deployedSha"] = "3333cccc4444dddd",
                ["deployRunId"] = "run-100", ["verifiedBy"] = "linda",
                ["verifiedAt"] = verifiedAt.ToString("O"), ["doneAt"] = mcpDoneAt.ToString("O")
            })));
        Assert.True(closed.RootElement.GetProperty("ok").GetBoolean(), closed.RootElement.ToString());
        Assert.Equal("1111aaaa2222bbbb", closed.RootElement.GetProperty("landedSha").GetString());
        var mcpDetail = await app.GetPlanAsync(mcpId);
        Assert.Equal("3333cccc4444dddd", mcpDetail.GetProperty("deployedSha").GetString());
        Assert.Equal("run-100", mcpDetail.GetProperty("deployRunId").GetString());
        Assert.Equal(mcpDoneAt.ToUnixTimeMilliseconds(),
            mcpDetail.GetProperty("doneAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        var evt = (await app.EventsSinceAsync(seq)).Single(e => e.Type == EventTypes.PlanBulkStatusChanged);
        Assert.Equal("local", evt.Payload.GetProperty("actorHarness").GetString());
        Assert.True(evt.Payload.GetProperty("bulk").GetBoolean());

        // MCP close with no facts: doneAt defaults to now; landed/deployed are not inferred.
        var defaultId = await PlantArchivedAsync("mcp close default doneAt");
        var before = DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds();
        using var closedDefault = JsonDocument.Parse(McpText(await client.CallToolAsync("close_archived_plan",
            new Dictionary<string, object?>
            {
                ["planId"] = defaultId, ["archivedPath"] = "", ["sessionId"] = "",
                ["by"] = "openclaw", ["note"] = ""
            })));
        Assert.True(closedDefault.RootElement.GetProperty("ok").GetBoolean(), closedDefault.RootElement.ToString());
        var after = DateTimeOffset.UtcNow.AddSeconds(10).ToUnixTimeMilliseconds();
        var defaultDetail = await app.GetPlanAsync(defaultId);
        var defaultDoneAt = defaultDetail.GetProperty("doneAt").GetDateTimeOffset().ToUnixTimeMilliseconds();
        Assert.InRange(defaultDoneAt, before, after);
        Assert.False(defaultDetail.TryGetProperty("landedSha", out _));
        Assert.False(defaultDetail.TryGetProperty("deployedSha", out _));
        Assert.False(defaultDetail.TryGetProperty("deployRunId", out _));
    }

    [Fact]
    public async Task Digest_Marks_Bulk_And_Priority_Reconcile_Housekeeping()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var plan = await SubmitAsync(repoId, "digest housekeeping plan", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;
        var slug = plan.GetProperty("slug").GetString()!;
        var file = (await app.GetPlanAsync(id)).GetProperty("file").GetString()!;
        var doneDir = Path.Combine(Path.GetDirectoryName(file)!, "done");
        Directory.CreateDirectory(doneDir);
        File.Move(file, Path.Combine(doneDir, Path.GetFileName(file)));

        var since = DateTimeOffset.UtcNow.AddSeconds(-1);
        var close = await app.Client.PostAsJsonAsync($"/plans/{id}/close-archived",
            new { by = "reconcile", note = "archived" });
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);

        // Priority-only reconciliation event (no from/to status): included and marked
        // housekeeping rather than silently dropped, so a report can separate it.
        await app.Get<AgentHQ.Infrastructure.Events.IEventStore>().AppendAsync(EventTypes.PlanReconciled, new
        {
            planId = id, slug, repositoryId = repoId, priority = 200, previousPriority = 0,
            matchedOutstanding = "x/y", reason = "outstanding-work P1=200: x/y"
        });
        var until = DateTimeOffset.UtcNow.AddSeconds(1);

        var digest = await app.Get<DailyDigestService>().BuildAsync(since, until);
        var bulk = digest.Items.Single(i => i.Transition.Type == EventTypes.PlanBulkStatusChanged
            && i.PlanId == id);
        Assert.True(bulk.Transition.Housekeeping);
        Assert.Equal("done", bulk.Transition.ToStatus);
        var reconciled = digest.Items.Single(i => i.Transition.Type == EventTypes.PlanReconciled
            && i.PlanId == id);
        Assert.True(reconciled.Transition.Housekeeping);
        Assert.Equal("outstanding-work P1=200: x/y", reconciled.Transition.Note);
        Assert.All(digest.Items.Where(i => i.PlanId == id), i => Assert.True(i.Transition.Housekeeping));
    }

    [Fact]
    public async Task Daily_Digest_Includes_Linked_Writeups_With_Absolute_Urls()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var withEvidence = await SubmitAsync(repoId, "digest evidence plan", HeaderMarkdown());
        var noEvidence = await SubmitAsync(repoId, "digest no evidence", HeaderMarkdown());
        var withId = withEvidence.GetProperty("id").GetString()!;
        var withoutId = noEvidence.GetProperty("id").GetString()!;

        var writeups = app.Get<FeatureWriteupService>();
        var origin = writeups.Options.PublicOrigin.TrimEnd('/');
        var recorded = await writeups.RecordAsync("Digest evidence title", "Shows the recorded demo.",
            "andy", planId: withId, howToView: "Open the summary link and play the video.");
        await writeups.AttachVideoAsync(recorded.Id,
            new MemoryStream(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }), "video/mp4");
        var (published, _) = await writeups.PublishAsync(recorded.Id);
        Assert.NotNull(published.PublishedAt);

        var since = DateTimeOffset.UtcNow.AddSeconds(-2);
        await MoveAsync(withId, "start");
        await MoveAsync(withoutId, "start");
        var until = DateTimeOffset.UtcNow.AddSeconds(2);

        await using var client = await ConnectMcpAsync();
        using var doc = JsonDocument.Parse(McpText(await client.CallToolAsync("get_daily_digest",
            new Dictionary<string, object?>
            {
                ["since"] = since.ToString("O"), ["until"] = until.ToString("O")
            })));
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        var evidenceItem = items.First(i => i.GetProperty("planId").GetString() == withId);
        var plainItem = items.First(i => i.GetProperty("planId").GetString() == withoutId);

        var linked = evidenceItem.GetProperty("writeups").EnumerateArray().Single();
        Assert.Equal(recorded.Id, linked.GetProperty("id").GetString());
        Assert.Equal("Digest evidence title", linked.GetProperty("title").GetString());
        Assert.Equal("Open the summary link and play the video.", linked.GetProperty("howToView").GetString());
        Assert.Equal($"{origin}/feature-videos/{recorded.Id}", linked.GetProperty("videoUrl").GetString());
        Assert.Equal($"{origin}/summary/{recorded.Id}", linked.GetProperty("summaryUrl").GetString());
        Assert.Equal(published.PublishedAt!.Value, linked.GetProperty("publishedAt").GetInt64());
        Assert.Equal(FeatureWriteupService.ToReginaDate(published.PublishedAt!.Value).ToString("yyyy-MM-dd"),
            linked.GetProperty("publishedDate").GetString());
        Assert.StartsWith("http", linked.GetProperty("videoUrl").GetString());
        Assert.StartsWith("http", linked.GetProperty("summaryUrl").GetString());

        // A plan with no linked write-up still carries the field as an empty array.
        Assert.Equal(JsonValueKind.Array, plainItem.GetProperty("writeups").ValueKind);
        Assert.Empty(plainItem.GetProperty("writeups").EnumerateArray());

        // An unpublished step-by-step write-up carries its evidence text but no dead
        // summary/video URLs (unpublished items are not on the summary page).
        var stepByStep = await writeups.RecordAsync("Step-by-step title", "Explains the steps.",
            "andy", planId: withoutId, howToView: "Do the first step, then the second.");
        Assert.Null(stepByStep.PublishedAt);
        var unpublished = (await writeups.ListByPlanAsync(withoutId)).Single();
        Assert.Equal(stepByStep.Id, unpublished.Id);
        Assert.Null(unpublished.PublishedAt);

        // Existing write-up view fields stay relative (UI contract unchanged).
        var views = await writeups.ListByPlanAsync(withId);
        var view = views.Single(v => v.Id == recorded.Id);
        Assert.Equal($"/feature-videos/{recorded.Id}", view.VideoUrl);
    }

    [Fact]
    public async Task Local_Submit_Created_Event_And_Response_Carry_Doc_Metadata_Warnings()
    {
        var (repoId, _) = await app.NewRepoAsync();
        var seq = await app.LastSeqAsync();
        var md = HeaderMarkdown().Replace("Origin: QA finding F63.2",
            "Origin: QA finding F63.2\nDepends on: no-such-prm-dep-xyz");
        var resp = await app.Client.PostAsJsonAsync("/plans",
            new { repo = repoId, name = "warn local submit", markdown = md });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var created = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        Assert.Contains(created.GetProperty("warnings").EnumerateArray(),
            w => w.GetString()!.Contains("no-such-prm-dep-xyz"));
        Assert.Empty((await app.GetPlanAsync(id)).GetProperty("dependsOn").EnumerateArray());
        var evt = (await app.EventsSinceAsync(seq)).Single(e => e.Type == EventTypes.PlanCreated
            && e.Payload.GetProperty("planId").GetString() == id);
        Assert.Contains(evt.Payload.GetProperty("warnings").EnumerateArray(),
            w => w.GetString()!.Contains("no-such-prm-dep-xyz"));
    }
}
