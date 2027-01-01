using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHQ.Client;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// G.3 hub-read projection slice: the exact derived object on REST list/detail and MCP
/// list_plans/read_plan/get_overview, hub-row overlay despite id dedupe, capability/scope and
/// envelope gates, path/archive/slug matching, host aging/offline, comparison/categories, and
/// unchanged stored state/predicates. One shared fixture per class; tests use unique repos and
/// plans and reset the projection clock seam.
/// </summary>
public class HubProjectionReadTests(FleetFixture app) : IClassFixture<FleetFixture>
{
    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        return await McpClient.CreateAsync(transport);
    }

    internal static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    internal static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    internal static JsonElement McpJson(CallToolResult result) => Parse(Text(result));

    private IDisposable PinNow(DateTimeOffset now)
    {
        var fleet = app.Get<FleetService>();
        var previous = fleet.ProjectionNow;
        fleet.ProjectionNow = () => now;
        return new ResetAction(() => fleet.ProjectionNow = previous);
    }

    private sealed class ResetAction(Action reset) : IDisposable
    {
        public void Dispose() => reset();
    }

    private async Task<JsonElement> GetRestAsync(string path) =>
        Parse(await app.Client.GetStringAsync(path));

    internal static JsonElement RowById(JsonElement rows, string id) =>
        rows.EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);

    private async Task<JsonElement> RestListRowAsync(string id) =>
        RowById(await GetRestAsync("/plans"), id);

    private async Task<JsonElement> RestDetailAsync(string id) =>
        await GetRestAsync($"/plans/{id}");

    private async Task<JsonElement> McpListRowAsync(string id)
    {
        await using var client = await ConnectAsync();
        var rows = McpJson(await client.CallToolAsync("list_plans",
            new Dictionary<string, object?> { ["repo"] = "", ["status"] = "" }));
        return RowById(rows, id);
    }

    private async Task<JsonElement> McpReadAsync(string id)
    {
        await using var client = await ConnectAsync();
        return McpJson(await client.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = id }));
    }

    internal static string? StrOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString() : null;

    internal static bool? BoolOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value)
        && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean() : null;

    internal static long? LongOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64() : null;

    internal static bool Has(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    internal static void AssertDerivedShape(JsonElement derived)
    {
        Assert.Equal(JsonValueKind.Object, derived.ValueKind);
        Assert.Equal(1, derived.GetProperty("contractVersion").GetInt32());
        var freshness = StrOrNull(derived, "freshness");
        Assert.Contains(freshness, new[] { "fresh", "stale", "unknown" });
        var comparison = StrOrNull(derived, "comparison");
        Assert.Contains(comparison, new[]
        {
            "match", "mismatch", "needs-baseline", "legacy-terminal",
            "archived-incomplete", "unknown", "stale", "not-projected"
        });
        Assert.True(derived.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String);
        Assert.True(derived.TryGetProperty("storedStatus", out var stored) && stored.ValueKind == JsonValueKind.String);
        Assert.True(derived.TryGetProperty("matchedBy", out var matched) && matched.ValueKind == JsonValueKind.String);
        Assert.Contains(StrOrNull(derived, "matchedBy"), new[] { "path", "plan-id", "slug", "" });

        var matches = BoolOrNull(derived, "matchesStored");
        var mapped = StrOrNull(derived, "mappedStatus");
        if (comparison == "match")
        {
            Assert.True(matches);
            Assert.NotNull(mapped);
            Assert.Equal("fresh", freshness);
            Assert.Equal("", StrOrNull(derived, "reason"));
        }
        else if (comparison == "mismatch")
        {
            Assert.False(matches);
            Assert.NotNull(mapped);
            Assert.Equal("fresh", freshness);
            Assert.Equal("", StrOrNull(derived, "reason"));
        }
        else
        {
            Assert.Null(matches);
            Assert.Null(mapped);
            if (comparison is "needs-baseline" or "legacy-terminal" or "archived-incomplete")
            {
                Assert.Equal("fresh", freshness);
                Assert.Equal("", StrOrNull(derived, "reason"));
            }
            if (comparison == "not-projected") Assert.Equal("unknown", freshness);
            if (comparison == "unknown") Assert.Equal("unknown", freshness);
            if (comparison == "stale") Assert.Equal("stale", freshness);
        }

        if (Has(derived, "projection"))
            Assert.Equal(JsonValueKind.Object, derived.GetProperty("projection").ValueKind);
        if (Has(derived, "ageSeconds"))
        {
            var age = LongOrNull(derived, "ageSeconds");
            Assert.NotNull(age);
            Assert.True(age >= 0);
        }
    }

    internal static void AssertNotProjected(JsonElement derived, string storedStatus, string reason)
    {
        AssertDerivedShape(derived);
        Assert.Equal("unknown", StrOrNull(derived, "freshness"));
        Assert.Equal("not-projected", StrOrNull(derived, "comparison"));
        Assert.Equal(reason, StrOrNull(derived, "reason"));
        Assert.Equal(storedStatus, StrOrNull(derived, "storedStatus"));
        Assert.Equal("", StrOrNull(derived, "matchedBy"));
        Assert.False(Has(derived, "projection"));
        Assert.Null(BoolOrNull(derived, "matchesStored"));
        Assert.Null(StrOrNull(derived, "mappedStatus"));
        Assert.Null(LongOrNull(derived, "ageSeconds"));
    }

    internal static void AssertSameDerived(JsonElement a, JsonElement b)
    {
        Assert.Equal(a.GetProperty("contractVersion").GetInt32(), b.GetProperty("contractVersion").GetInt32());
        Assert.Equal(StrOrNull(a, "freshness"), StrOrNull(b, "freshness"));
        Assert.Equal(StrOrNull(a, "comparison"), StrOrNull(b, "comparison"));
        Assert.Equal(StrOrNull(a, "reason"), StrOrNull(b, "reason"));
        Assert.Equal(StrOrNull(a, "storedStatus"), StrOrNull(b, "storedStatus"));
        Assert.Equal(StrOrNull(a, "mappedStatus"), StrOrNull(b, "mappedStatus"));
        Assert.Equal(StrOrNull(a, "matchedBy"), StrOrNull(b, "matchedBy"));
        Assert.Equal(BoolOrNull(a, "matchesStored"), BoolOrNull(b, "matchesStored"));
        Assert.Equal(LongOrNull(a, "ageSeconds"), LongOrNull(b, "ageSeconds"));
        Assert.Equal(Has(a, "projection"), Has(b, "projection"));
        if (Has(a, "projection") && Has(b, "projection"))
            Assert.True(JsonElement.DeepEquals(a.GetProperty("projection"), b.GetProperty("projection")));
    }

    // ---- main overlay + wire shape ----

    [Fact]
    public async Task HubRowWithSameIdAsSpokeProjection_OverlaysDerived_OnRestAndMcp_AndPreservesStoredState()
    {
        var fixedNow = DateTimeOffset.UtcNow;
        using var clock = PinNow(fixedNow);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var planId = "plan-hub-" + Guid.NewGuid().ToString("N")[..8];
        const string slug = "hub-overlay";
        var hubFilePath = Path.Combine(root, "docs", "plans", $"{slug}.md");
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, planId, slug, "implemented",
            filePath: hubFilePath);
        var envelope = HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
            "implemented", slug, $"docs/plans/{slug}.md", freshness: "fresh", at: fixedNow.ToString("o")));
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root,
        [
            HubProjectionReadSeed.SpokePlan(workerId, repoId, planId, slug, "implemented", envelope)
        ]);
        var store = app.Get<IPlanStore>();
        var historyBefore = (await store.HistoryAsync(planId)).Count;
        await store.AddHistoryAsync(new HistoryRow
        {
            PlanId = planId, FromStatus = "submitted", ToStatus = "implemented",
            ActorType = "session", ActorHarness = "dsh", Note = "seed history", At = fixedNow.ToUnixTimeMilliseconds()
        });
        historyBefore++;
        var storedBefore = await store.GetAsync(planId);

        var restList = await GetRestAsync("/plans");
        var listRow = RowById(restList, planId);
        Assert.Single(restList.EnumerateArray(), r => r.GetProperty("id").GetString() == planId);
        var listDerived = listRow.GetProperty("derived");
        AssertDerivedShape(listDerived);
        Assert.Equal("fresh", StrOrNull(listDerived, "freshness"));
        Assert.Equal("match", StrOrNull(listDerived, "comparison"));
        Assert.True(BoolOrNull(listDerived, "matchesStored"));
        Assert.Equal("", StrOrNull(listDerived, "reason"));
        Assert.Equal("implemented", StrOrNull(listDerived, "storedStatus"));
        Assert.Equal("implemented", StrOrNull(listDerived, "mappedStatus"));
        Assert.Equal("path", StrOrNull(listDerived, "matchedBy"));
        Assert.Equal(0, LongOrNull(listDerived, "ageSeconds"));
        Assert.Equal("implemented", StrOrNull(listRow, "status"));

        var projection = listDerived.GetProperty("projection");
        Assert.Equal(JsonValueKind.Object, projection.ValueKind);
        Assert.Equal("implemented", projection.GetProperty("stage").GetString());
        Assert.Equal(slug, projection.GetProperty("plan_id").GetString());
        Assert.True(projection.TryGetProperty("planId", out _) == false, "engine block must stay snake_case");
        Assert.True(projection.TryGetProperty("display", out var display));
        Assert.Equal(JsonValueKind.Null, display.ValueKind);
        Assert.True(projection.TryGetProperty("waiting", out var waiting));
        Assert.Equal(JsonValueKind.Null, waiting.ValueKind);
        Assert.True(projection.TryGetProperty("deploy_fact", out var deployFact));
        Assert.Equal(JsonValueKind.Null, deployFact.ValueKind);
        Assert.Equal(JsonValueKind.Array, projection.GetProperty("waits").ValueKind);
        Assert.Equal(JsonValueKind.Array, projection.GetProperty("ledger_errors").ValueKind);

        var detail = await RestDetailAsync(planId);
        Assert.True(detail.TryGetProperty("derived", out var detailDerived));
        AssertSameDerived(listDerived, detailDerived);
        Assert.Equal("implemented", StrOrNull(detail, "status"));

        var mcpListRow = await McpListRowAsync(planId);
        Assert.Equal(JsonValueKind.Object, mcpListRow.GetProperty("derived").ValueKind);
        AssertSameDerived(listDerived, mcpListRow.GetProperty("derived"));
        var mcpRead = await McpReadAsync(planId);
        Assert.True(mcpRead.TryGetProperty("derived", out var mcpReadDerived));
        AssertSameDerived(listDerived, mcpReadDerived);

        await using (var client = await ConnectAsync())
        {
            var overview = McpJson(await client.CallToolAsync("get_overview", new Dictionary<string, object?>()));
            var overviewRow = RowById(overview.GetProperty("plans"), planId);
            AssertSameDerived(listDerived, overviewRow.GetProperty("derived"));
            Assert.True(overview.TryGetProperty("derivedComparisonCounts", out var counts));
            Assert.Equal(JsonValueKind.Object, counts.ValueKind);
            Assert.True(counts.GetProperty("total").GetInt32() >= 1);
        }

        var storedAfter = await store.GetAsync(planId);
        Assert.NotNull(storedAfter);
        Assert.Equal(storedBefore!.Status, storedAfter!.Status);
        Assert.Equal(storedBefore.Version, storedAfter.Version);
        Assert.Equal(historyBefore, (await store.HistoryAsync(planId)).Count);
    }

    [Fact]
    public async Task Matching_ArchiveMove_UsesPlanIdFallback_AndSlugFallbackUsesUniqueStem()
    {
        var now = DateTimeOffset.UtcNow;
        using var clock = PinNow(now);

        // Archive move: the hub row re-pointed to docs/plans/done/, while the engine block
        // still names the live path; the plan_id equals the hub slug and is the fallback key.
        var archiveRepo = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (archiveWorker, archiveRepoId, archiveRoot, _) =
            await HubProjectionReadSeed.WorkerRepoAsync(app, archiveRepo);
        var archiveId = "plan-archive-" + Guid.NewGuid().ToString("N")[..8];
        const string archiveSlug = "archive-move";
        await HubProjectionReadSeed.HubPlanAsync(app, archiveRepoId, archiveRoot, archiveId, archiveSlug,
            "verified", filePath: Path.Combine(archiveRoot, "docs", "plans", "done", $"{archiveSlug}.md"));
        await HubProjectionReadSeed.ApplySnapshotAsync(app, archiveWorker, archiveRepo, archiveRoot,
        [
            HubProjectionReadSeed.SpokePlan(archiveWorker, archiveRepoId, archiveId, archiveSlug,
                "verified", HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "verified", archiveSlug, $"docs/plans/{archiveSlug}.md",
                    freshness: "fresh", at: now.ToString("o"))))
        ]);
        var archiveDerived = (await RestListRowAsync(archiveId)).GetProperty("derived");
        AssertDerivedShape(archiveDerived);
        Assert.Equal("fresh", StrOrNull(archiveDerived, "freshness"));
        Assert.Equal("match", StrOrNull(archiveDerived, "comparison"));
        Assert.Equal("plan-id", StrOrNull(archiveDerived, "matchedBy"));
        Assert.Equal("verified", StrOrNull(archiveDerived, "mappedStatus"));

        // Slug fallback: the hub slug matches the engine plan_file stem, while the engine
        // plan_id differs and neither path compares equal.
        var slugRepo = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (slugWorker, slugRepoId, slugRoot, _) =
            await HubProjectionReadSeed.WorkerRepoAsync(app, slugRepo);
        var slugId = "plan-slug-" + Guid.NewGuid().ToString("N")[..8];
        const string slugTarget = "slug-target";
        await HubProjectionReadSeed.HubPlanAsync(app, slugRepoId, slugRoot, slugId, slugTarget,
            "implemented", filePath: Path.Combine(slugRoot, "docs", "plans", "moved", "different.md"));
        await HubProjectionReadSeed.ApplySnapshotAsync(app, slugWorker, slugRepo, slugRoot,
        [
            HubProjectionReadSeed.SpokePlan(slugWorker, slugRepoId, slugId, "spoke-row-slug",
                "implemented", HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", "different-plan-id", $"docs/plans/original/{slugTarget}.md",
                    freshness: "fresh", at: now.ToString("o"))))
        ]);
        var slugDerived = (await RestListRowAsync(slugId)).GetProperty("derived");
        AssertDerivedShape(slugDerived);
        Assert.Equal("slug", StrOrNull(slugDerived, "matchedBy"));
        Assert.Equal("match", StrOrNull(slugDerived, "comparison"));
    }

    [Fact]
    public async Task SpokeRowWithoutHubRow_GetsDerived_FromItsOwnProjection()
    {
        var fixedNow = DateTimeOffset.UtcNow;
        using var clock = PinNow(fixedNow);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) =
            await HubProjectionReadSeed.WorkerRepoAsync(app, repoName, registerHubRepo: false);
        var planId = "plan-spoke-" + Guid.NewGuid().ToString("N")[..8];
        const string slug = "spoke-only";
        var envelope = HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
            "implemented", slug, $"docs/plans/{slug}.md", freshness: "fresh", at: fixedNow.ToString("o")));
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root,
        [
            HubProjectionReadSeed.SpokePlan(workerId, repoId, planId, slug, "implemented", envelope)
        ]);
        var listRow = await RestListRowAsync(planId);
        var derived = listRow.GetProperty("derived");
        AssertDerivedShape(derived);
        Assert.Equal("fresh", StrOrNull(derived, "freshness"));
        Assert.Equal("match", StrOrNull(derived, "comparison"));
        Assert.Equal("path", StrOrNull(derived, "matchedBy"));
        Assert.Equal("implemented", StrOrNull(derived, "mappedStatus"));
        var detail = await RestDetailAsync(planId);
        AssertSameDerived(derived, detail.GetProperty("derived"));
    }

    [Fact]
    public async Task AmbiguousCollision_LeavesNotProjectedAmbiguousMatch_NoGuess()
    {
        var now = DateTimeOffset.UtcNow;
        using var clock = PinNow(now);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var hubId = "plan-amb-" + Guid.NewGuid().ToString("N")[..8];
        const string hubSlug = "ambiguous-hub";
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, hubId, hubSlug, "implemented",
            filePath: Path.Combine(root, "docs", "plans", "ambiguous.md"));
        var envelope = HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
            "implemented", "ambiguous-plan", "docs/plans/ambiguous.md",
            freshness: "fresh", at: now.ToString("o")));
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root,
        [
            HubProjectionReadSeed.SpokePlan(workerId, repoId, "spoke-a-" + Guid.NewGuid().ToString("N")[..8],
                "amb-a", "implemented", envelope, filePath: Path.Combine(root, "docs", "plans", "ambiguous.md")),
            HubProjectionReadSeed.SpokePlan(workerId, repoId, "spoke-b-" + Guid.NewGuid().ToString("N")[..8],
                "amb-b", "implemented", envelope, filePath: Path.Combine(root, "docs", "plans", "ambiguous.md"))
        ]);
        var derived = (await RestListRowAsync(hubId)).GetProperty("derived");
        AssertNotProjected(derived, "implemented", "ambiguous-match");
        var detail = await RestDetailAsync(hubId);
        AssertNotProjected(detail.GetProperty("derived"), "implemented", "ambiguous-match");
    }

    [Fact]
    public async Task CapabilityAndScopeGates_AreNotProjected()
    {
        var now = DateTimeOffset.UtcNow;
        using var clock = PinNow(now);

        async Task<(string Worker, string RepoId, string Root, string RepoName)> SeedAsync(
            bool projectionCapability, string? schemaVersion = "1", string[]? capabilityRepos = null)
        {
            var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
            var seeded = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName,
                projectionCapability: projectionCapability, schemaVersion: schemaVersion,
                capabilityRepos: capabilityRepos);
            return (seeded.WorkerId, seeded.RepoId, seeded.RootPath, repoName);
        }

        async Task<string> SeedRowWithEnvelopeAsync((string Worker, string RepoId, string Root, string RepoName) s,
            string planId, string slug)
        {
            await HubProjectionReadSeed.HubPlanAsync(app, s.RepoId, s.Root, planId, slug, "implemented");
            var envelope = HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                "implemented", slug, $"docs/plans/{slug}.md", freshness: "fresh", at: now.ToString("o")));
            await HubProjectionReadSeed.ApplySnapshotAsync(app, s.Worker, s.RepoName, s.Root,
            [
                HubProjectionReadSeed.SpokePlan(s.Worker, s.RepoId, planId, slug, "implemented", envelope)
            ]);
            return planId;
        }

        var missing = await SeedAsync(false);
        var missingId = await SeedRowWithEnvelopeAsync(missing,
            "plan-cap-missing-" + Guid.NewGuid().ToString("N")[..8], "cap-missing");
        AssertNotProjected((await RestListRowAsync(missingId)).GetProperty("derived"),
            "implemented", "capability-missing");

        var badVersion = await SeedAsync(true, schemaVersion: "2");
        var badVersionId = await SeedRowWithEnvelopeAsync(badVersion,
            "plan-cap-version-" + Guid.NewGuid().ToString("N")[..8], "cap-version");
        AssertNotProjected((await RestListRowAsync(badVersionId)).GetProperty("derived"),
            "implemented", "capability-version-mismatch");

        var outOfScope = await SeedAsync(true, capabilityRepos: ["different-repo"]);
        var outOfScopeId = await SeedRowWithEnvelopeAsync(outOfScope,
            "plan-cap-scope-" + Guid.NewGuid().ToString("N")[..8], "cap-scope");
        AssertNotProjected((await RestListRowAsync(outOfScopeId)).GetProperty("derived"),
            "implemented", "out-of-scope");
    }

    [Fact]
    public async Task HubOnlyRow_WithInScopeCapability_IsNoDerivedRow()
    {
        var now = DateTimeOffset.UtcNow;
        using var clock = PinNow(now);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (_, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var planId = "plan-hub-only-" + Guid.NewGuid().ToString("N")[..8];
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, planId, "hub-only", "in_review");
        AssertNotProjected((await RestListRowAsync(planId)).GetProperty("derived"),
            "in_review", "no-derived-row");
        AssertNotProjected((await RestDetailAsync(planId)).GetProperty("derived"),
            "in_review", "no-derived-row");
    }

    [Fact]
    public async Task ContractMismatch_MalformedJson_AndShapeViolations_Classified()
    {
        var now = DateTimeOffset.UtcNow;
        using var clock = PinNow(now);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var rows = new List<WorkerPlanRow>();
        async Task<string> AddCaseAsync(string label, string envelope)
        {
            var planId = $"plan-{label}-" + Guid.NewGuid().ToString("N")[..8];
            var slug = $"{label}-slug";
            await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, planId, slug, "implemented");
            rows.Add(HubProjectionReadSeed.SpokePlan(workerId, repoId, planId, slug, "implemented", envelope));
            return planId;
        }

        var v2 = await AddCaseAsync("v2", """{"contractVersion":2,"projection":{"stage":"implemented"}}""");
        var malformed = await AddCaseAsync("malformed", "{not json");
        var missingVersion = await AddCaseAsync("noversion", """{"projection":{"stage":"implemented"}}""");
        var invalidProjection = HubProjectionReadSeed.Projection("implemented", "shape-slug",
            "docs/plans/shape-slug.md", freshness: "fresh", at: now.ToString("o"));
        invalidProjection.Main = "not-a-sha";
        var invalidShape = await AddCaseAsync("shape", HubProjectionReadSeed.Envelope(invalidProjection));
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root, rows);

        AssertNotProjected((await RestListRowAsync(v2)).GetProperty("derived"),
            "implemented", "contract-mismatch");
        foreach (var id in new[] { malformed, missingVersion, invalidShape })
        {
            var derived = (await RestListRowAsync(id)).GetProperty("derived");
            AssertDerivedShape(derived);
            Assert.Equal("unknown", StrOrNull(derived, "freshness"));
            Assert.Equal("unknown", StrOrNull(derived, "comparison"));
            Assert.Equal("projection-error", StrOrNull(derived, "reason"));
            Assert.Null(BoolOrNull(derived, "matchesStored"));
            Assert.Null(StrOrNull(derived, "mappedStatus"));
            Assert.False(Has(derived, "projection"));
            Assert.Null(LongOrNull(derived, "ageSeconds"));
        }
    }
}

