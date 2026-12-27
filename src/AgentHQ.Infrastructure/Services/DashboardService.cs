using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Builds the activity-dashboard snapshot from the fleet's real read paths: FleetService's lens
/// for plans (hub rows + spoke projections), hub dependencies, and the sessions registry
/// (hub mirror + online spokes' session projections). Both GET /dashboard and the MCP
/// get_dashboard tool call this one assembler, so they cannot disagree; the bucketing itself
/// is pure and lives in <see cref="PlanBoard"/> (Core). Not registered in DI — it is a static
/// function over already-registered services, which keeps the composition root untouched.
/// </summary>
public static class DashboardService
{
    public static async Task<DashboardSnapshot> BuildAsync(
        FleetService fleet, IPlanStore plans, ISessionStore sessions, IWorkerStore workers,
        int finishedMinutes, int windowDays, DateTimeOffset now,
        Serilog.ILogger? logger = null, IBuildStore? buildStore = null)
    {
        var log = logger ?? Serilog.Log.ForContext("Subsystem", "dashboard");

        // Plans through the lens — never hub tables only (lesson 2026-12-17).
        var views = await fleet.ListPlansAsync();
        var boardPlans = views.Select(ToBoardPlan).ToList();

        // Dependencies are hub-local only: spoke projections do not replicate edges (documented
        // in FleetService). Read them per hub plan; the plan set is small and the reads are
        // sequential on the store's connection (Npgsql rejects parallel work on one connection).
        var edges = new List<BoardDependency>();
        foreach (var view in views.Where(v => v.Worker is null))
        {
            foreach (var dependency in await plans.DependenciesAsync(view.Id))
                edges.Add(new BoardDependency(view.Id, dependency.Id));
        }

        // Sessions: the hub mirror (excluding archive/deleted), plus the session projections
        // of online spokes — the same rule /overview's recentSessions pulse uses. An offline
        // spoke's sessions are stale by definition and cannot make a plan "live".
        var boardSessions = new List<BoardSession>();
        foreach (var row in await sessions.ListAsync())
        {
            if (row.DeletedBool || row.ArchivedBool) continue;
            boardSessions.Add(new BoardSession(row.ExternalId, row.Title, row.Updated, Worker: null));
        }
        var workerRows = await workers.ListAsync();
        var workerNames = workerRows.ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);
        foreach (var worker in workerRows)
        {
            if (!WorkerService.IsOnline(worker)) continue;
            foreach (var row in await workers.ListSessionsAsync(worker.Id))
            {
                if (row.Deleted != 0 || row.Archived != 0) continue;
                boardSessions.Add(new BoardSession(row.ExternalId, row.Title,
                    DateTimeOffset.FromUnixTimeMilliseconds(row.ExternalTimeUpdated),
                    workerNames.GetValueOrDefault(worker.Id, "")));
            }
        }

        // Build-active sessions: a build.step for a session inside the 15-minute build window
        // makes it live even when the tool-session registry has never seen it (Cursor/DSH/
        // external agents). Projected as Source="build"; PlanBoard merges by external id and
        // decides source/priority. Read once, bounded by the window.
        if (buildStore is not null)
        {
            var since = now.AddMinutes(-PlanBoard.BuildLiveMinutes).ToUnixTimeMilliseconds();
            foreach (var row in await buildStore.ListSessionActivitySinceAsync(since))
            {
                boardSessions.Add(new BoardSession(row.Session, "build activity",
                    DateTimeOffset.FromUnixTimeMilliseconds(row.LastTs), Worker: null, Source: "build"));
            }
        }

        var snapshot = PlanBoard.Build(boardPlans, edges, boardSessions, finishedMinutes, now, windowDays);
        log.Debug(
            "dashboard: snapshot finishedMinutes={FinishedMinutes} windowDays={WindowDays} plans={Plans} inProgress={InProgress} queued={Queued} verification={Verification} finished={Finished} finishedInWindow={FinishedInWindow} blocked={Blocked} stalled={Stalled}",
            snapshot.FinishedMinutes, snapshot.WindowDays, boardPlans.Count, snapshot.Counts.InProgress,
            snapshot.Counts.Queued, snapshot.Counts.VerificationQueue, snapshot.Counts.RecentlyFinished,
            snapshot.FinishedInWindow, snapshot.Counts.Blocked, snapshot.Counts.Stalled);
        return snapshot;
    }

    private static BoardPlan ToBoardPlan(PlanView p) => new(
        p.Id, p.Slug, p.Name, p.RepositoryId, p.Status, p.Priority,
        p.IsBlocked, p.BlockedReason, p.SessionExternalId, p.ImplementedBySessionId,
        p.Checked, p.Total, p.Version, p.CreatedAt, p.Updated, p.FinishedAt, p.Worker,
        p.Description ?? "",
        p.ClaimedBy, p.ClaimedAt, p.ClaimWorktree, p.ClaimBranch, p.WriteScope,
        p.Clashes?.Select(c => new BoardClash(c.PlanId, c.Slug, c.Paths)).ToList(),
        Title: string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
        Summary: p.Summary ?? "", UserImpact: p.UserImpact ?? "", Origin: p.Origin ?? "",
        WaitingOn: p.WaitingOn, LandedSha: p.LandedSha, DeployedSha: p.DeployedSha,
        DeployRunId: p.DeployRunId, VerifiedBy: p.VerifiedBy, VerifiedAt: p.VerifiedAt,
        DoneAt: p.DoneAt,
        Unblocks: ToLinks(p.Unblocks), Supersedes: ToLinks(p.Supersedes), SupersededBy: ToLinks(p.SupersededBy));

    private static IReadOnlyList<BoardDependencyState>? ToLinks(IReadOnlyList<PlanDependencyView>? links) =>
        links?.Select(l => new BoardDependencyState(l.Id, l.Slug, l.Status,
            l.Status is "verified" or "done")).ToList();
}
