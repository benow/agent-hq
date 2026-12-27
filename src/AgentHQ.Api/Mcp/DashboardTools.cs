using System.ComponentModel;
using System.Text.Json;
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
        "verificationQueue (implemented), recentlyFinished (verified/done with finishedAt inside the rolling finishedMinutes window, default 30 minutes), " +
        "attention (blocked with reasons/blockers; stalled in-progress with no live session; the verification queue repeated), " +
        "plus counts (true bucket totals before list bounds), activeSessions (live sessions joined to their plan, source registry|build — a session with a build.step in the last 15 min is live even without a registry row), finishedMinutes, windowDays and finishedInWindow. " +
        "finishedMinutes = rolling recently-finished window in minutes (default 30; omitted/null or -9223372036854775808 means default; clamped 1..10080). " +
        "windowDays = deprecated legacy window in days (default 7; valid 1..365), whose finished-in-N-days count is exposed as finishedInWindow; recentlyFinished/counts.recentlyFinished are always the finishedMinutes window. " +
        "Read this to see what is in flight, what is next, and what needs attention in one call; use get_events(sinceSeq) to stay current.")]
    public static async Task<object> GetDashboard(FleetService fleet, IPlanStore plans,
        ISessionStore sessions, IWorkerStore workers, IBuildStore buildStore,
        JsonElement? windowDays = null, JsonElement? finishedMinutes = null)
    {
        if (!TryParseLongArg(windowDays, out var windowDaysRaw))
            return new { error = "windowDays must be an integer (or omitted/\"\" for the default 7)" };
        if (!TryParseLongArg(finishedMinutes, out var finishedMinutesRaw))
            return new { error = "finishedMinutes must be an integer (or omitted/\"\" for the default 30)" };
        var days = windowDaysRaw is null or long.MinValue ? PlanBoard.DefaultWindowDays : windowDaysRaw.Value;
        if (days < PlanBoard.MinWindowDays || days > PlanBoard.MaxWindowDays)
        {
            Log.Warning(
                "dashboard: get_dashboard rejected windowDays={WindowDays}; allowed {Min}..{Max} — retry in range or pass {Sentinel} for the default {Default}",
                windowDaysRaw, PlanBoard.MinWindowDays, PlanBoard.MaxWindowDays, long.MinValue,
                PlanBoard.DefaultWindowDays);
            return new
            {
                error = $"windowDays must be between {PlanBoard.MinWindowDays} and {PlanBoard.MaxWindowDays}",
                windowDays = days
            };
        }
        var minutes = finishedMinutesRaw is null or long.MinValue
            ? PlanBoard.DefaultFinishedMinutes
            : (int)Math.Clamp(finishedMinutesRaw.Value,
                PlanBoard.MinFinishedMinutes, PlanBoard.MaxFinishedMinutes);

        var snapshot = await DashboardService.BuildAsync(fleet, plans, sessions, workers,
            minutes, (int)days, DateTimeOffset.UtcNow, Log, buildStore);
        Log.Debug(
            "dashboard: get_dashboard finishedMinutes={FinishedMinutes} windowDays={WindowDays} inProgress={InProgress} queued={Queued} verification={Verification} finished={Finished} finishedInWindow={FinishedInWindow} attention={Attention}",
            snapshot.FinishedMinutes, snapshot.WindowDays, snapshot.Counts.InProgress,
            snapshot.Counts.Queued, snapshot.Counts.VerificationQueue, snapshot.Counts.RecentlyFinished,
            snapshot.FinishedInWindow, snapshot.Counts.Attention);
        return snapshot;
    }

    private static bool TryParseLongArg(JsonElement? raw, out long? value)
    {
        value = null;
        if (raw is null) return true;
        switch (raw.Value.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.Number:
                if (raw.Value.TryGetInt64(out var number)) { value = number; return true; }
                return false;
            case JsonValueKind.String:
                var text = (raw.Value.GetString() ?? "").Trim();
                if (text.Length == 0) return true;
                if (long.TryParse(text, out var parsed)) { value = parsed; return true; }
                return false;
            default:
                return false;
        }
    }
}