/// <summary>Shared seeding helpers for G.3 hub-read tests (SQLite and PostgreSQL hosts).</summary>
internal static class HubProjectionReadSeed
{
    public sealed record SeededRepo(
        string WorkerId, string RepoId, string RootPath, string RepoName);

    public static async Task<SeededRepo> WorkerRepoAsync(
        AgentHQApp app,
        string repoName,
        bool projectionCapability = true,
        string? schemaVersion = "1",
        IReadOnlyList<string>? capabilityRepos = null,
        bool heartbeat = true,
        bool registerHubRepo = true)
    {
        var workerName = "proj-spoke-" + Guid.NewGuid().ToString("N")[..8];
        var rootPath = Path.Combine(app.RootDir, "proj-" + Guid.NewGuid().ToString("N")[..8], repoName);
        Directory.CreateDirectory(Path.Combine(rootPath, "docs", "plans"));
        var repoId = registerHubRepo
            ? await app.RegisterRepositoryAsync(rootPath)
            : PlanSlug.ForRootPath(rootPath);

        var username = "proj-" + Guid.NewGuid().ToString("N")[..8];
        var identity = await app.Get<IdentityService>().CreateIdentityAsync(username, "pw-" + username, "worker");
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        var caps = new List<Capability> { new("plan-engine", repositories: [repoName]) };
        if (projectionCapability)
        {
            caps.Add(new Capability("plan-projection",
                repositories: capabilityRepos?.ToArray() ?? [repoName],
                schemaVersion: schemaVersion));
        }
        var outcome = await app.Get<WorkerService>().RegisterAsync(worker.Id,
            new RegisterRequest(workerName, "test-machine", "1.0.0", caps.ToArray()));
        Assert.True(outcome.Ok, $"worker registration conflicted for repo '{repoName}': {outcome.ConflictWorkerId}");
        if (heartbeat) await app.Get<WorkerService>().HeartbeatAsync(worker.Id, "1.0.0");
        return new SeededRepo(worker.Id, repoId, rootPath, repoName);
    }

