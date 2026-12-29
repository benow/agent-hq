using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using AgentHQ.Core.Auth;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Dapper;
using DbUp;
using DbUp.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.TestHost;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Activity-dashboard verification (V1–V5) without Docker: pure PlanBoard rules, finished_at
/// migration backfill + lifecycle transitions on SQLite, and the REST/MCP snapshot over a real
/// in-memory host (hub + spoke projections). PostgreSQL coverage lives in
/// <see cref="ActivityDashboardPgTests"/> and skips with a named reason when Docker is absent.
/// </summary>
public class PlanBoardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static BoardPlan Plan(string id, string status, long priority = 0, bool blocked = false,
        string? session = null, DateTimeOffset? created = null, DateTimeOffset? updated = null,
        DateTimeOffset? finished = null, string? reason = null,
        string? claimedBy = null, DateTimeOffset? claimedAt = null) => new(
        id, id, id, "repo-" + id, status, priority, blocked, reason, session, null,
        1, 2, 1, created ?? Now.AddDays(-1), updated ?? Now.AddDays(-1), finished, null,
        ClaimedBy: claimedBy, ClaimedAt: claimedAt);

    private static readonly IReadOnlyList<BoardDependency> NoDeps = Array.Empty<BoardDependency>();

    [Fact]
    public void Buckets_Ordering_Dependencies_And_Attention_Are_Pinned()
    {
        var plans = new[]
        {
            // in progress: one live session, one idle session, one with no linked session
            Plan("ip1", "implementing", priority: 1, session: "live-sess", updated: Now.AddMinutes(-10)),
            Plan("ip2", "verifying", priority: 3, session: "idle-sess", updated: Now.AddMinutes(-20)),
            Plan("ip3", "fixing", priority: 2),
            // queued candidates
            Plan("q1", "in_review", priority: 5, created: Now.AddDays(-2)),
            Plan("q2", "in_review", priority: 10, created: Now.AddDays(-3)),
            Plan("q3", "in_review", priority: 10, created: Now.AddDays(-1)),
            Plan("qb", "in_review", priority: 100, blocked: true, reason: "waiting on upstream", created: Now.AddDays(-4)),
            Plan("qdep", "in_review", priority: 50, created: Now.AddDays(-5)),
            Plan("qready", "in_review", priority: 4, created: Now.AddDays(-6)),
            // verification queue
            Plan("v1", "implemented", priority: 7),
            // terminal plans: recent, old, and one with no recorded finish time
            Plan("donePlan", "done", finished: Now.AddDays(-2)),
            Plan("verifiedPlan", "verified", finished: Now.AddDays(-20)),
            Plan("oldDone", "done", finished: Now.AddDays(-30)),
            Plan("vnull", "verified"),
        };
        var deps = new[]
        {
            new BoardDependency("qdep", "ip1"),          // unmet: implementing
            new BoardDependency("qready", "donePlan"),   // met
            new BoardDependency("qready", "verifiedPlan"), // met
            new BoardDependency("qb", "ip1"),            // unmet
            new BoardDependency("qb", "donePlan"),       // met
        };
        var sessions = new[]
        {
            new BoardSession("live-sess", "Working now", Now.AddMinutes(-5), null),
            new BoardSession("idle-sess", "Quiet session", Now.AddMinutes(-60), null),
            new BoardSession("other-sess", "Unlinked live", Now.AddMinutes(-1), "spoke-a"),
        };

        var snap = PlanBoard.Build(plans, deps, sessions, finishedMinutes: 7 * 24 * 60, now: Now);

        // -- inProgress: priority desc, then updated desc; liveness/stalled on each card
        Assert.Equal(new[] { "ip2", "ip3", "ip1" }, snap.InProgress.Select(i => i.Id));
        var ip1 = snap.InProgress.Single(i => i.Id == "ip1");
        var ip2 = snap.InProgress.Single(i => i.Id == "ip2");
        var ip3 = snap.InProgress.Single(i => i.Id == "ip3");
        Assert.True(ip1.SessionLive);
        Assert.False(ip1.Stalled);
        Assert.Equal("active", ip1.Session!.Status);
        Assert.Equal("live-sess", ip1.Session.Id);
        Assert.False(ip2.SessionLive);
        Assert.True(ip2.Stalled);
        Assert.Equal("idle", ip2.Session!.Status);
        Assert.Null(ip3.Session);
        Assert.False(ip3.SessionLive);
        Assert.True(ip3.Stalled);

        // -- queued: ready only, priority desc then created_at asc, ranks 1..n
        Assert.Equal(new[] { "q2", "q3", "q1", "qready" }, snap.Queued.Select(i => i.Id));
        Assert.Equal(new[] { 1, 2, 3, 4 }, snap.Queued.Select(i => i.Rank!.Value));
        Assert.DoesNotContain(snap.Queued, i => i.Id == "qb");    // blocked is never ready
        Assert.DoesNotContain(snap.Queued, i => i.Id == "qdep");  // unmet dependency
        var qready = snap.Queued.Single(i => i.Id == "qready");
        Assert.Equal(new[] { "donePlan", "verifiedPlan" }, qready.Dependencies.Select(d => d.Id));
        Assert.All(qready.Dependencies, d => Assert.True(d.Met));
        Assert.Empty(qready.UnmetDependencies);
        Assert.Empty(snap.Queued.Single(i => i.Id == "q2").Dependencies);

        // -- verification queue: implemented
        Assert.Equal(new[] { "v1" }, snap.VerificationQueue.Select(i => i.Id));

        // -- recently finished: terminal with finishedAt inside 7 days, newest first
        Assert.Equal(new[] { "donePlan" }, snap.RecentlyFinished.Select(i => i.Id));

        // -- attention: blocked (with reason + unmet blockers), stalled in-progress, verification queue
        var blocked = Assert.Single(snap.Attention.Blocked);
        Assert.Equal("qb", blocked.Id);
        Assert.True(blocked.Blocked);
        Assert.Equal("waiting on upstream", blocked.BlockedReason);
        Assert.Equal(new[] { "ip1" }, blocked.UnmetDependencies.Select(d => d.Id));
        Assert.Equal(new[] { "ip1", "donePlan" }, blocked.Dependencies.Select(d => d.Id));
        Assert.Equal(new[] { "ip2", "ip3" }, snap.Attention.StalledInProgress.Select(i => i.Id));
        Assert.Equal(new[] { "v1" }, snap.Attention.VerificationQueue.Select(i => i.Id));

        // -- counts are true totals; attention counts distinct plans
        Assert.Equal(new BoardCounts(
            InProgress: 3, Queued: 4, VerificationQueue: 1, RecentlyFinished: 1,
            Blocked: 1, Stalled: 2, Attention: 4), snap.Counts);

        // -- active sessions are live only, recency-ordered, joined to the plan of record
        Assert.Equal(new[] { "other-sess", "live-sess" }, snap.ActiveSessions.Select(s => s.Id));
        Assert.All(snap.ActiveSessions, s => Assert.Equal("active", s.Status));
        var live = snap.ActiveSessions.Single(s => s.Id == "live-sess");
        Assert.Equal("ip1", live.PlanId);
        Assert.Equal("ip1", live.PlanSlug);
        Assert.Null(snap.ActiveSessions.Single(s => s.Id == "other-sess").PlanId);
        Assert.Equal("spoke-a", snap.ActiveSessions.Single(s => s.Id == "other-sess").Worker);
    }

    [Fact]
    public void Build_Liveness_And_Blocked_InProgress_On_The_Board()
    {
        var buildLive = Plan("build-live", "implementing", session: "bc-build");
        var buildStale = Plan("build-stale", "implementing", session: "bc-stale");
        var both = Plan("both", "implementing", session: "s-both");
        var blocked = Plan("blocked-ip", "verifying", blocked: true, reason: "parked on a human", session: "s-none");
        var sessions = new[]
        {
            // build.step rows: live at exactly the 15-minute boundary, stale 1 ms past it.
            new BoardSession("bc-build", "build activity", Now - PlanBoard.BuildLiveWindow, null, "build"),
            new BoardSession("bc-stale", "build activity", Now - PlanBoard.BuildLiveWindow - TimeSpan.FromMilliseconds(1), null, "build"),
            // registry row stale at 40 min, build step 5 min ago -> live through the build step.
            new BoardSession("s-both", "Both", Now.AddMinutes(-40), null),
            new BoardSession("s-both", "build activity", Now.AddMinutes(-5), null, "build"),
            // fresh registry row + build step -> live, source registry (the stronger source).
            new BoardSession("s-reg", "Registry", Now.AddMinutes(-2), null),
            new BoardSession("s-reg", "build activity", Now.AddMinutes(-1), null, "build"),
        };

        var snap = PlanBoard.Build(new[] { buildLive, buildStale, both, blocked }, NoDeps, sessions, 7 * 24 * 60, Now);

        // Blocked in-progress row: not in inProgress, not stalled, still in attention.blocked.
        Assert.DoesNotContain(snap.InProgress, i => i.Id == "blocked-ip");
        var blockedRow = snap.Attention.Blocked.Single(i => i.Id == "blocked-ip");
        Assert.True(blockedRow.Blocked);
        Assert.Equal("parked on a human", blockedRow.BlockedReason);
        Assert.False(blockedRow.Stalled);
        Assert.DoesNotContain(snap.Attention.StalledInProgress, i => i.Id == "blocked-ip");
        Assert.Equal(3, snap.Counts.InProgress);   // build-live, build-stale, both
        Assert.Equal(1, snap.Counts.Stalled);      // build-stale only

        var live = snap.InProgress.Single(i => i.Id == "build-live");
        Assert.True(live.SessionLive);
        Assert.False(live.Stalled);
        Assert.Equal("active", live.Session!.Status);
        var stale = snap.InProgress.Single(i => i.Id == "build-stale");
        Assert.False(stale.SessionLive);
        Assert.True(stale.Stalled);
        Assert.Equal("idle", stale.Session!.Status);
        var bothItem = snap.InProgress.Single(i => i.Id == "both");
        Assert.True(bothItem.SessionLive);
        Assert.False(bothItem.Stalled);
        Assert.Equal("Both", bothItem.Session!.Title); // registry metadata wins over the build row

        var active = snap.ActiveSessions.ToDictionary(s => s.Id);
        Assert.Equal("build", active["bc-build"].Source);
        Assert.DoesNotContain("bc-stale", active.Keys);
        Assert.Equal("build", active["s-both"].Source);
        Assert.Equal("build-live", active["bc-build"].PlanId);
        Assert.Equal("both", active["s-both"].PlanId);
        Assert.Equal("registry", active["s-reg"].Source);
    }

    [Fact]
    public void Live_Claim_Is_Liveness_For_Stalled_And_Attention()
    {
        // DSH/GLM workers claim without registering a session: in-progress + live claim +
        // missing session is active work, not stalled.
        var claimMissing = Plan("claim-missing", "implementing", session: "sess-never-seen",
            claimedBy: "dsh-worker", claimedAt: Now.AddMinutes(-5));
        var claimIdle = Plan("claim-idle", "verifying", session: "idle-sess",
            claimedBy: "dsh-worker", claimedAt: Now.AddMinutes(-10));
        // An expired claim with no live session falls back to stalled.
        var claimStale = Plan("claim-stale", "fixing", session: "idle-sess",
            claimedBy: "gone-worker", claimedAt: Now.AddMinutes(-45));
        // A stale claim with no linked session at all also stays stalled.
        var staleNoSession = Plan("claim-stale-none", "implementing",
            claimedBy: "gone-worker", claimedAt: Now.AddMinutes(-45));
        // Live session liveness is unchanged (no claim needed).
        var liveSession = Plan("live-sess-plan", "implementing", session: "live-sess");
        // Blocked with a live claim: still blocked attention, never stalled, not in inProgress.
        var blockedLiveClaim = Plan("blocked-claim", "implementing", blocked: true,
            reason: "parked on a human", claimedBy: "dsh-worker", claimedAt: Now.AddMinutes(-2));
        var sessions = new[]
        {
            new BoardSession("idle-sess", "Quiet", Now.AddMinutes(-60), null),
            new BoardSession("live-sess", "Working now", Now.AddMinutes(-2), null),
        };

        var snap = PlanBoard.Build(
            new[] { claimMissing, claimIdle, claimStale, staleNoSession, liveSession, blockedLiveClaim },
            NoDeps, sessions, 7 * 24 * 60, Now);

        // Live claim + missing/idle session => not stalled, not in stalled attention, not counted.
        var missingItem = snap.InProgress.Single(i => i.Id == "claim-missing");
        Assert.False(missingItem.SessionLive);
        Assert.True(missingItem.ClaimLive);
        Assert.False(missingItem.Stalled);
        Assert.Equal("missing", missingItem.Session!.Status);
        Assert.DoesNotContain(snap.Attention.StalledInProgress, i => i.Id == "claim-missing");

        var idleItem = snap.InProgress.Single(i => i.Id == "claim-idle");
        Assert.False(idleItem.SessionLive);
        Assert.Equal("idle", idleItem.Session!.Status);
        Assert.True(idleItem.ClaimLive);
        Assert.False(idleItem.Stalled);
        Assert.DoesNotContain(snap.Attention.StalledInProgress, i => i.Id == "claim-idle");

        // Expired claim + no live session => stalled and counted.
        var staleItem = snap.InProgress.Single(i => i.Id == "claim-stale");
        Assert.False(staleItem.ClaimLive);
        Assert.False(staleItem.SessionLive);
        Assert.True(staleItem.Stalled);
        Assert.Contains(snap.Attention.StalledInProgress, i => i.Id == "claim-stale");
        var staleNoneItem = snap.InProgress.Single(i => i.Id == "claim-stale-none");
        Assert.False(staleNoneItem.ClaimLive);
        Assert.True(staleNoneItem.Stalled);
        Assert.Contains(snap.Attention.StalledInProgress, i => i.Id == "claim-stale-none");

        // Live session unchanged.
        var liveItem = snap.InProgress.Single(i => i.Id == "live-sess-plan");
        Assert.True(liveItem.SessionLive);
        Assert.False(liveItem.ClaimLive);
        Assert.False(liveItem.Stalled);

        // Blocked unchanged: a live claim never removes it from blocked attention or makes it
        // stalled / in-progress.
        Assert.DoesNotContain(snap.InProgress, i => i.Id == "blocked-claim");
        var blockedItem = snap.Attention.Blocked.Single(i => i.Id == "blocked-claim");
        Assert.True(blockedItem.Blocked);
        Assert.True(blockedItem.ClaimLive);
        Assert.False(blockedItem.Stalled);
        Assert.DoesNotContain(snap.Attention.StalledInProgress, i => i.Id == "blocked-claim");

        // List and count agree: only the two stale-claim rows are stalled.
        Assert.Equal(new[] { "claim-stale", "claim-stale-none" },
            snap.Attention.StalledInProgress.Select(i => i.Id));
        Assert.Equal(2, snap.Counts.Stalled);
        Assert.Equal(5, snap.Counts.InProgress);
        Assert.Equal(1, snap.Counts.Blocked);
    }

    [Fact]
    public void Queued_Ordering_Pins_Priority_Then_CreatedAt_Ascending_And_Rank()
    {
        // V1: priority desc, then created_at asc — not updated_at, not status order.
        var plans = new[]
        {
            Plan("a", "in_review", priority: 1, created: Now.AddDays(-5), updated: Now),
            Plan("b", "in_review", priority: 9, created: Now.AddDays(-4), updated: Now.AddMinutes(-30)),
            Plan("c", "in_review", priority: 9, created: Now.AddDays(-2), updated: Now.AddDays(-10)),
            Plan("d", "in_review", priority: 5, created: Now.AddDays(-6), updated: Now),
        };

        var snap = PlanBoard.Build(plans, NoDeps, Array.Empty<BoardSession>(), 7 * 24 * 60, Now);

        Assert.Equal(new[] { "b", "c", "d", "a" }, snap.Queued.Select(i => i.Id));
        Assert.Equal(new[] { 1, 2, 3, 4 }, snap.Queued.Select(i => i.Rank!.Value));
    }

    [Fact]
    public void Ready_Requires_Every_Dependency_Verified_Or_Done()
    {
        var plans = new[]
        {
            Plan("candidate", "in_review"),
            Plan("missing", "implemented"),
            Plan("verified", "verified"),
            Plan("done", "done"),
            Plan("checks", "in_review"),
            Plan("checks2", "in_review"),
            // blocked with no dependencies: the blocked flag alone must keep it out of the queue
            Plan("blockedReady", "in_review", priority: 99, blocked: true, reason: "held"),
        };
        var deps = new[]
        {
            new BoardDependency("candidate", "missing"), // implemented is not enough
            new BoardDependency("checks", "verified"),
            new BoardDependency("checks2", "done"),
        };

        var snap = PlanBoard.Build(plans, deps, Array.Empty<BoardSession>(), 7 * 24 * 60, Now);

        Assert.Equal(new[] { "checks", "checks2" }, snap.Queued.Select(i => i.Id));
        Assert.DoesNotContain(snap.Queued, i => i.Id == "candidate");
        Assert.DoesNotContain(snap.Queued, i => i.Id == "blockedReady");
        // sanity: unmet deps do not put a plan in blocked — only the explicitly blocked plan is
        var blocked = Assert.Single(snap.Attention.Blocked);
        Assert.Equal("blockedReady", blocked.Id);
    }

    [Fact]
    public void FinishedMinutes_Applies_To_RecentlyFinished_With_Inclusive_Boundary()
    {
        // dashboard-evidence-and-filters R4: 29:59 in, exactly 30:00 in, 30:01 out.
        var plans = new[]
        {
            Plan("in2999", "verified", finished: Now - TimeSpan.FromMinutes(29) - TimeSpan.FromSeconds(59)),
            Plan("edge", "done", finished: Now - TimeSpan.FromMinutes(30)),
            Plan("out3001", "done", finished: Now - TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1)),
            Plan("old2d", "done", finished: Now.AddDays(-2)),
            Plan("nofinish", "verified"),
        };

        var def = PlanBoard.Build(plans, NoDeps, Array.Empty<BoardSession>(), PlanBoard.DefaultFinishedMinutes, Now);
        Assert.Equal(PlanBoard.DefaultFinishedMinutes, def.FinishedMinutes);
        Assert.Equal(new[] { "in2999", "edge" }, def.RecentlyFinished.Select(i => i.Id));
        Assert.Equal(2, def.Counts.RecentlyFinished);
        Assert.Equal(PlanBoard.DefaultWindowDays, def.WindowDays);
        Assert.Equal(4, def.FinishedInWindow); // legacy 7-day count includes the 2-day-old finish

        // override in minutes
        var ten = PlanBoard.Build(plans, NoDeps, Array.Empty<BoardSession>(), 10, Now);
        Assert.Empty(ten.RecentlyFinished);
        Assert.Equal(10, ten.FinishedMinutes);
        var threeDays = PlanBoard.Build(plans, NoDeps, Array.Empty<BoardSession>(), 3 * 24 * 60, Now);
        Assert.Equal(new[] { "in2999", "edge", "out3001", "old2d" }, threeDays.RecentlyFinished.Select(i => i.Id));

        // 7-day compatibility count only looks at legacyWindowDays, never changes the lane.
        var legacy = PlanBoard.Build(plans, NoDeps, Array.Empty<BoardSession>(), 30, Now, legacyWindowDays: 1);
        Assert.Equal(new[] { "in2999", "edge" }, legacy.RecentlyFinished.Select(i => i.Id));
        Assert.Equal(3, legacy.FinishedInWindow); // now-2d excluded from 1 day

        // clamp: 1..10080
        Assert.Equal(1, PlanBoard.ClampFinishedMinutes(0));
        Assert.Equal(10080, PlanBoard.ClampFinishedMinutes(100000));
        Assert.False(PlanBoard.IsValidWindowDays(0));
        Assert.False(PlanBoard.IsValidWindowDays(366));
        Assert.True(PlanBoard.IsValidWindowDays(1));
        Assert.True(PlanBoard.IsValidWindowDays(365));
    }

    [Fact]
    public void Session_Liveness_Window_Is_Thirty_Minutes_Both_Sides()
    {
        var live = Plan("live", "implementing", session: "s-live");
        var idle = Plan("idle", "implementing", session: "s-idle");
        var sessions = new[]
        {
            new BoardSession("s-live", "Live", Now - PlanBoard.SessionLiveWindow, null),
            new BoardSession("s-idle", "Idle", Now - PlanBoard.SessionLiveWindow - TimeSpan.FromMilliseconds(1), null),
        };

        var snap = PlanBoard.Build(new[] { live, idle }, NoDeps, sessions, 7 * 24 * 60, Now);

        Assert.False(snap.InProgress.Single(i => i.Id == "live").Stalled);
        Assert.True(snap.InProgress.Single(i => i.Id == "idle").Stalled);
        Assert.Equal(new[] { "s-live" }, snap.ActiveSessions.Select(s => s.Id));
        Assert.Equal(new[] { "idle" }, snap.Attention.StalledInProgress.Select(i => i.Id));
    }

    [Fact]
    public void Lists_Are_Bounded_While_Counts_Stay_Totals()
    {
        var plans = Enumerable.Range(0, PlanBoard.MaxQueued + 5)
            .Select(i => Plan($"q{i:000}", "in_review", priority: 100 - i, created: Now.AddMinutes(-i)))
            .ToList();
        var sessions = Enumerable.Range(0, PlanBoard.MaxActiveSessions + 5)
            .Select(i => new BoardSession($"s{i:00}", "T", Now.AddMinutes(-i), null))
            .ToList();

        var snap = PlanBoard.Build(plans, NoDeps, sessions, 7 * 24 * 60, Now);

        Assert.Equal(PlanBoard.MaxQueued + 5, snap.Counts.Queued);
        Assert.Equal(PlanBoard.MaxQueued, snap.Queued.Count);
        Assert.Equal("q000", snap.Queued.First().Id);
        Assert.Equal(PlanBoard.MaxQueued, snap.Queued.Last().Rank);
        Assert.Equal(PlanBoard.MaxActiveSessions + 5, sessions.Count);
        Assert.Equal(PlanBoard.MaxActiveSessions, snap.ActiveSessions.Count);
    }
}

