using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Core.Domain;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// sessions-now-truth-cluster: the server-side Now query and the /overview sessions
/// registry. The rule itself is pinned unit-side (PlanNowTests); these prove the stores
/// and endpoints serve it — the surfaces the web UI actually reads.
/// </summary>
public class SessionsNowTruthTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private async Task<PlanRow> InsertPlanAsync(string repoId, string slug, string status,
        DateTimeOffset updated, bool blocked = false)
    {
        var store = app.Get<IPlanStore>();
        var row = new PlanRow
        {
            Id = Guid.NewGuid().ToString(), Slug = slug, Name = slug,
            RepositoryId = repoId, FilePath = $"/x/docs/plans/{slug}.md",
            Status = status, IsBlocked = blocked ? 1 : 0,
            ContentHash = "h-" + slug, Version = 1, Checked = 0, Total = 1,
            CreatedAt = updated.ToUnixTimeMilliseconds(),
            UpdatedAt = updated.ToUnixTimeMilliseconds(),
        };
        await store.InsertAsync(row);
        return row;
    }

    [Fact]
    public async Task NowQueryExcludesOldAndTerminalPlans()
    {
        // V1, endpoint-side: a fresh submitted plan is now; an 8-day-old submitted plan
        // and a touched-today verified plan are not; a blocked plan always is.
        var repoId = await app.RegisterRepositoryAsync();
        var fresh = await app.SubmitPlanAsync("Now fresh", AgentHQApp.PlanMarkdown());
        var old = await InsertPlanAsync(repoId, "now-old-submitted", "submitted", Now.AddDays(-8));
        var terminal = await InsertPlanAsync(repoId, "now-verified-today", "verified", Now);
        var blockedOld = await InsertPlanAsync(repoId, "now-blocked-old", "submitted", Now.AddDays(-60), blocked: true);

        var rows = await app.Client.GetFromJsonAsync<JsonElement>("/plans?now=true");
        var ids = rows.EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToHashSet();

        Assert.Contains(fresh.GetProperty("id").GetString(), ids);
        Assert.DoesNotContain(old.Id, ids);
        Assert.DoesNotContain(terminal.Id, ids);
        Assert.Contains(blockedOld.Id, ids);
    }

    [Fact]
    public async Task OverviewRegistryIsSelfDescribingAndLinksPlans()
    {
        // V2/V3: one recentSessions list where every entry carries who/status/started and
        // — when the session is a plan's session of record — the plan slug.
        var repoId = await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("Registry link", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        const string sessionId = "sess_registry_probe";
        await app.Get<ISessionStore>().UpsertAsync(new SessionInfo(
            sessionId, app.RepoRoot, "Registry probe session", "build", null,
            Now.AddHours(-2), Now.AddMinutes(-5), Archived: false, Deleted: false),
            repoId, excerpt: null);
        var linked = await app.Client.PatchAsJsonAsync($"/plans/{id}",
            new { sessionId });
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);

        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        var sessions = overview.GetProperty("recentSessions");
        Assert.True(sessions.ValueKind == JsonValueKind.Array);
        Assert.True(sessions.GetArrayLength() <= 15, "the registry is capped at 15");

        var entry = sessions.EnumerateArray().First(s => s.GetProperty("externalId").GetString() == sessionId);
        foreach (var field in new[] { "title", "repository", "updated", "started", "status", "taskType", "lastOutcome" })
            Assert.True(entry.TryGetProperty(field, out _), $"recentSessions[].{field}");
        Assert.Equal("active", entry.GetProperty("status").GetString());
        Assert.Equal("registry-link", entry.GetProperty("planSlug").GetString());
    }

    [Fact]
    public async Task OverviewRegistryIsOneRecencyOrderedPulseAcrossHubAndSpoke()
    {
        // V2, the load-bearing half: recentSessions is ONE recency-ordered pulse over hub and
        // spoke sessions, not two concatenated halves. The previous shape
        // (hub.Take(10) + spoke.Take(10)) puts every hub entry before every spoke entry, so the
        // strict interleaving asserted here is what tells the two apart — the self-describing
        // test alone stays green under that revert.
        var repoId = await app.RegisterRepositoryAsync();
        var sessionStore = app.Get<ISessionStore>();
        var workers = app.Get<IWorkerStore>();
        var workerService = app.Get<WorkerService>();
        var t = DateTimeOffset.UtcNow;

        const string hubNewer = "sess_pulse_hub_newer";
        const string hubOlder = "sess_pulse_hub_older";
        await sessionStore.UpsertAsync(new SessionInfo(
            hubNewer, app.RepoRoot, "Hub newer", "build", null,
            t.AddMinutes(-40), t.AddMinutes(-5), Archived: false, Deleted: false), repoId, excerpt: null);
        await sessionStore.UpsertAsync(new SessionInfo(
            hubOlder, app.RepoRoot, "Hub older", "build", null,
            t.AddHours(-1), t.AddMinutes(-20), Archived: false, Deleted: false), repoId, excerpt: null);

        // A fresh online spoke worker with a fresh (active) session that a spoke plan projection
        // links, plus a quiet (idle) session — both halves of the 30-minute activity rule.
        var identity = await app.Get<IdentityService>().CreateIdentityAsync(
            "pulse-" + Guid.NewGuid().ToString("N")[..8], "pw-pulse", "worker");
        var worker = await workerService.EnsureForIdentityAsync(identity.Id);
        const string workerName = "pulse-spoke";
        await workerService.RegisterAsync(worker.Id,
            new AgentHQ.Client.RegisterRequest(workerName, "test-machine", "1.0.0", []));
        await workers.TouchHeartbeatAsync(worker.Id, "1.0.0", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        const string spokeFresh = "sess_pulse_spoke_fresh";
        const string spokeQuiet = "sess_pulse_spoke_quiet";
        var spokeRepo = "pulse-" + Guid.NewGuid().ToString("N")[..8];
        WorkerSessionRow SpokeSession(string id, string title, DateTimeOffset created, DateTimeOffset updated) => new()
        {
            WorkerId = worker.Id, Provider = "zcode", ExternalId = id, RepositoryId = spokeRepo,
            Title = title, TaskType = "build", LastOutcome = "running",
            ExternalTimeCreated = created.ToUnixTimeMilliseconds(),
            ExternalTimeUpdated = updated.ToUnixTimeMilliseconds(),
            IngestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        await workers.ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = spokeRepo, RootPath = "/spoke/pulse" }],
            [new WorkerPlanRow
            {
                WorkerId = worker.Id, Id = "spoke-plan-1", Slug = "spoke-linked", Name = "Spoke linked",
                RepositoryId = spokeRepo, FilePath = "/spoke/docs/plans/spoke-linked.md",
                Status = "implementing", SessionExternalId = spokeFresh, ContentHash = "h-spoke",
                Checked = 1, Total = 2, Version = 1,
                CreatedAt = t.AddHours(-2).ToUnixTimeMilliseconds(),
                UpdatedAt = t.AddMinutes(-1).ToUnixTimeMilliseconds(),
            }],
            [],
            [SpokeSession(spokeFresh, "Spoke fresh", t.AddHours(-1), t.AddMinutes(-1)),
             SpokeSession(spokeQuiet, "Spoke quiet", t.AddHours(-4), t.AddHours(-3))],
            [], []);

        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        var list = overview.GetProperty("recentSessions").EnumerateArray().ToList();

        // One pulse: the whole list descends by recency, hub and spoke entries mixed in.
        for (var i = 1; i < list.Count; i++)
            Assert.True(
                list[i - 1].GetProperty("updated").GetDateTimeOffset()
                >= list[i].GetProperty("updated").GetDateTimeOffset(),
                $"recentSessions must be recency-ordered; entry {i - 1} precedes {i} out of order");

        int IndexOf(string externalId) =>
            list.FindIndex(s => s.GetProperty("externalId").GetString() == externalId);
        var spokeFreshIdx = IndexOf(spokeFresh);
        var hubNewerIdx = IndexOf(hubNewer);
        var hubOlderIdx = IndexOf(hubOlder);
        var spokeQuietIdx = IndexOf(spokeQuiet);
        Assert.True(spokeFreshIdx >= 0 && hubNewerIdx > spokeFreshIdx
                    && hubOlderIdx > hubNewerIdx && spokeQuietIdx > hubOlderIdx,
            $"hub and spoke interleave by recency (spoke {spokeFreshIdx}, hub {hubNewerIdx}, "
            + $"hub {hubOlderIdx}, spoke {spokeQuietIdx}), not as two concatenated halves");

        var fresh = list[spokeFreshIdx];
        Assert.Equal(workerName, fresh.GetProperty("worker").GetString());
        Assert.Equal("active", fresh.GetProperty("status").GetString());
        Assert.True(fresh.TryGetProperty("started", out _), "spoke entries carry started");
        Assert.Equal("spoke-linked", fresh.GetProperty("planSlug").GetString());

        Assert.Equal("idle", list[spokeQuietIdx].GetProperty("status").GetString());
        Assert.False(list[spokeQuietIdx].TryGetProperty("planSlug", out var quietSlug)
                     && quietSlug.ValueKind == JsonValueKind.String,
            "an unlinked session carries no planSlug");
    }

    [Fact]
    public async Task RendererReadsOnlyFieldsTheApiServes()
    {
        // V3, contract-side: every field renderSessions reads must exist in the wire shape.
        var js = await app.Client.GetStringAsync("/app.js");
        foreach (var field in new[] { "externalId", "title", "repository", "updated", "started",
                     "worker", "status", "planSlug" })
            Assert.Contains($"s.{field}", js);
        // The plan link is wired: a session-plan anchor opens the plan by slug.
        Assert.Contains("session-plan", js);
        Assert.Contains("$(\"#sessions\").addEventListener(\"click\"", js);
        // The Now chip consumes the server set, not a client-side re-derivation.
        Assert.Contains("state.now.has(p.id)", js);
        Assert.DoesNotContain("STALE_AFTER_MS", js);
    }
}