    public static async Task ApplySnapshotAsync(AgentHQApp app, string workerId, string repoName,
        string rootPath, IReadOnlyList<WorkerPlanRow> plans)
    {
        await app.Get<IWorkerStore>().ApplySnapshotAsync(workerId,
            repos: [new WorkerRepoRow { WorkerId = workerId, RepoName = repoName, RootPath = rootPath }],
            plans: plans,
            history: [],
            sessions: [],
            lessons: [],
            eventTail: []);
    }

    public static async Task<PlanRow> HubPlanAsync(AgentHQApp app, string repoId, string repoRoot,
        string planId, string slug, string status, string? filePath = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = new PlanRow
        {
            Id = planId,
            Slug = slug,
            Name = $"Plan {slug}",
            Title = $"Plan {slug}",
            RepositoryId = repoId,
            FilePath = filePath ?? Path.Combine(repoRoot, "docs", "plans", $"{slug}.md"),
            Status = status,
            Priority = 0,
            ContentHash = "h",
            Checked = 0,
            Total = 1,
            Version = 1,
            CreatedAt = now - 1000,
            UpdatedAt = now,
            Description = "",
            Summary = "",
            UserImpact = "",
            Origin = ""
        };
        await app.Get<IPlanStore>().InsertAsync(row);
        return row;
    }

