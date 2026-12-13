using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Core.Domain;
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
