using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>Pure rules for R1 (description derivation/validation) and R2 (write-up backfill
/// matching). No host, no I/O.</summary>
public class PlanDescriptionAndMatcherTests
{
    [Fact]
    public void Explicit_Description_Is_Trimmed_And_Length_Validated()
    {
        Assert.Equal("Terse one-liner", PlanDescription.ValidateExplicit("  Terse one-liner  "));
        Assert.Equal("", PlanDescription.ValidateExplicit(null));
        Assert.Equal("", PlanDescription.ValidateExplicit("   "));
        var max = new string('a', PlanDescription.MaxLength);
        Assert.Equal(max, PlanDescription.ValidateExplicit(max));
        var ex = Assert.Throws<ArgumentException>(() =>
            PlanDescription.ValidateExplicit(new string('b', PlanDescription.MaxLength + 1)));
        Assert.Contains("240", ex.Message);
    }

    [Fact]
    public void Fallback_Uses_Summary_Then_Decision_Changes_Then_Goal()
    {
        var summary = """
            # Plan

            ## Summary
            **First** sentence with `code` and _emphasis_. Second sentence.

            ## Goal
            Goal text.
            """;
        Assert.Equal("First sentence with code and emphasis.", PlanDescription.Derive(summary));

        var decision = """
            # Plan

            ## Decision
            **What we have now.** Old state.

            **What this changes.**
            1. **Terse description, captured once.** Plans get a short description.

            ## Goal
            Goal text.
            """;
        Assert.Equal("Terse description, captured once.", PlanDescription.Derive(decision));

        var decisionNoLabel = """
            ## Decision
            We replace the dropdown with a checkbox menu. More details follow.
            """;
        Assert.Equal("We replace the dropdown with a checkbox menu.", PlanDescription.Derive(decisionNoLabel));

        var goal = """
            ## Goal
            Make the dashboard readable. It shows evidence too.
            """;
        Assert.Equal("Make the dashboard readable.", PlanDescription.Derive(goal));
    }

    [Fact]
    public void Fallback_Body_Without_Sections_Skips_Headings_And_Truncates()
    {
        var body = """
            # Title heading

            ## Another heading
            First body sentence with **bold** text. Second one.
            """;
        Assert.Equal("First body sentence with bold text.", PlanDescription.Derive(body));
        Assert.Equal("", PlanDescription.Derive(""));
        Assert.Equal("", PlanDescription.Derive("# Only a heading\n"));

        var longSentence = "## Goal\n" + string.Join(" ", Enumerable.Repeat("word", 100)) + ".";
        var derived = PlanDescription.Derive(longSentence);
        Assert.True(derived.Length <= PlanDescription.MaxLength, $"length {derived.Length}");
        Assert.EndsWith("…", derived);
    }

    [Fact]
    public void Writeup_Matcher_Links_Only_Unambiguous_Plan_References()
    {
        var plans = new[]
        {
            new WriteupPlanCandidate("p1", "dashboard-reliability", "Make activity board readable"),
            new WriteupPlanCandidate("p2", "dashboard-evidence-and-filters", "Terse descriptions and evidence"),
            new WriteupPlanCandidate("p3", "feature-summary-page", "Feature summary page"),
        };

        // exact slug phrase
        var slug = FeatureWriteupMatcher.Match("Evidence for dashboard-evidence-and-filters", "Body text.", plans);
        Assert.Equal("p2", slug.PlanId);
        Assert.Equal(FeatureWriteupMatchStatus.Matched, slug.Status);

        // exact name phrase
        var name = FeatureWriteupMatcher.Match("Feature summary page", "Shows demos.", plans);
        Assert.Equal("p3", name.PlanId);

        // unique keyword (reliability only belongs to p1)
        var keyword = FeatureWriteupMatcher.Match("Reliability fixes", "The build monitor no longer writes on read.", plans);
        Assert.Equal("p1", keyword.PlanId);

        // shared token dashboard matches two plans => ambiguous when no exact phrase names one
        var ambiguousKeyword = FeatureWriteupMatcher.Match("Dashboard polish", "Terse and readable.", plans);
        Assert.Null(ambiguousKeyword.PlanId);
        Assert.Equal(FeatureWriteupMatchStatus.Ambiguous, ambiguousKeyword.Status);
        Assert.Contains("p1", ambiguousKeyword.CandidatePlanIds);
        Assert.Contains("p2", ambiguousKeyword.CandidatePlanIds);

        // two exact plan phrases => ambiguous, never guessed
        var twoExact = FeatureWriteupMatcher.Match("dashboard-reliability and feature-summary-page", "Body.", plans);
        Assert.Null(twoExact.PlanId);
        Assert.Equal(FeatureWriteupMatchStatus.Ambiguous, twoExact.Status);

        // nothing names a plan
        var none = FeatureWriteupMatcher.Match("Something unrelated", "Nothing here maps to a plan name.", plans);
        Assert.Null(none.PlanId);
        Assert.Equal(FeatureWriteupMatchStatus.Unmatched, none.Status);

        // a plan literally named "plan" (generic word only) must not match every write-up
        var generic = new[] { new WriteupPlanCandidate("p0", "plan", "plan") };
        var genericMatch = FeatureWriteupMatcher.Match("Plan cleanup", "This plan changed things.", generic);
        Assert.Null(genericMatch.PlanId);
        Assert.Equal(FeatureWriteupMatchStatus.Unmatched, genericMatch.Status);
    }
}

public sealed class EvidenceApp : AgentHQApp
{
    public EvidenceApp() { StartWatchers = false; }
}

public class DashboardEvidenceAndFiltersTests(EvidenceApp app) : IClassFixture<EvidenceApp>
{
    private const string PlanMd = """
        # Plan

        ## Summary
        Terse fallback description from summary. More words here.

        ## Steps
        - [x] step one
        - [ ] step two

        ## Verification Criteria
        - tests pass

        ## Documentation
        README

        ## Status Log
        """;

    private async Task<string> NewQuietRepoAsync()
    {
        var root = Path.Combine(app.RootDir, "ev-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans"));
        var row = await app.Get<IRepositoryStore>().RegisterAsync(root, "zcode", externalId: null);
        return row.Id;
    }

    private async Task<JsonElement> SubmitAsync(string repoRef, string name, string? description = null,
        string markdown = PlanMd)
    {
        var body = new Dictionary<string, object?> { ["repo"] = repoRef, ["name"] = name, ["markdown"] = markdown };
        if (description is not null) body["description"] = description;
        var resp = await app.Client.PostAsJsonAsync("/plans", body);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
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

    private async Task MoveAsync(string id, params string[] commands)
    {
        foreach (var command in commands)
        {
            var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
                new { command, note = "", by = "andy" });
            Assert.True(resp.IsSuccessStatusCode,
                $"/plan {command} refused: {resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task Plan_Description_RoundTrips_Rest_Mcp_And_Fallback_Validation()
    {
        var repoId = await NewQuietRepoAsync();
        var explicitDesc = await SubmitAsync(repoId, "explicit description plan", "  Short explicit line.  ");
        var explicitId = explicitDesc.GetProperty("id").GetString()!;
        Assert.Equal("Short explicit line.", explicitDesc.GetProperty("description").GetString());

        // GET /plans and GET /plans/{id}
        var list = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == explicitId);
        Assert.Equal("Short explicit line.", row.GetProperty("description").GetString());
        var detail = await app.GetPlanAsync(explicitId);
        Assert.Equal("Short explicit line.", detail.GetProperty("description").GetString());

        // Fallback derived at creation when omitted/empty.
        var fallback = await SubmitAsync(repoId, "fallback description plan");
        var fallbackId = fallback.GetProperty("id").GetString()!;
        Assert.Equal("Terse fallback description from summary.", fallback.GetProperty("description").GetString());
        var emptyExplicit = await SubmitAsync(repoId, "empty explicit plan", "   ");
        Assert.Equal("Terse fallback description from summary.", emptyExplicit.GetProperty("description").GetString());

        // Explicit over length is refused, not truncated.
        var tooLong = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = repoId, name = "too long description", markdown = PlanMd,
            description = new string('x', PlanDescription.MaxLength + 1)
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
        var err = await tooLong.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("240", err.GetProperty("error").GetString());

        // MCP submit_plan description round-trip + list_plans/read_plan exposure.
        await using var client = await ConnectMcpAsync();
        var submitted = await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "mcp described plan", ["markdown"] = PlanMd,
            ["description"] = "MCP supplied description"
        });
        using var sdoc = JsonDocument.Parse(McpText(submitted));
        var mcpId = sdoc.RootElement.GetProperty("id").GetString()!;
        Assert.Equal("MCP supplied description", sdoc.RootElement.GetProperty("description").GetString());

        // description omitted still binds (optional argument, derives fallback).
        var omitted = await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "mcp omitted description", ["markdown"] = PlanMd
        });
        using var odoc = JsonDocument.Parse(McpText(omitted));
        Assert.Equal("Terse fallback description from summary.", odoc.RootElement.GetProperty("description").GetString());

        var bad = await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "mcp too long", ["markdown"] = PlanMd,
            ["description"] = new string('y', PlanDescription.MaxLength + 1)
        });
        using var bdoc = JsonDocument.Parse(McpText(bad));
        Assert.Contains("240", bdoc.RootElement.GetProperty("error").GetString());

        using var plans = JsonDocument.Parse(McpText(await client.CallToolAsync("list_plans",
            new Dictionary<string, object?> { ["repo"] = "", ["status"] = "" })));
        var mcpRow = plans.RootElement.EnumerateArray().Single(p => p.GetProperty("id").GetString() == mcpId);
        Assert.Equal("MCP supplied description", mcpRow.GetProperty("description").GetString());
        using var read = JsonDocument.Parse(McpText(await client.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = mcpId })));
        Assert.Equal("MCP supplied description", read.RootElement.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Description_Reindex_Never_Overwrites_Explicit_And_Backfill_Fills_Empty()
    {
        var repoId = await NewQuietRepoAsync();
        var explicitPlan = await SubmitAsync(repoId, "keep explicit", "Explicit description stays.");
        var explicitId = explicitPlan.GetProperty("id").GetString()!;

        // Simulated re-index through content write: explicit description untouched.
        var newMd = PlanMd.Replace("Terse fallback description from summary.", "Changed summary sentence.");
        (await app.Client.PutAsJsonAsync($"/plans/{explicitId}/content", new { markdown = newMd }))
            .EnsureSuccessStatusCode();
        Assert.Equal("Explicit description stays.",
            (await app.GetPlanAsync(explicitId)).GetProperty("description").GetString());

        // A row created before the description column (empty/null) gets a derived fallback.
        var repo = await app.Get<IRepositoryStore>().GetAsync(repoId);
        var filePath = Path.Combine(repo!.RootPath, "docs", "plans", "legacy-empty.md");
        await File.WriteAllTextAsync(filePath, newMd);
        var legacy = new PlanRow
        {
            Id = Guid.NewGuid().ToString(), Slug = "legacy-empty", Name = "legacy empty",
            RepositoryId = repoId, FilePath = filePath, Status = "submitted",
            Description = "", ContentHash = "h", Checked = 0, Total = 0,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        await app.Get<IPlanStore>().InsertAsync(legacy);

        var filled = await app.Get<PlanService>().BackfillDescriptionsAsync();
        Assert.True(filled >= 1);
        var legacyAfter = await app.Get<IPlanStore>().GetAsync(legacy.Id);
        Assert.Equal("Changed summary sentence.", legacyAfter!.Description);
        // idempotent second run; explicit untouched
        Assert.Equal(0, await app.Get<PlanService>().BackfillDescriptionsAsync());
        Assert.Equal("Explicit description stays.",
            (await app.Get<IPlanStore>().GetAsync(explicitId))!.Description);
    }

    [Fact]
    public async Task Description_Survives_Spoke_Snapshot_Wire_RoundTrip()
    {
        var repoId = await NewQuietRepoAsync();
        var created = await SubmitAsync(repoId, "projected plan", "Description across the wire.");
        var planId = created.GetProperty("id").GetString()!;
        var repo = await app.Get<IRepositoryStore>().GetAsync(repoId);

        var builder = new AgentHQ.Api.Spoke.SpokeSnapshotBuilder(
            app.Get<IPlanStore>(), app.Get<ISessionStore>(), app.Get<IRepositoryStore>(),
            app.Get<AgentHQ.Infrastructure.Events.IEventStore>(),
            path => File.Exists(path) ? File.ReadAllText(path) : null);
        var (snapshot, _) = await builder.BuildAsync("worker-test");
        var serializedPlan = snapshot.plans.Single(p => p.plan.GetProperty("id").GetString() == planId);
        Assert.Equal("Description across the wire.",
            serializedPlan.plan.GetProperty("description").GetString());

        // Hub deserializes the snapshot plan into WorkerPlanRow; the projection keeps description.
        var workerPlan = JsonSerializer.Deserialize<WorkerPlanRow>(serializedPlan.plan.GetRawText(), Dtos.Json);
        Assert.NotNull(workerPlan);
        Assert.Equal("Description across the wire.", workerPlan!.Description);

        // Applying it into worker_plans and reading through the fleet lens keeps the field.
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var identity = await app.Get<IdentityService>()
            .CreateIdentityAsync("ev-worker-" + suffix, "pw-ev-worker", AgentHQ.Core.Auth.AuthRoles.Worker);
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        workerPlan!.WorkerId = worker.Id;
        workerPlan.RepositoryId = PlanSlug.ForRootPath("/spoke/" + suffix);
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = "ev-repo-" + suffix, RootPath = "/spoke/" + suffix }],
            [workerPlan], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        var rest = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var projected = rest.EnumerateArray().Single(p => p.GetProperty("id").GetString() == planId);
        Assert.Equal("Description across the wire.", projected.GetProperty("description").GetString());
        var storedProjection = (await app.Get<IWorkerStore>().ListPlansAsync(worker.Id)).Single();
        Assert.Equal(worker.Id, storedProjection.WorkerId);
        Assert.Equal("Description across the wire.", storedProjection.Description);
    }

    [Fact]
    public async Task Writeup_Links_Validate_List_By_Plan_And_Evidence_Appears_On_Done_Plan()
    {
        var repoId = await NewQuietRepoAsync();
        var created = await SubmitAsync(repoId, "evidence plan");
        var planId = created.GetProperty("id").GetString()!;

        // Unknown planId is refused (422); over-long howToView refused.
        var badPlan = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "Bad link", body = "Body", planId = "no-such-plan", howToView = "do it"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badPlan.StatusCode);
        var badHow = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "Too long how", body = "Body", planId, howToView = new string('z', 401)
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badHow.StatusCode);

        var recorded = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "Evidence plan write-up",
            body = "Andy opens the drawer and sees the proof.",
            planId,
            howToView = "Open the plan, Evidence tab, then Watch video."
        });
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        var rec = await recorded.Content.ReadFromJsonAsync<JsonElement>();
        var writeupId = rec.GetProperty("id").GetString()!;
        Assert.Equal(planId, rec.GetProperty("planId").GetString());
        Assert.Equal("Open the plan, Evidence tab, then Watch video.", rec.GetProperty("howToView").GetString());

        // GET /api/feature-writeups/{id} and list endpoints carry the link fields.
        var one = await app.Client.GetFromJsonAsync<JsonElement>($"/api/feature-writeups/{writeupId}");
        Assert.Equal(planId, one.GetProperty("planId").GetString());
        Assert.Equal("Open the plan, Evidence tab, then Watch video.", one.GetProperty("howToView").GetString());
        var byPlan = await app.Client.GetFromJsonAsync<JsonElement>($"/api/feature-writeups/plan/{planId}");
        Assert.Equal(writeupId, byPlan.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString());

        // Publish and attach video so the evidence carries a video link.
        var upload = new ByteArrayContent(new byte[] { 1, 2, 3 });
        upload.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
        (await app.Client.PostAsync($"/api/feature-writeups/{writeupId}/video", upload)).EnsureSuccessStatusCode();
        (await app.Client.PostAsync($"/api/feature-writeups/{writeupId}/publish", new StringContent("")))
            .EnsureSuccessStatusCode();
        var unseen = await app.Client.GetFromJsonAsync<JsonElement>("/api/feature-writeups/unseen");
        var unseenItem = unseen.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == writeupId);
        Assert.Equal(planId, unseenItem.GetProperty("planId").GetString());
        Assert.Equal("Open the plan, Evidence tab, then Watch video.", unseenItem.GetProperty("howToView").GetString());

        // Finish the plan and read GET /plans/{id}: evidence block carries linked writeup.
        await MoveAsync(planId, "start", "review", "implement", "implemented");
        var detail = await app.GetPlanAsync(planId);
        var writeup = detail.GetProperty("writeups").EnumerateArray()
            .Single(w => w.GetProperty("id").GetString() == writeupId);
        Assert.Equal("Evidence plan write-up", writeup.GetProperty("title").GetString());
        Assert.Equal("Open the plan, Evidence tab, then Watch video.", writeup.GetProperty("howToView").GetString());
        Assert.Equal($"/feature-videos/{writeupId}", writeup.GetProperty("videoUrl").GetString());

        // MCP feature_writeup_record accepts planId/howToView and read_plan exposes writeups.
        await using var client = await ConnectMcpAsync();
        var mcpRecord = await client.CallToolAsync("feature_writeup_record", new Dictionary<string, object?>
        {
            ["title"] = "MCP linked write-up", ["body"] = "Recorded through MCP.", ["createdBy"] = "",
            ["planId"] = planId, ["howToView"] = "From MCP"
        });
        using var mrec = JsonDocument.Parse(McpText(mcpRecord));
        Assert.True(mrec.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(planId, mrec.RootElement.GetProperty("planId").GetString());
        using var read = JsonDocument.Parse(McpText(await client.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = planId })));
        Assert.Contains(read.RootElement.GetProperty("writeups").EnumerateArray(),
            w => w.GetProperty("title").GetString() == "MCP linked write-up");
        // unknown planId through MCP is refused as {ok:false,error}
        var mcpBad = await client.CallToolAsync("feature_writeup_record", new Dictionary<string, object?>
        {
            ["title"] = "MCP bad link", ["body"] = "Body.", ["createdBy"] = "",
            ["planId"] = "nope", ["howToView"] = ""
        });
        using var mbad = JsonDocument.Parse(McpText(mcpBad));
        Assert.False(mbad.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("does not match a known plan", mbad.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Writeup_Link_Admin_Path_Validates_Updates_Idempotently_And_RoundTrips_Rest_Mcp()
    {
        var repoId = await NewQuietRepoAsync();
        var planA = (await SubmitAsync(repoId, "link target alpha")).GetProperty("id").GetString()!;
        var planB = (await SubmitAsync(repoId, "link target beta")).GetProperty("id").GetString()!;

        var recorded = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "Unlinked write-up", body = "Recorded before its plan link is known."
        });
        recorded.EnsureSuccessStatusCode();
        var writeupId = (await recorded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        // Link to plan A with a howToView line.
        var linked = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{writeupId}/link", new
        {
            planId = planA, howToView = "  First how-to line.  "
        });
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var linkedBody = await linked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(linkedBody.GetProperty("ok").GetBoolean());
        Assert.Equal(writeupId, linkedBody.GetProperty("id").GetString());
        Assert.Equal(planA, linkedBody.GetProperty("planId").GetString());
        Assert.Equal("First how-to line.", linkedBody.GetProperty("howToView").GetString());
        Assert.Equal("Unlinked write-up", linkedBody.GetProperty("title").GetString());

        // GET round-trip and plan detail exposure.
        var one = await app.Client.GetFromJsonAsync<JsonElement>($"/api/feature-writeups/{writeupId}");
        Assert.Equal(planA, one.GetProperty("planId").GetString());
        Assert.Equal("First how-to line.", one.GetProperty("howToView").GetString());
        var detailA = await app.GetPlanAsync(planA);
        Assert.Contains(detailA.GetProperty("writeups").EnumerateArray(),
            w => w.GetProperty("id").GetString() == writeupId);

        // Idempotent re-link of identical values returns the same row (no change).
        var again = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{writeupId}/link", new
        {
            planId = planA, howToView = "First how-to line."
        });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var againBody = await again.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(planA, againBody.GetProperty("planId").GetString());
        Assert.Equal("First how-to line.", againBody.GetProperty("howToView").GetString());

        // Omitted/empty planId leaves the existing link untouched; "" howToView clears the line.
        var cleared = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{writeupId}/link", new
        {
            planId = "", howToView = ""
        });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var clearedBody = await cleared.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(planA, clearedBody.GetProperty("planId").GetString());
        Assert.False(clearedBody.TryGetProperty("howToView", out var clearedHow) &&
                     clearedHow.ValueKind != JsonValueKind.Null);

        // Re-link to plan B with a new line: moves off plan A onto plan B.
        var moved = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{writeupId}/link", new
        {
            planId = planB, howToView = "Second line."
        });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var movedBody = await moved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(planB, movedBody.GetProperty("planId").GetString());
        Assert.Equal("Second line.", movedBody.GetProperty("howToView").GetString());
        Assert.DoesNotContain((await app.GetPlanAsync(planA)).GetProperty("writeups").EnumerateArray(),
            w => w.GetProperty("id").GetString() == writeupId);
        Assert.Contains((await app.GetPlanAsync(planB)).GetProperty("writeups").EnumerateArray(),
            w => w.GetProperty("id").GetString() == writeupId);

        // Validation: unknown plan 422 with a clear error, over-long howToView 422, unknown id 404.
        var badPlan = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{writeupId}/link", new
        {
            planId = "no-such-plan", howToView = "x"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badPlan.StatusCode);
        var badPlanBody = await badPlan.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("does not match a known plan", badPlanBody.GetProperty("error").GetString());
        var badHow = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{writeupId}/link", new
        {
            planId = planB, howToView = new string('z', FeatureWriteupService.MaxHowToViewChars + 1)
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badHow.StatusCode);
        Assert.Contains("400", (await badHow.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var missing = await app.Client.PatchAsJsonAsync($"/api/feature-writeups/{Guid.NewGuid():D}/link", new
        {
            planId = planB, howToView = "x"
        });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // MCP surface: feature_writeup_link links, refuses unknown plans, enforces length.
        var mcpWriteup = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
        {
            title = "MCP link target", body = "Linked via feature_writeup_link."
        });
        mcpWriteup.EnsureSuccessStatusCode();
        var mcpId = (await mcpWriteup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await using var client = await ConnectMcpAsync();
        var mcpLinked = await client.CallToolAsync("feature_writeup_link", new Dictionary<string, object?>
        {
            ["id"] = mcpId, ["planId"] = planA, ["howToView"] = "From MCP"
        });
        using var mdoc = JsonDocument.Parse(McpText(mcpLinked));
        Assert.True(mdoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(planA, mdoc.RootElement.GetProperty("planId").GetString());
        Assert.Equal("From MCP", mdoc.RootElement.GetProperty("howToView").GetString());
        var mcpBad = await client.CallToolAsync("feature_writeup_link", new Dictionary<string, object?>
        {
            ["id"] = mcpId, ["planId"] = "nope", ["howToView"] = ""
        });
        using var mbad = JsonDocument.Parse(McpText(mcpBad));
        Assert.False(mbad.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("does not match a known plan", mbad.RootElement.GetProperty("error").GetString());
        var mcpTooLong = await client.CallToolAsync("feature_writeup_link", new Dictionary<string, object?>
        {
            ["id"] = mcpId, ["planId"] = planA,
            ["howToView"] = new string('z', FeatureWriteupService.MaxHowToViewChars + 1)
        });
        using var mlong = JsonDocument.Parse(McpText(mcpTooLong));
        Assert.False(mlong.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("400", mlong.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Writeup_Backfill_Links_Unambiguous_And_Is_Idempotent()
    {
        var repoId = await NewQuietRepoAsync();
        var linked = await SubmitAsync(repoId, "unique widget feature");
        var linkedId = linked.GetProperty("id").GetString()!;
        var sharedA = await SubmitAsync(repoId, "shared dashboard alpha");
        var sharedB = await SubmitAsync(repoId, "shared dashboard beta");

        var store = app.Get<IFeatureWriteupStore>();
        var svc = app.Get<FeatureWriteupService>();
        async Task<string> InsertUnlinked(string title, string body)
        {
            var row = new FeatureWriteupRow
            {
                Id = Guid.NewGuid().ToString("D"), Title = title, Body = body,
                Audience = "andy", RecordedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            await store.InsertAsync(row);
            return row.Id;
        }

        var matchId = await InsertUnlinked("Widget feature shipped", "The unique widget feature now works.");
        var ambiguousId = await InsertUnlinked("Shared dashboard alpha and shared dashboard beta", "Both shared dashboard plans touched this.");
        var unmatchedId = await InsertUnlinked("Unrelated note", "Nothing about any plan name here.");

        var report = await svc.BackfillPlanLinksAsync();
        Assert.Contains(report.Linked, l => l.WriteupId == matchId && l.PlanId == linkedId);
        Assert.Contains(report.Ambiguous, u => u.WriteupId == ambiguousId);
        Assert.Contains(report.Unmatched, u => u.WriteupId == unmatchedId);
        Assert.Equal(linkedId, (await store.GetAsync(matchId))!.PlanId);
        Assert.Null((await store.GetAsync(ambiguousId))!.PlanId);
        Assert.Null((await store.GetAsync(unmatchedId))!.PlanId);

        // Idempotent: second run scans only the still-unlinked rows and links nothing new.
        var second = await svc.BackfillPlanLinksAsync();
        Assert.Empty(second.Linked);
        Assert.DoesNotContain(second.Ambiguous, u => u.WriteupId == matchId);
        Assert.Equal(linkedId, (await store.GetAsync(matchId))!.PlanId);

        // The linked write-up surfaces on the plan detail.
        var detail = await app.GetPlanAsync(linkedId);
        Assert.Contains(detail.GetProperty("writeups").EnumerateArray(),
            w => w.GetProperty("id").GetString() == matchId);
        Assert.NotEqual(sharedA.GetProperty("id").GetString(), sharedB.GetProperty("id").GetString());
    }
}