    public static WorkerPlanRow SpokePlan(string workerId, string repoId, string planId, string slug,
        string status, string? derivedProjection, string? filePath = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new WorkerPlanRow
        {
            WorkerId = workerId,
            Id = planId,
            Slug = slug,
            Name = $"Plan {slug}",
            Title = $"Plan {slug}",
            RepositoryId = repoId,
            FilePath = filePath ?? $"docs/plans/{slug}.md",
            Status = status,
            Priority = 0,
            IsBlocked = 0,
            ContentHash = "h",
            Checked = 0,
            Total = 1,
            Version = 1,
            CreatedAt = now - 1000,
            UpdatedAt = now,
            Markdown = $"# Plan {slug}\n",
            DerivedProjection = derivedProjection
        };
    }

    public static EnginePlanProjection Projection(
        string stage, string planId, string planFile, string freshness = "fresh",
        string? at = null, string error = "", string? display = null, bool done = false,
        bool legacyTerminal = false, int ledgerErrors = 0, bool abandoned = false)
    {
        var terminal = done || stage is "archived" or "archived-incomplete" or "abandoned"
            or "verified" or "landed" or "deployed";
        return new EnginePlanProjection
        {
            Stage = stage,
            Display = display,
            Fixing = false,
            Waiting = null,
            Waits = new(),
            StaleWaits = new(),
            Overlays = new EngineOverlays(),
            Terminal = terminal,
            Done = done,
            Abandoned = abandoned || stage == "abandoned",
            LegacyTerminal = legacyTerminal,
            DeployFact = null,
            Archived = stage is "archived" or "archived-incomplete",
            PlanId = planId,
            PlanFile = planFile,
            PlanIdSource = string.IsNullOrWhiteSpace(planId) ? "" : "stem",
            LedgerErrors = Enumerable.Range(1, ledgerErrors)
                .Select(i => new EngineLedgerError { Line = i, Message = "bad ledger line" }).ToList(),
            MissingMetadata = new(),
            Freshness = freshness,
            At = at ?? DateTimeOffset.UtcNow.ToString("o"),
            Main = ProjectionTestJson.MainSha,
            Error = error
        };
    }

