using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Api.Endpoints;

/// <summary>
/// GET /dashboard — the fleet-wide activity snapshot (activity-dashboard plan). The endpoint
/// is a thin wrapper over <see cref="DashboardService.BuildAsync"/>; auth is the same global
/// perimeter as every other route (no endpoint-level check). recentlyFinished is the rolling
/// finishedMinutes window (default 30, clamped 1..10080). The legacy windowDays (default 7,
/// 1..365) is still accepted for the old finished-in-N-days count (finishedInWindow) and is
/// refused 400 out of range.
/// </summary>
public static class DashboardEndpoints
{
    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext("Subsystem", "dashboard");

    public static WebApplication MapDashboard(this WebApplication app)
    {
        app.MapGet("/dashboard", async (int? finishedMinutes, int? windowDays, FleetService fleet,
            IPlanStore plans, ISessionStore sessions, IWorkerStore workers, IBuildStore buildStore) =>
        {
            var requestedMinutes = finishedMinutes ?? PlanBoard.DefaultFinishedMinutes;
            var minutes = PlanBoard.ClampFinishedMinutes(requestedMinutes);
            if (requestedMinutes != minutes)
                Log.Warning(
                    "dashboard: clamped finishedMinutes={Requested} to {Clamped}; allowed {Min}..{Max}",
                    requestedMinutes, minutes, PlanBoard.MinFinishedMinutes, PlanBoard.MaxFinishedMinutes);
            var days = windowDays ?? PlanBoard.DefaultWindowDays;
            if (!PlanBoard.IsValidWindowDays(days))
            {
                Log.Warning(
                    "dashboard: rejected windowDays={WindowDays}; allowed {Min}..{Max} — retry with a value in range or omit it for the default {Default}",
                    days, PlanBoard.MinWindowDays, PlanBoard.MaxWindowDays, PlanBoard.DefaultWindowDays);
                return Results.BadRequest(new
                {
                    ok = false,
                    error = $"windowDays must be between {PlanBoard.MinWindowDays} and {PlanBoard.MaxWindowDays}"
                });
            }

            var snapshot = await DashboardService.BuildAsync(fleet, plans, sessions, workers,
                minutes, days, DateTimeOffset.UtcNow, Log, buildStore);
            return Results.Json(snapshot);
        });
        return app;
    }
}
