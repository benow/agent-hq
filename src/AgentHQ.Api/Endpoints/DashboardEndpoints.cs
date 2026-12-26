using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Api.Endpoints;

/// <summary>
/// GET /dashboard — the fleet-wide activity snapshot (activity-dashboard plan). The endpoint
/// is a thin wrapper over <see cref="DashboardService.BuildAsync"/>; auth is the same global
/// perimeter as every other route (no endpoint-level check). Window default 7 days; values
/// outside 1..365 are refused with 400 rather than silently clamped, so a caller asking for a
/// window and getting a different one can never happen.
/// </summary>
public static class DashboardEndpoints
{
    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext("Subsystem", "dashboard");

    public static WebApplication MapDashboard(this WebApplication app)
    {
        app.MapGet("/dashboard", async (int? windowDays, FleetService fleet, IPlanStore plans,
            ISessionStore sessions, IWorkerStore workers, IBuildStore buildStore) =>
        {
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
                days, DateTimeOffset.UtcNow, Log, buildStore);
            return Results.Json(snapshot);
        });
        return app;
    }
}