    public static string Envelope(EnginePlanProjection projection) =>
        ProjectionJson.SerializeEnvelope(projection);
}

/// <summary>Host aging/offline/skew, stale/unknown reason mapping, and the unchanged
/// status/history/filter/write/excluded-surface guarantees. Separate fixture instance from
/// HubProjectionReadTests so clock-pinned and row-count tests stay isolated.</summary>
public class HubProjectionReadAgingTests(FleetFixture app) : IClassFixture<FleetFixture>
{
    private IDisposable PinNow(DateTimeOffset now)
    {
        var fleet = app.Get<FleetService>();
        var previous = fleet.ProjectionNow;
        fleet.ProjectionNow = () => now;
        return new ResetAction(() => fleet.ProjectionNow = previous);
    }

    private sealed class ResetAction(Action reset) : IDisposable
    {
        public void Dispose() => reset();
    }

    private async Task<JsonElement> RestListAsync() =>
        HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/plans"));

    private async Task<JsonElement> RestListRowAsync(string id) =>
        HubProjectionReadTests.RowById(await RestListAsync(), id);

    private async Task<JsonElement> RestDetailAsync(string id) =>
        HubProjectionReadTests.Parse(await app.Client.GetStringAsync($"/plans/{id}"));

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

    private static void AssertNoDerivedKey(JsonElement element, string context)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                Assert.False(property.Name is "derived" or "derivedComparisonCounts",
                    $"{context} unexpectedly exposes '{property.Name}'");
                AssertNoDerivedKey(property.Value, context);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) AssertNoDerivedKey(item, context);
        }
    }

    [Fact]
    public async Task Aging_UsesHostClock_ForFreshTtlExpiryAndAgedOut()
    {
        var realNow = DateTimeOffset.UtcNow;
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var fixedNow = realNow.AddSeconds(601); // heartbeat (~realNow) is ~601 s old, still online
        using var clock = PinNow(fixedNow);
        var rows = new List<WorkerPlanRow>();
        var ids = new Dictionary<string, string>();

        async Task AddAgeAsync(string label, long ageSeconds)
        {
            var id = $"plan-age-{label}-" + Guid.NewGuid().ToString("N")[..8];
            var slug = $"age-{label}";
            ids[label] = id;
            await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, id, slug, "implemented");
            var at = fixedNow.AddSeconds(-ageSeconds);
            rows.Add(HubProjectionReadSeed.SpokePlan(workerId, repoId, id, slug, "implemented",
                HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", slug, $"docs/plans/{slug}.md",
                    freshness: "fresh", at: at.ToString("o")))));
        }

        await AddAgeAsync("fresh", 600);
        await AddAgeAsync("ttl", 601);
        await AddAgeAsync("aged", 86401);
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root, rows);

        var fresh = (await RestListRowAsync(ids["fresh"])).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(fresh);
        Assert.Equal("fresh", HubProjectionReadTests.StrOrNull(fresh, "freshness"));
        Assert.Equal("match", HubProjectionReadTests.StrOrNull(fresh, "comparison"));
        Assert.Equal(600L, HubProjectionReadTests.LongOrNull(fresh, "ageSeconds"));

        var ttl = (await RestListRowAsync(ids["ttl"])).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(ttl);
        Assert.Equal("stale", HubProjectionReadTests.StrOrNull(ttl, "freshness"));
        Assert.Equal("stale", HubProjectionReadTests.StrOrNull(ttl, "comparison"));
        Assert.Equal("fresh-ttl-expired", HubProjectionReadTests.StrOrNull(ttl, "reason"));
        Assert.Equal(601L, HubProjectionReadTests.LongOrNull(ttl, "ageSeconds"));
        Assert.Equal("path", HubProjectionReadTests.StrOrNull(ttl, "matchedBy"));
        Assert.True(HubProjectionReadTests.Has(ttl, "projection"));

        var aged = (await RestListRowAsync(ids["aged"])).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(aged);
        Assert.Equal("unknown", HubProjectionReadTests.StrOrNull(aged, "freshness"));
        Assert.Equal("unknown", HubProjectionReadTests.StrOrNull(aged, "comparison"));
        Assert.Equal("aged-out", HubProjectionReadTests.StrOrNull(aged, "reason"));
        Assert.Equal(86401L, HubProjectionReadTests.LongOrNull(aged, "ageSeconds"));
        Assert.Equal("path", HubProjectionReadTests.StrOrNull(aged, "matchedBy"));
    }

    [Fact]
    public async Task Aging_WorkerOfflineAtExactThreshold_AndNoHeartbeat_AreStaleWorkerOffline()
    {
        var firstRepo = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var first = await HubProjectionReadSeed.WorkerRepoAsync(app, firstRepo);
        var worker = await app.Get<IWorkerStore>().GetByIdAsync(first.WorkerId);
        Assert.NotNull(worker?.LastHeartbeatAt);
        var heartbeat = DateTimeOffset.FromUnixTimeMilliseconds(worker!.LastHeartbeatAt!.Value);
        var fixedNow = heartbeat + AgentHqContract.OfflineAfter; // exact boundary is offline
        using var clock = PinNow(fixedNow);

        var firstPlanId = "plan-offline-" + Guid.NewGuid().ToString("N")[..8];
        await HubProjectionReadSeed.HubPlanAsync(app, first.RepoId, first.RootPath, firstPlanId,
            "offline-exact", "implemented");
        await HubProjectionReadSeed.ApplySnapshotAsync(app, first.WorkerId, firstRepo, first.RootPath,
        [
            HubProjectionReadSeed.SpokePlan(first.WorkerId, first.RepoId, firstPlanId, "offline-exact",
                "implemented", HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", "offline-exact", "docs/plans/offline-exact.md",
                    freshness: "fresh", at: fixedNow.ToString("o"))))
        ]);
        var exact = (await RestListRowAsync(firstPlanId)).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(exact);
        Assert.Equal("stale", HubProjectionReadTests.StrOrNull(exact, "freshness"));
        Assert.Equal("stale", HubProjectionReadTests.StrOrNull(exact, "comparison"));
        Assert.Equal("worker-offline", HubProjectionReadTests.StrOrNull(exact, "reason"));
        Assert.Equal(0L, HubProjectionReadTests.LongOrNull(exact, "ageSeconds"));
        Assert.Equal("path", HubProjectionReadTests.StrOrNull(exact, "matchedBy"));

        // No heartbeat at all counts offline too (presence needs a heartbeat).
        var secondRepo = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var second = await HubProjectionReadSeed.WorkerRepoAsync(app, secondRepo, heartbeat: false);
        var secondPlanId = "plan-noheartbeat-" + Guid.NewGuid().ToString("N")[..8];
        await HubProjectionReadSeed.HubPlanAsync(app, second.RepoId, second.RootPath, secondPlanId,
            "no-heartbeat", "implemented");
        await HubProjectionReadSeed.ApplySnapshotAsync(app, second.WorkerId, secondRepo, second.RootPath,
        [
            HubProjectionReadSeed.SpokePlan(second.WorkerId, second.RepoId, secondPlanId, "no-heartbeat",
                "implemented", HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", "no-heartbeat", "docs/plans/no-heartbeat.md",
                    freshness: "fresh", at: fixedNow.ToString("o"))))
        ]);
        var noHeartbeat = (await RestListRowAsync(secondPlanId)).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(noHeartbeat);
        Assert.Equal("stale", HubProjectionReadTests.StrOrNull(noHeartbeat, "freshness"));
        Assert.Equal("worker-offline", HubProjectionReadTests.StrOrNull(noHeartbeat, "reason"));
    }

    [Fact]
    public async Task Aging_FutureAtWithinSkewIsFresh_Over300SecondsIsUnknownClockSkew()
    {
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var fixedNow = DateTimeOffset.UtcNow; // heartbeat just happened; worker online
        using var clock = PinNow(fixedNow);
        var withinId = "plan-skew-in-" + Guid.NewGuid().ToString("N")[..8];
        var overId = "plan-skew-out-" + Guid.NewGuid().ToString("N")[..8];
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, withinId, "skew-in", "implemented");
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, overId, "skew-out", "implemented");
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root,
        [
            HubProjectionReadSeed.SpokePlan(workerId, repoId, withinId, "skew-in", "implemented",
                HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", "skew-in", "docs/plans/skew-in.md",
                    freshness: "fresh", at: fixedNow.AddSeconds(300).ToString("o")))),
            HubProjectionReadSeed.SpokePlan(workerId, repoId, overId, "skew-out", "implemented",
                HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", "skew-out", "docs/plans/skew-out.md",
                    freshness: "fresh", at: fixedNow.AddSeconds(301).ToString("o"))))
        ]);
        var within = (await RestListRowAsync(withinId)).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(within);
        Assert.Equal("fresh", HubProjectionReadTests.StrOrNull(within, "freshness"));
        Assert.Equal("match", HubProjectionReadTests.StrOrNull(within, "comparison"));
        Assert.Equal(0L, HubProjectionReadTests.LongOrNull(within, "ageSeconds"));

        var over = (await RestListRowAsync(overId)).GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(over);
        Assert.Equal("unknown", HubProjectionReadTests.StrOrNull(over, "freshness"));
        Assert.Equal("unknown", HubProjectionReadTests.StrOrNull(over, "comparison"));
        Assert.Equal("projection-unknown", HubProjectionReadTests.StrOrNull(over, "reason"));
        Assert.Equal(0L, HubProjectionReadTests.LongOrNull(over, "ageSeconds"));
        Assert.True(HubProjectionReadTests.Has(over, "projection"));
        Assert.Equal("path", HubProjectionReadTests.StrOrNull(over, "matchedBy"));
    }

    [Fact]
    public async Task StaleProjectionReasons_MapF3Tokens_AndUnknownTriggersFirstMatchWins()
    {
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var fixedNow = DateTimeOffset.UtcNow;
        using var clock = PinNow(fixedNow);
        var rows = new List<WorkerPlanRow>();
        var ids = new List<(string Label, string Id)>();
        var expected = new Dictionary<string, (string Freshness, string Comparison, string Reason)>();

        async Task<string> AddAsync(string label, EnginePlanProjection projection,
            string freshness, string comparison, string reason)
        {
            var id = $"plan-{label}-" + Guid.NewGuid().ToString("N")[..8];
            var slug = $"reason-{label}";
            await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, id, slug, "implemented");
            projection.PlanId = slug;
            projection.PlanFile = $"docs/plans/{slug}.md";
            rows.Add(HubProjectionReadSeed.SpokePlan(workerId, repoId, id, slug, "implemented",
                HubProjectionReadSeed.Envelope(projection)));
            expected[id] = (freshness, comparison, reason);
            ids.Add((label, id));
            return id;
        }

        var staleSpecs = new (string Label, string Error, string Reason)[]
        {
            ("startup", "startup-refresh-pending", "startup-refresh-pending"),
            ("lastrun", "last-run-failed: boom", "last-run-failed"),
            ("branchfail", "branch-fetch-failed: x", "branch-fetch-failed"),
            ("branchnoenable", "branch-fetch-not-enabled", "branch-fetch-not-enabled"),
            ("nofetch", "no-fetch", "no-fetch"),
            ("fetchfail", "fetch-failed: x", "fetch-failed"),
            ("noremote", "fetch-no-remote", "fetch-no-remote"),
            ("headnotmain", "engine-head-not-main", "engine-head-not-main"),
            ("other", "some unrecognized warning", "engine-stale")
        };
        foreach (var spec in staleSpecs)
        {
            await AddAsync(spec.Label, HubProjectionReadSeed.Projection("implemented", spec.Label,
                $"docs/plans/{spec.Label}.md", freshness: "stale", at: fixedNow.ToString("o"),
                error: spec.Error), "stale", "stale", spec.Reason);
        }

        var unknownSpecs = new (string Label, EnginePlanProjection Projection, string Reason)[]
        {
            ("stageerror", HubProjectionReadSeed.Projection("error", "stageerror", "docs/plans/stageerror.md",
                freshness: "fresh", at: fixedNow.ToString("o"), error: "deploy-facts-invalid: x", ledgerErrors: 1),
                "projection-error"),
            ("ledgerstage", HubProjectionReadSeed.Projection("ledger-invalid", "ledgerstage",
                "docs/plans/ledgerstage.md", freshness: "fresh", at: fixedNow.ToString("o"),
                error: "deploy-facts-invalid: x"), "ledger-invalid"),
            ("ledgererrors", HubProjectionReadSeed.Projection("implemented", "ledgererrors",
                "docs/plans/ledgererrors.md", freshness: "fresh", at: fixedNow.ToString("o"),
                error: "deploy-facts-invalid: x", ledgerErrors: 1), "ledger-invalid"),
            ("deployfacts", HubProjectionReadSeed.Projection("implemented", "deployfacts",
                "docs/plans/deployfacts.md", freshness: "fresh", at: fixedNow.ToString("o"),
                error: "deploy-facts-invalid: x"), "deploy-facts-invalid"),
            ("enginehead", HubProjectionReadSeed.Projection("implemented", "enginehead",
                "docs/plans/enginehead.md", freshness: "fresh", at: fixedNow.ToString("o"),
                error: "engine-head-unknown: x"), "engine-head-unknown"),
            ("freshunknown", HubProjectionReadSeed.Projection("implemented", "freshunknown",
                "docs/plans/freshunknown.md", freshness: "unknown", at: fixedNow.ToString("o")),
                "projection-unknown")
        };
        foreach (var spec in unknownSpecs)
        {
            await AddAsync(spec.Label, spec.Projection, "unknown", "unknown", spec.Reason);
        }

        // A non-empty engine error on a fresh row is detail only, never an unknown trigger.
        await AddAsync("detailerror", HubProjectionReadSeed.Projection("implemented", "detailerror",
            "docs/plans/detailerror.md", freshness: "fresh", at: fixedNow.ToString("o"),
            error: "warning only"), "fresh", "match", "");

        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root, rows);

        foreach (var (label, id) in ids)
        {
            var derived = (await RestListRowAsync(id)).GetProperty("derived");
            HubProjectionReadTests.AssertDerivedShape(derived);
            var exp = expected[id];
            Assert.Equal(exp.Freshness, HubProjectionReadTests.StrOrNull(derived, "freshness"));
            Assert.Equal(exp.Comparison, HubProjectionReadTests.StrOrNull(derived, "comparison"));
            Assert.Equal(exp.Reason, HubProjectionReadTests.StrOrNull(derived, "reason"));
            Assert.Equal("path", HubProjectionReadTests.StrOrNull(derived, "matchedBy"));
            Assert.True(HubProjectionReadTests.Has(derived, "projection"));
            Assert.Equal(0L, HubProjectionReadTests.LongOrNull(derived, "ageSeconds"));
        }
    }

    [Fact]
    public async Task DerivedOverlay_DoesNotChangeStoredStatusHistoryOrFilters()
    {
        var fixedNow = DateTimeOffset.UtcNow;
        using var clock = PinNow(fixedNow);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var planId = "plan-filter-" + Guid.NewGuid().ToString("N")[..8];
        const string slug = "filter-preserve";
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, planId, slug, "in_review");
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root,
        [
            HubProjectionReadSeed.SpokePlan(workerId, repoId, planId, slug, "in_review",
                HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", slug, $"docs/plans/{slug}.md",
                    freshness: "fresh", at: fixedNow.ToString("o"))))
        ]);
        var store = app.Get<IPlanStore>();
        await store.AddHistoryAsync(new HistoryRow
        {
            PlanId = planId, FromStatus = "submitted", ToStatus = "in_review",
            ActorType = "session", ActorHarness = "dsh", Note = "stored history",
            At = fixedNow.ToUnixTimeMilliseconds()
        });
        var historyBefore = (await store.HistoryAsync(planId))
            .Select(h => (h.ToStatus, h.Note)).ToList();
        var before = await store.GetAsync(planId);

        var row = await RestListRowAsync(planId);
        var derived = row.GetProperty("derived");
        HubProjectionReadTests.AssertDerivedShape(derived);
        Assert.Equal("mismatch", HubProjectionReadTests.StrOrNull(derived, "comparison"));
        Assert.Equal("implemented", HubProjectionReadTests.StrOrNull(derived, "mappedStatus"));
        Assert.Equal("in_review", HubProjectionReadTests.StrOrNull(derived, "storedStatus"));
        Assert.False(HubProjectionReadTests.BoolOrNull(derived, "matchesStored"));
        Assert.Equal("in_review", HubProjectionReadTests.StrOrNull(row, "status"));

        // Status filter uses the stored status, not the derived mapping.
        var inReview = HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/plans?status=in_review"));
        Assert.Contains(inReview.EnumerateArray(), r => r.GetProperty("id").GetString() == planId);
        var implemented = HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/plans?status=implemented"));
        Assert.DoesNotContain(implemented.EnumerateArray(), r => r.GetProperty("id").GetString() == planId);
        var ready = HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/plans?ready=true"));
        Assert.Contains(ready.EnumerateArray(), r => r.GetProperty("id").GetString() == planId);

        var detail = await RestDetailAsync(planId);
        HubProjectionReadTests.AssertSameDerived(derived, detail.GetProperty("derived"));
        var after = await store.GetAsync(planId);
        Assert.NotNull(after);
        Assert.Equal(before!.Status, after!.Status);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(historyBefore, (await store.HistoryAsync(planId)).Select(h => (h.ToStatus, h.Note)).ToList());
    }

    [Fact]
    public async Task WriteResponses_DoNotFabricateDerived_AndExcludedSurfacesStayUnchanged()
    {
        var fixedNow = DateTimeOffset.UtcNow;
        using var clock = PinNow(fixedNow);
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var planId = "plan-write-" + Guid.NewGuid().ToString("N")[..8];
        const string slug = "write-guard";
        await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, planId, slug, "implemented");
        await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root,
        [
            HubProjectionReadSeed.SpokePlan(workerId, repoId, planId, slug, "implemented",
                HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                    "implemented", slug, $"docs/plans/{slug}.md",
                    freshness: "fresh", at: fixedNow.ToString("o"))))
        ]);

        // Required read surface has the object, proving this row is actively projected.
        var listRow = await RestListRowAsync(planId);
        Assert.Equal("match", HubProjectionReadTests.StrOrNull(listRow.GetProperty("derived"), "comparison"));

        // PATCH /plans/{id}/metadata reuses PlanListItemJson for its write response; the
        // response must not fabricate a not-projected derived object.
        var patch = await app.Client.PatchAsJsonAsync($"/plans/{planId}/metadata",
            new { summary = "updated by write-guard test" });
        patch.EnsureSuccessStatusCode();
        var patchBody = HubProjectionReadTests.Parse(await patch.Content.ReadAsStringAsync());
        var writePlan = patchBody.GetProperty("plan");
        Assert.False(writePlan.TryGetProperty("derived", out var fabricated)
            && fabricated.ValueKind != JsonValueKind.Null,
            "write responses must not fabricate derived");
        Assert.Equal("implemented", writePlan.GetProperty("status").GetString());

        var overview = HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/overview"));
        AssertNoDerivedKey(overview, "REST /overview");
        var dashboard = HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/dashboard"));
        AssertNoDerivedKey(dashboard, "REST /dashboard");

        await using var client = await ConnectAsync();
        var mcpDashboard = HubProjectionReadTests.Parse(
            Text(await client.CallToolAsync("get_dashboard", new Dictionary<string, object?>())));
        AssertNoDerivedKey(mcpDashboard, "MCP get_dashboard");
    }
}

