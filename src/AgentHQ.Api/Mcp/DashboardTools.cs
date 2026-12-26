using System.ComponentModel;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using ModelContextProtocol.Server;

namespace AgentHQ.Api.Mcp;

/// <summary>
/// The activity dashboard's MCP façade (activity-dashboard plan, step 4): a thin wrapper over
/// <see cref="DashboardService.BuildAsync"/> — the same assembler GET /dashboard calls — so the
/// operator's board and an orchestrator agent read one snapshot shape. Discovered by
/// WithToolsFromAssembly(); no composition-root change. The tool method is the ONLY public
/// method here that takes tool arguments; every argument is required by contract (this tool
/// has exactly one: windowDays, with long.MinValue as the "not supplied" sentinel).
/// </summary>
[McpServerToolType]
public static class DashboardTools
{
    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext("Subsystem", "dashboard");

    [McpServerTool, Description(
        "The activity dashboard snapshot — the same one GET /dashboard serves, across the hub AND its spokes. " +
        "Buckets: inProgress (implementing/verifying/fixing, EXCLUDING blocked rows — parked lanes are in attention.blocked; with linked session state and stalled flag), " +
        "queued (ready: in_review, not blocked, every dependency verified/done; ordered priority DESC then created_at ASC, with rank 1 = next up, direct dependencies and unmetDependencies), " +
        "verificationQueue (implemented), recentlyFinished (verified/done with finishedAt inside the window), " +
        "attention (blocked with reasons/blockers; stalled in-progress with no live session; the verification queue repeated), " +
        "plus counts (true bucket totals before list bounds), activeSessions (live sessions joined to their plan, source registry|build — a session with a build.step in the last 15 min is live even without a registry row), and windowDays. " +
        "windowDays = recently-finished window in days (pass -9223372036854775808 for the default 7; valid 1..365, out of range returns an error object). " +
        "Read this to see what is in flight, what is next, and what needs attention in one call; use get_events(sinceSeq) to stay current.")]
    public static async Task<object> GetDashboard(long windowDays, FleetService fleet, IPlanStore plans,
        ISessionStore sessions, IWorkerStore workers, IBuildStore buildStore)
    {
        var days = windowDays == long.MinValue ? PlanBoard.DefaultWindowDays : windowDays;
        if (days < PlanBoard.MinWindowDays || days > PlanBoard.MaxWindowDays)
        {
            Log.Warning(
                "dashboard: get_dashboard rejected windowDays={WindowDays}; allowed {Min}..{Max} — retry in range or pass {Sentinel} for the default {Default}",
                windowDays, PlanBoard.MinWindowDays, PlanBoard.MaxWindowDays, long.MinValue,
                PlanBoard.DefaultWindowDays);
            return new
            {
                error = $"windowDays must be between {PlanBoard.MinWindowDays} and {PlanBoard.MaxWindowDays}",
                windowDays = days
            };
        }

        var snapshot = await DashboardService.BuildAsync(fleet, plans, sessions, workers,
            (int)days, DateTimeOffset.UtcNow, Log, buildStore);
        Log.Debug(
            "dashboard: get_dashboard windowDays={WindowDays} inProgress={InProgress} queued={Queued} verification={Verification} finished={Finished} attention={Attention}",
            snapshot.WindowDays, snapshot.Counts.InProgress, snapshot.Counts.Queued,
            snapshot.Counts.VerificationQueue, snapshot.Counts.RecentlyFinished,
            snapshot.Counts.Attention);
        return snapshot;
    }
}
