using System.ComponentModel;
using AgentHQ.Infrastructure.Services;
using ModelContextProtocol.Server;

namespace AgentHQ.Api.Mcp;

/// <summary>MCP façade for the latest half-hour fleet-health report (same service as REST
/// <c>GET /fleet/health</c>; the half-hour check posts to <c>POST /fleet/health</c>).</summary>
[McpServerToolType]
public static class FleetHealthTools
{
    [McpServerTool, Description("Fleet health from the latest half-hour host-check report (no arguments): self-hosted runner online/offline, deploy-queue age and stuck runs, scheduler-ticket vs UAT-lease mismatches, and the report's freshness. state is healthy (all reported checks ok), degraded (a check/problem failed), stale (report older than staleAfterSeconds), or unknown (no report, or an unreadable/unreported check — see unknownChecks). Returns source, reportedAt, receivedAt, ageSeconds, the per-check statuses and problemCount. No report is never presented as healthy; do not treat state=unknown or stale as a pass.")]
    public static Task<object> GetFleetHealth(FleetHealthService fleetHealth) =>
        fleetHealth.GetHealthAsync();
}
