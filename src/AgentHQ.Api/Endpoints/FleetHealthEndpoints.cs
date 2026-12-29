using System.Text.Json;
using AgentHQ.Api.Auth;
using AgentHQ.Core.Auth;
using AgentHQ.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace AgentHQ.Api.Endpoints;

/// <summary>
/// Fleet-health REST: the half-hour host check posts its structured report here, and
/// operators/MCP read the latest picture through the same service. Ingest is agent/admin or
/// loopback (the rolling deploy collector shape); anonymous LAN and reader-role calls are
/// refused before validation.
/// </summary>
public static class FleetHealthEndpoints
{
    public static WebApplication MapFleetHealth(this WebApplication app)
    {
        app.MapPost("/fleet/health", async (HttpContext ctx, FleetHealthService fleetHealth) =>
        {
            if (!CanIngest(ctx))
                return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);

            var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("FleetHealth");
            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            }
            catch (JsonException ex)
            {
                log.LogWarning(
                    "FLEET_HEALTH: ingest rejected reason=invalid-json error={Error} — fix the reporter to send JSON",
                    ex.Message);
                return Results.Json(new { ok = false, error = "invalid JSON: " + ex.Message }, statusCode: 400);
            }

            using (doc)
            {
                try
                {
                    return Results.Json(await fleetHealth.IngestAsync(doc.RootElement));
                }
                catch (ArgumentException ex)
                {
                    log.LogWarning(
                        "FLEET_HEALTH: ingest rejected reason=invalid-report error={Error} — fix the reporter payload; contract is fleet-health-report/v1",
                        ex.Message);
                    return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400);
                }
            }
        });

        // Read parity for operators; MCP get_fleet_health wraps the same service call and the
        // reader role can reach it through the read catalog.
        app.MapGet("/fleet/health", async (FleetHealthService fleetHealth) =>
            Results.Json(await fleetHealth.GetHealthAsync()));
        return app;
    }

    /// <summary>Ingest is agent or admin. Loopback is the synthetic admin. Reader/worker/ci are refused.</summary>
    private static bool CanIngest(HttpContext ctx)
    {
        var p = ctx.GetPrincipal();
        if (p is null) return false;
        return p.FromLoopback || p.Role is AuthRoles.Admin or AuthRoles.Agent;
    }
}