/// <summary>One fresh fixture for the exact MCP get_overview derivedComparisonCounts
/// (total/fresh/partition) and ReadPlan/read-surface consistency across every category.</summary>
public class HubProjectionCountsTests(FleetFixture app) : IClassFixture<FleetFixture>
{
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

    [Fact]
    public async Task GetAllCategories_AndCountsPartition_OnRestAndMcp()
    {
        var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, repoId, root, _) = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
        var fixedNow = DateTimeOffset.UtcNow;
        var fleet = app.Get<FleetService>();
        var previousClock = fleet.ProjectionNow;
        fleet.ProjectionNow = () => fixedNow;
        try
        {
            var rows = new List<WorkerPlanRow>();
            var planIds = new List<string>();
            var expected = new Dictionary<string, (string Freshness, string Comparison, string? Mapped, bool? Matches, string Reason)>();

            async Task<string> AddSpokeAsync(string label, string storedStatus, EnginePlanProjection projection,
                string freshness, string comparison, string? mapped, bool? matches, string reason)
            {
                var id = $"count-{label}-" + Guid.NewGuid().ToString("N")[..8];
                var slug = $"count-{label}";
                await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, id, slug, storedStatus);
                projection.PlanId = slug;
                projection.PlanFile = $"docs/plans/{slug}.md";
                projection.At = fixedNow.ToString("o");
                rows.Add(HubProjectionReadSeed.SpokePlan(workerId, repoId, id, slug, storedStatus,
                    HubProjectionReadSeed.Envelope(projection)));
                planIds.Add(id);
                expected[id] = (freshness, comparison, mapped, matches, reason);
                return id;
            }