/// <summary>Quiet host for the dashboard tests: they never write plan files for a watcher to
/// see, so the ZCode watcher is off and repositories are registered through the store (no
/// per-repo inotify instances) — the same inotify-budget discipline as the auth fixtures.</summary>
public sealed class DashboardApp : AgentHQApp
{
    public DashboardApp() { StartWatchers = false; }
}

public class ActivityDashboardTests(DashboardApp app) : IClassFixture<DashboardApp>
{
    private const string PlanMd = """
        # Plan
        User impact: dashboard test impact
        Origin: dashboard test

        ## Goal
        dashboard test

        ## Steps
        - [ ] step one
        - [ ] step two

        ## Status Log
        """;

    private async Task<string> NewQuietRepoAsync()
    {
        var root = Path.Combine(app.RootDir, "dash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans"));
        var row = await app.Get<IRepositoryStore>().RegisterAsync(root, "zcode", externalId: null);
        return row.Id;
    }

    private async Task<string> SubmitAsync(string repoRef, string name)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new { repo = repoRef, name, markdown = PlanMd });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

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

    private async Task SetPriorityAsync(string id, long priority)
    {
        var resp = await app.Client.PatchAsJsonAsync($"/plans/{id}", new { priority });
        resp.EnsureSuccessStatusCode();
    }

    private async Task<JsonElement> DashboardAsync(int? windowDays = null, int? finishedMinutes = null)
    {
        var query = new List<string>();
        if (windowDays is not null) query.Add($"windowDays={windowDays}");
        if (finishedMinutes is not null) query.Add($"finishedMinutes={finishedMinutes}");
        var url = query.Count == 0 ? "/dashboard" : "/dashboard?" + string.Join("&", query);
        var resp = await app.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Dashboard_Endpoint_Returns_Fleet_Buckets_Ordering_Window_And_Attention()
    {
        var repoId = await NewQuietRepoAsync();

        // A verified plan: recently finished, and a satisfied dependency for the queue.
        var verifiedId = await SubmitAsync(repoId, "dash verified");
        await SetPriorityAsync(verifiedId, 700);
        await MoveAsync(verifiedId, "start", "review", "implement", "implemented", "verify", "pass");

        // A done plan finished outside the 7-day window (finished_at backdated like history).
        var oldId = await SubmitAsync(repoId, "dash old done");
        await MoveAsync(oldId, "start", "review", "implement", "implemented", "verify", "pass", "done");
        await using (var conn = app.Get<AgentHqDb>().Open())
        {
            await conn.ExecuteAsync("UPDATE plans SET finished_at = @at WHERE id = @id",
                new { at = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds(), id = oldId });
        }

        // In progress (no linked session, claim released => stalled).
        var implId = await SubmitAsync(repoId, "dash implementing");
        await SetPriorityAsync(implId, 710);
        await MoveAsync(implId, "start", "review", "implement");
        // The implement command claims for the actor session ("ui"); release it so this row
        // is the stale/no-session stalled case rather than live-claimed active work.
        var release = await app.Client.PostAsJsonAsync($"/plans/{implId}/release",
            new { sessionId = "ui", note = "dashboard fixture: unclaimed in-progress" });
        Assert.True(release.IsSuccessStatusCode,
            $"release refused: {release.StatusCode} {await release.Content.ReadAsStringAsync()}");

        // Queued: high priority first; low depends on the verified plan (met).
        var queuedHighId = await SubmitAsync(repoId, "dash queued high");
        await SetPriorityAsync(queuedHighId, 720);
        await MoveAsync(queuedHighId, "start", "review");
        var queuedLowId = await SubmitAsync(repoId, "dash queued low");
        await SetPriorityAsync(queuedLowId, 711);
        await MoveAsync(queuedLowId, "start", "review");
        var depResp = await app.Client.PostAsJsonAsync($"/plans/{queuedLowId}/dependencies",
            new { requiresPlanId = verifiedId });
        depResp.EnsureSuccessStatusCode();

        // Blocked in_review with an unmet dependency (impl is implementing).
        var blockedId = await SubmitAsync(repoId, "dash blocked");
        await SetPriorityAsync(blockedId, 730);
        await MoveAsync(blockedId, "start", "review");
        (await app.Client.PostAsJsonAsync($"/plans/{blockedId}/dependencies",
            new { requiresPlanId = implId })).EnsureSuccessStatusCode();
        (await app.Client.PatchAsJsonAsync($"/plans/{blockedId}/status",
            new { blocked = true, note = "waiting on upstream", by = "andy" })).EnsureSuccessStatusCode();

        // Verification queue.
        var verId = await SubmitAsync(repoId, "dash verification");
        await SetPriorityAsync(verId, 705);
        await MoveAsync(verId, "start", "review", "implement", "implemented");

        var dash = await DashboardAsync();
        Assert.Equal(30, dash.GetProperty("finishedMinutes").GetInt32());
        Assert.Equal(7, dash.GetProperty("windowDays").GetInt32());

        var inProgress = dash.GetProperty("inProgress").EnumerateArray().ToList();
        var impl = inProgress.Single(i => i.GetProperty("id").GetString() == implId);
        Assert.Equal("implementing", impl.GetProperty("status").GetString());
        Assert.False(impl.GetProperty("sessionLive").GetBoolean());
        Assert.True(impl.GetProperty("stalled").GetBoolean());
        Assert.Equal(0, impl.GetProperty("progress").GetProperty("checkedCount").GetInt32());
        Assert.Equal(2, impl.GetProperty("progress").GetProperty("total").GetInt32());
        // The UI command path links the actor session ("ui"), which the registry does not
        // know: the card carries the linked-session state (not live) instead of guessing.
        var implSession = impl.GetProperty("session");
        Assert.False(implSession.GetProperty("live").GetBoolean());
        Assert.NotEqual("active", implSession.GetProperty("status").GetString());

        var queued = dash.GetProperty("queued").EnumerateArray().ToList();
        var high = queued.Single(i => i.GetProperty("id").GetString() == queuedHighId);
        var low = queued.Single(i => i.GetProperty("id").GetString() == queuedLowId);
        Assert.True(high.GetProperty("rank").GetInt32() < low.GetProperty("rank").GetInt32());
        Assert.True(queued.FindIndex(i => i.GetProperty("id").GetString() == queuedHighId)
                    < queued.FindIndex(i => i.GetProperty("id").GetString() == queuedLowId));
        Assert.DoesNotContain(queued, i => i.GetProperty("id").GetString() == blockedId);
        var lowDeps = low.GetProperty("dependencies").EnumerateArray().ToList();
        var verifiedDep = Assert.Single(lowDeps);
        Assert.Equal(verifiedId, verifiedDep.GetProperty("id").GetString());
        Assert.True(verifiedDep.GetProperty("met").GetBoolean());
        Assert.Empty(low.GetProperty("unmetDependencies").EnumerateArray());

        var verification = dash.GetProperty("verificationQueue").EnumerateArray().ToList();
        Assert.Contains(verification, i => i.GetProperty("id").GetString() == verId);

        var finished = dash.GetProperty("recentlyFinished").EnumerateArray().ToList();
        var verifiedRow = finished.Single(i => i.GetProperty("id").GetString() == verifiedId);
        Assert.True(verifiedRow.TryGetProperty("finishedAt", out var finishedAt));
        Assert.True(finishedAt.GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(-1));
        Assert.DoesNotContain(finished, i => i.GetProperty("id").GetString() == oldId);
        // legacy 7-day compatibility count includes the 2-day-old done plan
        Assert.True(dash.GetProperty("finishedInWindow").GetInt32() >= 2);

        // finishedMinutes override widens the lane; legacy windowDays never changes the lane.
        var wide = await DashboardAsync(finishedMinutes: 3 * 24 * 60);
        Assert.Equal(3 * 24 * 60, wide.GetProperty("finishedMinutes").GetInt32());
        var wideFinished = wide.GetProperty("recentlyFinished").EnumerateArray().ToList();
        Assert.Contains(wideFinished, i => i.GetProperty("id").GetString() == oldId);
        Assert.Contains(wideFinished, i => i.GetProperty("id").GetString() == verifiedId);
        var legacy30 = await DashboardAsync(windowDays: 30);
        Assert.Equal(30, legacy30.GetProperty("windowDays").GetInt32());
        Assert.Equal(30, legacy30.GetProperty("finishedMinutes").GetInt32());
        Assert.DoesNotContain(legacy30.GetProperty("recentlyFinished").EnumerateArray(),
            i => i.GetProperty("id").GetString() == oldId);
        // clamp 1..10080
        var clampedLow = await DashboardAsync(finishedMinutes: 0);
        Assert.Equal(1, clampedLow.GetProperty("finishedMinutes").GetInt32());
        var clampedHigh = await DashboardAsync(finishedMinutes: 999999);
        Assert.Equal(10080, clampedHigh.GetProperty("finishedMinutes").GetInt32());

        var attention = dash.GetProperty("attention");
        var attBlocked = attention.GetProperty("blocked").EnumerateArray().ToList();
        var blocked = attBlocked.Single(i => i.GetProperty("id").GetString() == blockedId);
        Assert.Equal("waiting on upstream", blocked.GetProperty("blockedReason").GetString());
        Assert.True(blocked.GetProperty("blocked").GetBoolean());
        var unmet = blocked.GetProperty("unmetDependencies").EnumerateArray().ToList();
        Assert.Equal(implId, Assert.Single(unmet).GetProperty("id").GetString());
        Assert.False(unmet[0].GetProperty("met").GetBoolean());

        var stalled = attention.GetProperty("stalledInProgress").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()).ToList();
        Assert.Contains(implId, stalled);
        var attVerification = attention.GetProperty("verificationQueue").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()).ToList();
        Assert.Contains(verId, attVerification);

        var counts = dash.GetProperty("counts");
        Assert.True(counts.GetProperty("inProgress").GetInt32() >= 1);
        Assert.True(counts.GetProperty("queued").GetInt32() >= 2);
        Assert.True(counts.GetProperty("verificationQueue").GetInt32() >= 1);
        Assert.True(counts.GetProperty("recentlyFinished").GetInt32() >= 1);
        Assert.True(counts.GetProperty("blocked").GetInt32() >= 1);
        Assert.True(counts.GetProperty("stalled").GetInt32() >= 1);
        Assert.True(counts.GetProperty("attention").GetInt32() >= 2);

        Assert.True(dash.TryGetProperty("activeSessions", out var active));
        Assert.Equal(JsonValueKind.Array, active.ValueKind);

        // windowDays contract: out-of-range is refused, not silently clamped.
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.GetAsync("/dashboard?windowDays=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.GetAsync("/dashboard?windowDays=366")).StatusCode);
    }

    [Fact]
    public async Task Dashboard_Includes_Spoke_Plans_FinishedAt_And_Active_Sessions()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repoName = "dash-spoke-" + suffix;
        var identity = await app.Get<IdentityService>()
            .CreateIdentityAsync("dash-spoke-" + suffix, "pw-dash-spoke", AuthRoles.Worker);
        var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        var register = await app.Get<WorkerService>().RegisterAsync(worker.Id,
            new AgentHQ.Client.RegisterRequest("dash-spoke-" + suffix, "machine", "1.0.0",
                [new AgentHQ.Client.Capability("plan-engine", repositories: [repoName])]));
        Assert.True(register.Ok);
        await app.Get<WorkerService>().HeartbeatAsync(worker.Id, "1.0.0");

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var repoPath = "/spoke/" + repoName;
        var repoId = PlanSlug.ForRootPath(repoPath);
        var queuedPlan = new WorkerPlanRow
        {
            WorkerId = worker.Id, Id = Guid.NewGuid().ToString(), Slug = "spoke-queued-" + suffix,
            Name = "Spoke queued", RepositoryId = repoId, FilePath = repoPath + "/docs/plans/spoke-queued.md",
            Status = "in_review", Priority = 650, CreatedAt = nowMs - 60_000, UpdatedAt = nowMs - 30_000,
            Checked = 1, Total = 3, Version = 2, SessionExternalId = "spoke-sess-" + suffix,
            ContentHash = "h1", Markdown = "# Spoke queued"
        };
        var finishedPlan = new WorkerPlanRow
        {
            WorkerId = worker.Id, Id = Guid.NewGuid().ToString(), Slug = "spoke-finished-" + suffix,
            Name = "Spoke finished", RepositoryId = repoId, FilePath = repoPath + "/docs/plans/spoke-finished.md",
            Status = "done", Priority = 0, CreatedAt = nowMs - 3 * 86_400_000, UpdatedAt = nowMs - 600_000,
            FinishedAt = nowMs - 600_000, Checked = 2, Total = 2, Version = 3,
            ContentHash = "h2", Markdown = "# Spoke finished"
        };
        var session = new WorkerSessionRow
        {
            WorkerId = worker.Id, Provider = "zcode", ExternalId = "spoke-sess-" + suffix,
            RepositoryId = repoId, Title = "Spoke work", TaskType = "dev",
            ExternalTimeCreated = nowMs - 3_600_000, ExternalTimeUpdated = nowMs - 120_000,
            IngestedAt = nowMs
        };
        var applied = await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            [new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = repoPath }],
            [queuedPlan, finishedPlan], Array.Empty<WorkerHistoryRow>(), [session],
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        Assert.False(applied.RepoConflict);

        var dash = await DashboardAsync();

        var queued = dash.GetProperty("queued").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == queuedPlan.Id);
        Assert.Equal("dash-spoke-" + suffix, queued.GetProperty("worker").GetString());
        Assert.True(queued.TryGetProperty("rank", out _));
        // Spoke projections do not replicate dependency edges.
        Assert.Empty(queued.GetProperty("dependencies").EnumerateArray());

        var finished = dash.GetProperty("recentlyFinished").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == finishedPlan.Id);
        Assert.Equal("dash-spoke-" + suffix, finished.GetProperty("worker").GetString());
        Assert.Equal(nowMs - 600_000, finished.GetProperty("finishedAt").GetDateTimeOffset().ToUnixTimeMilliseconds());

        var active = dash.GetProperty("activeSessions").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == "spoke-sess-" + suffix);
        Assert.Equal("dash-spoke-" + suffix, active.GetProperty("worker").GetString());
        Assert.Equal(queuedPlan.Id, active.GetProperty("planId").GetString());
        Assert.Equal(queuedPlan.Slug, active.GetProperty("planSlug").GetString());
        Assert.Equal("active", active.GetProperty("status").GetString());
    }

    [Fact]
    public async Task FinishedAt_Is_Set_On_Terminal_Transitions_And_Cleared_When_Leaving()
    {
        var repoId = await NewQuietRepoAsync();
        var store = app.Get<IPlanStore>();

        // entering verified sets finished_at
        var a = await SubmitAsync(repoId, "finish a");
        await MoveAsync(a, "start", "review", "implement", "implemented", "verify", "pass");
        var afterVerified = (await store.GetAsync(a))!;
        Assert.Equal("verified", afterVerified.Status);
        Assert.NotNull(afterVerified.FinishedAt);
        Assert.InRange(afterVerified.FinishedAt!.Value,
            DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());

        // leaving verified clears it (verified -> deferred is a legal move)
        var defer = await app.Client.PatchAsJsonAsync($"/plans/{a}/status",
            new { status = "deferred", by = "andy", note = "hold" });
        defer.EnsureSuccessStatusCode();
        var afterDefer = (await store.GetAsync(a))!;
        Assert.Equal("deferred", afterDefer.Status);
        Assert.Null(afterDefer.FinishedAt);

        // entering done sets it
        var b = await SubmitAsync(repoId, "finish b");
        await MoveAsync(b, "start", "review", "implement", "implemented", "verify", "pass", "done");
        var afterDone = (await store.GetAsync(b))!;
        Assert.Equal("done", afterDone.Status);
        Assert.NotNull(afterDone.FinishedAt);

        // leaving done via abandon clears it too
        await MoveAsync(b, "abandon");
        Assert.Null((await store.GetAsync(b))!.FinishedAt);
    }

    [Fact]
    public async Task Migration_Backfills_FinishedAt_For_Existing_Terminal_Rows_On_Sqlite()
    {
        // Build a database at the schema BEFORE 0009, seed terminal rows, then run the real
        // AgentHqDb.Migrate() so the new migration is what does the backfill.
        var dbPath = Path.Combine(app.RootDir, "fin-backfill-" + Guid.NewGuid().ToString("N") + ".sqlite");
        var logPath = dbPath + ".migration.log";
        try
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
            var asm = typeof(AgentHqDb).Assembly;
            var pre = asm.GetManifestResourceNames()
                .Where(n => n.Contains(".Migrations.", StringComparison.Ordinal)
                            && !n.Contains(".Migrations.Pg.", StringComparison.Ordinal)
                            && !n.EndsWith("0012_PlanFinishedAt.sql", StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal)
                .Select(n =>
                {
                    using var stream = asm.GetManifestResourceStream(n)!;
                    using var reader = new StreamReader(stream);
                    return new DbUp.Engine.SqlScript(n, reader.ReadToEnd());
                }).ToList();
            var preUpgrade = DeployChanges.To.SqliteDatabase(cs).WithScripts(pre)
                .LogTo(new DbUp.Engine.Output.ConsoleUpgradeLog()).Build();
            Assert.True(preUpgrade.PerformUpgrade().Successful);

            await using (var conn = new SqliteConnection(cs))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync(
                    "INSERT INTO repositories (id, root_path, provider, plans_dir, is_default, first_seen_at) VALUES ('r1', '/repo', 'zcode', 'docs/plans', 0, 1)");
                foreach (var (id, status, updated) in new[]
                         {
                             ("p-verified", "verified", 1000L),
                             ("p-done", "done", 2000L),
                             ("p-implementing", "implementing", 3000L),
                         })
                {
                    await conn.ExecuteAsync(
                        @"INSERT INTO plans (id, slug, name, repository_id, file_path, status, priority, is_blocked,
                              content_hash, checked, total, version, created_at, updated_at)
                          VALUES (@id, @id, @id, 'r1', @file, @status, 0, 0, 'h', 0, 0, 1, 500, @updated)",
                        new { id, file = "/repo/docs/plans/" + id + ".md", status, updated });
                }
            }

            new AgentHqDb(dbPath).Migrate(logPath);

            await using (var conn = new SqliteConnection(cs))
            {
                await conn.OpenAsync();
                var rows = (await conn.QueryAsync<(string Id, string Status, long? FinishedAt)>(
                    "SELECT id, status, finished_at FROM plans ORDER BY id")).ToList();
                Assert.Equal(1000L, rows.Single(r => r.Id == "p-verified").FinishedAt);
                Assert.Equal(2000L, rows.Single(r => r.Id == "p-done").FinishedAt);
                Assert.Null(rows.Single(r => r.Id == "p-implementing").FinishedAt);
            }
        }
        finally
        {
            try { File.Delete(dbPath); } catch (IOException) { }
            try { File.Delete(logPath); } catch (IOException) { }
        }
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

    private static List<string> Keys(JsonElement obj) =>
        obj.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();

    [Fact]
    public async Task McpGetDashboard_Returns_The_Same_Snapshot_Shape_As_Rest()
    {
        var repoId = await NewQuietRepoAsync();
        var id = await SubmitAsync(repoId, "dash mcp plan");
        await MoveAsync(id, "start", "review");
        // Link a session the registry does not know: the card carries the session state
        // (missing, not live), so the MCP shape includes the nested session object too.
        var link = await app.Client.PatchAsJsonAsync($"/plans/{id}", new { sessionId = "sess-dash-mcp" });
        link.EnsureSuccessStatusCode();

        var rest = await DashboardAsync();
        await using var client = await ConnectMcpAsync();
        var result = await client.CallToolAsync("get_dashboard",
            new Dictionary<string, object?> { ["windowDays"] = long.MinValue });
        using var doc = JsonDocument.Parse(McpText(result));
        var mcp = doc.RootElement;

        Assert.Equal(7, mcp.GetProperty("windowDays").GetInt32());
        Assert.Equal(30, mcp.GetProperty("finishedMinutes").GetInt32());
        Assert.Equal(Keys(rest), Keys(mcp));
        Assert.Equal(Keys(rest.GetProperty("counts")), Keys(mcp.GetProperty("counts")));
        Assert.Equal(Keys(rest.GetProperty("attention")), Keys(mcp.GetProperty("attention")));

        var restItem = rest.GetProperty("queued").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == id);
        var mcpItem = mcp.GetProperty("queued").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == id);
        // MCP includes null-valued properties where REST omits them; every REST field must be
        // present under the same camelCase name (the SDK applies camelCase by policy).
        foreach (var key in Keys(restItem))
            Assert.True(mcpItem.TryGetProperty(key, out _), $"MCP queued item missing '{key}'");
        Assert.True(mcpItem.GetProperty("sessionLive").GetBoolean() == false);
        Assert.Equal("missing", mcpItem.GetProperty("session").GetProperty("status").GetString());
        Assert.True(mcpItem.TryGetProperty("unmetDependencies", out var unmet));
        Assert.Equal(JsonValueKind.Array, unmet.ValueKind);
        Assert.True(mcpItem.TryGetProperty("rank", out _));

        // windowDays (legacy) and finishedMinutes are honoured; out-of-range legacy errors,
        // while finishedMinutes clamps 1..10080. Both may be omitted for defaults.
        var thirty = await client.CallToolAsync("get_dashboard",
            new Dictionary<string, object?> { ["windowDays"] = 30L });
        using var thirtyDoc = JsonDocument.Parse(McpText(thirty));
        Assert.Equal(30, thirtyDoc.RootElement.GetProperty("windowDays").GetInt32());
        Assert.Equal(30, thirtyDoc.RootElement.GetProperty("finishedMinutes").GetInt32());
        var minutes = await client.CallToolAsync("get_dashboard",
            new Dictionary<string, object?> { ["finishedMinutes"] = 90L });
        using var minutesDoc = JsonDocument.Parse(McpText(minutes));
        Assert.Equal(90, minutesDoc.RootElement.GetProperty("finishedMinutes").GetInt32());
        Assert.Equal(7, minutesDoc.RootElement.GetProperty("windowDays").GetInt32());
        var omitted = await client.CallToolAsync("get_dashboard",
            new Dictionary<string, object?>());
        using var omittedDoc = JsonDocument.Parse(McpText(omitted));
        Assert.Equal(30, omittedDoc.RootElement.GetProperty("finishedMinutes").GetInt32());
        var bad = await client.CallToolAsync("get_dashboard",
            new Dictionary<string, object?> { ["windowDays"] = 0L });
        using var badDoc = JsonDocument.Parse(McpText(bad));
        Assert.True(badDoc.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Build_Step_Liveness_And_Blocked_InProgress_On_Dashboard()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repoId = await NewQuietRepoAsync();
        var session = "bc-" + suffix;

        var liveId = await SubmitAsync(repoId, "dash build live " + suffix);
        await MoveAsync(liveId, "start", "review", "implement");
        (await app.Client.PatchAsJsonAsync($"/plans/{liveId}", new { sessionId = session }))
            .EnsureSuccessStatusCode();

        var blockedId = await SubmitAsync(repoId, "dash blocked ip " + suffix);
        await MoveAsync(blockedId, "start", "review", "implement");
        (await app.Client.PatchAsJsonAsync($"/plans/{blockedId}/status",
            new { blocked = true, note = "parked on a human", by = "andy" })).EnsureSuccessStatusCode();

        // A build.step for a Cursor-style session that the registry has never seen makes the
        // linked plan live and puts the session in activeSessions with source "build".
        var step = "liveness-" + suffix;
        var open = new Dictionary<string, object?>
        {
            ["step"] = step, ["phase"] = "start", ["session"] = session, ["host"] = "test"
        };
        (await app.Client.PostAsJsonAsync("/build/events", open)).EnsureSuccessStatusCode();
        var close = new Dictionary<string, object?>(open) { ["phase"] = "end", ["durationMs"] = 5 };
        (await app.Client.PostAsJsonAsync("/build/events", close)).EnsureSuccessStatusCode();

        var dash = await DashboardAsync();
        var inProgress = dash.GetProperty("inProgress").EnumerateArray().ToList();
        var live = inProgress.Single(i => i.GetProperty("id").GetString() == liveId);
        Assert.True(live.GetProperty("sessionLive").GetBoolean());
        Assert.False(live.GetProperty("stalled").GetBoolean());
        Assert.True(live.GetProperty("session").GetProperty("live").GetBoolean());
        Assert.Equal("active", live.GetProperty("session").GetProperty("status").GetString());

        // Blocked implementing row: out of inProgress and out of stalled, in attention.blocked.
        Assert.DoesNotContain(inProgress, i => i.GetProperty("id").GetString() == blockedId);
        var attention = dash.GetProperty("attention");
        var blockedRow = attention.GetProperty("blocked").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == blockedId);
        Assert.Equal("parked on a human", blockedRow.GetProperty("blockedReason").GetString());
        Assert.False(blockedRow.GetProperty("stalled").GetBoolean());
        Assert.DoesNotContain(attention.GetProperty("stalledInProgress").EnumerateArray(),
            i => i.GetProperty("id").GetString() == blockedId);

        var active = dash.GetProperty("activeSessions").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == session);
        Assert.Equal("build", active.GetProperty("source").GetString());
        Assert.Equal(liveId, active.GetProperty("planId").GetString());
    }

    [Fact]
    public async Task Dashboard_Uses_The_Same_Auth_Perimeter_As_Other_Reads()
    {
        var client = new HttpClient(app.Host.GetTestServer().CreateHandler(
            ctx => ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.0.77")))
        { BaseAddress = app.Client.BaseAddress };
        try
        {
            var dashboard = await client.GetAsync("/dashboard");
            var body = await dashboard.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Unauthorized, dashboard.StatusCode);
            Assert.DoesNotContain("inProgress", body);

            // Match the sibling read the middleware treats identically.
            var overview = await client.GetAsync("/overview");
            await overview.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Unauthorized, overview.StatusCode);
        }
        finally
        {
            client.Dispose();
        }
    }
}