            await AddSpokeAsync("match", "implemented",
                HubProjectionReadSeed.Projection("implemented", "match", "docs/plans/match.md"),
                "fresh", "match", "implemented", true, "");
            await AddSpokeAsync("mismatch", "in_review",
                HubProjectionReadSeed.Projection("implemented", "mismatch", "docs/plans/mismatch.md"),
                "fresh", "mismatch", "implemented", false, "");
            await AddSpokeAsync("baseline", "in_review",
                HubProjectionReadSeed.Projection("none", "baseline", "docs/plans/baseline.md"),
                "fresh", "needs-baseline", null, null, "");
            await AddSpokeAsync("legacy", "done",
                HubProjectionReadSeed.Projection("archived", "legacy", "docs/plans/legacy.md",
                    done: true, legacyTerminal: true),
                "fresh", "legacy-terminal", null, null, "");
            await AddSpokeAsync("archived-incomplete", "verified",
                HubProjectionReadSeed.Projection("archived-incomplete", "archived-incomplete",
                    "docs/plans/archived-incomplete.md"),
                "fresh", "archived-incomplete", null, null, "");
            await AddSpokeAsync("unknown", "implemented",
                HubProjectionReadSeed.Projection("error", "unknown", "docs/plans/unknown.md",
                    error: "boom", freshness: "fresh"),
                "unknown", "unknown", null, null, "projection-error");
            await AddSpokeAsync("stale", "implemented",
                HubProjectionReadSeed.Projection("implemented", "stale", "docs/plans/stale.md",
                    freshness: "stale", error: "no-fetch"),
                "stale", "stale", null, null, "no-fetch");
            await AddSpokeAsync("fixing", "fixing",
                HubProjectionReadSeed.Projection("implemented", "fixing", "docs/plans/fixing.md",
                    display: "fixing"),
                "fresh", "match", "fixing", true, "");
            await AddSpokeAsync("deferred", "deferred",
                HubProjectionReadSeed.Projection("started", "deferred", "docs/plans/deferred.md",
                    display: "deferred"),
                "fresh", "match", "deferred", true, "");
            await AddSpokeAsync("archived-done", "done",
                HubProjectionReadSeed.Projection("archived", "archived-done", "docs/plans/archived-done.md",
                    done: true),
                "fresh", "match", "done", true, "");
            await AddSpokeAsync("abandoned", "abandoned",
                HubProjectionReadSeed.Projection("abandoned", "abandoned", "docs/plans/abandoned.md"),
                "fresh", "match", "abandoned", true, "");

            // Hub-only row with an in-scope capability: not-projected/no-derived-row.
            var hubOnlyId = "count-hub-only-" + Guid.NewGuid().ToString("N")[..8];
            await HubProjectionReadSeed.HubPlanAsync(app, repoId, root, hubOnlyId, "count-hub-only", "in_review");
            planIds.Add(hubOnlyId);
            expected[hubOnlyId] = ("unknown", "not-projected", null, null, "no-derived-row");

            await HubProjectionReadSeed.ApplySnapshotAsync(app, workerId, repoName, root, rows);

            var list = HubProjectionReadTests.Parse(await app.Client.GetStringAsync("/plans"));
            Assert.Equal(12, list.GetArrayLength());
            Assert.DoesNotContain("derivedComparisonCounts", await app.Client.GetStringAsync("/plans"));
            foreach (var id in planIds)
            {
                var row = HubProjectionReadTests.RowById(list, id);
                var derived = row.GetProperty("derived");
                HubProjectionReadTests.AssertDerivedShape(derived);
                var exp = expected[id];
                Assert.Equal(exp.Freshness, HubProjectionReadTests.StrOrNull(derived, "freshness"));
                Assert.Equal(exp.Comparison, HubProjectionReadTests.StrOrNull(derived, "comparison"));
                Assert.Equal(exp.Mapped, HubProjectionReadTests.StrOrNull(derived, "mappedStatus"));
                Assert.Equal(exp.Matches, HubProjectionReadTests.BoolOrNull(derived, "matchesStored"));
                Assert.Equal(exp.Reason, HubProjectionReadTests.StrOrNull(derived, "reason"));

                var detail = HubProjectionReadTests.Parse(await app.Client.GetStringAsync($"/plans/{id}"));
                HubProjectionReadTests.AssertSameDerived(derived, detail.GetProperty("derived"));
            }

            await using var client = await ConnectAsync();
            var overview = HubProjectionReadTests.Parse(Text(
                await client.CallToolAsync("get_overview", new Dictionary<string, object?>())));
            var overviewPlans = overview.GetProperty("plans");
            Assert.Equal(12, overviewPlans.GetArrayLength());
            var counts = overview.GetProperty("derivedComparisonCounts");
            Assert.Equal(12, counts.GetProperty("total").GetInt32());
            Assert.Equal(9, counts.GetProperty("fresh").GetInt32());
            Assert.Equal(5, counts.GetProperty("matches").GetInt32());
            Assert.Equal(1, counts.GetProperty("mismatches").GetInt32());
            Assert.Equal(1, counts.GetProperty("needsBaseline").GetInt32());
            Assert.Equal(1, counts.GetProperty("legacyTerminal").GetInt32());
            Assert.Equal(1, counts.GetProperty("archivedIncomplete").GetInt32());
            Assert.Equal(1, counts.GetProperty("unknown").GetInt32());
            Assert.Equal(1, counts.GetProperty("stale").GetInt32());
            Assert.Equal(1, counts.GetProperty("notProjected").GetInt32());
            Assert.Equal(counts.GetProperty("total").GetInt32(),
                counts.GetProperty("fresh").GetInt32() + counts.GetProperty("unknown").GetInt32()
                + counts.GetProperty("stale").GetInt32() + counts.GetProperty("notProjected").GetInt32());
            Assert.Equal(counts.GetProperty("fresh").GetInt32(),
                counts.GetProperty("matches").GetInt32() + counts.GetProperty("mismatches").GetInt32()
                + counts.GetProperty("needsBaseline").GetInt32() + counts.GetProperty("legacyTerminal").GetInt32()
                + counts.GetProperty("archivedIncomplete").GetInt32());

            foreach (var id in planIds)
            {
                var listRow = HubProjectionReadTests.RowById(list, id);
                var overviewRow = HubProjectionReadTests.RowById(overviewPlans, id);
                HubProjectionReadTests.AssertSameDerived(listRow.GetProperty("derived"),
                    overviewRow.GetProperty("derived"));
                var read = HubProjectionReadTests.Parse(Text(await client.CallToolAsync("read_plan",
                    new Dictionary<string, object?> { ["planId"] = id })));
                HubProjectionReadTests.AssertSameDerived(listRow.GetProperty("derived"),
                    read.GetProperty("derived"));
            }
        }
        finally
        {
            fleet.ProjectionNow = previousClock;
        }
    }
}
