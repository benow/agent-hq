using System.Text.Json;
using AgentHQ.Api.Auth;
using AgentHQ.Core.Auth;
using AgentHQ.Infrastructure.Services;

namespace AgentHQ.Api.Endpoints;

/// <summary>Build-system REST: ingest from the collector/emitter, reads for UI and operators.</summary>
public static class BuildEndpoints
{
    public static WebApplication MapBuild(this WebApplication app)
    {
        app.MapPost("/build/snapshot", async (HttpContext ctx, BuildService build) =>
        {
            if (!CanIngest(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            try
            {
                return Results.Json(await build.IngestSnapshotAsync(doc.RootElement));
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400);
            }
        });
        app.MapPost("/build/events", async (HttpContext ctx, BuildService build) =>
        {
            if (!CanIngest(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            try
            {
                return Results.Json(await build.IngestEventAsync(doc.RootElement));
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400);
            }
        });
        app.MapGet("/build/status", async (BuildService build) => Results.Json(await build.StatusAsync()));
        app.MapGet("/build/problems", async (BuildService build) => Results.Json(await build.ListProblemsAsync()));
        return app;
    }

    /// <summary>Ingest is agent or admin. Loopback is the synthetic admin. Worker and ci are refused.</summary>
    private static bool CanIngest(HttpContext ctx)
    {
        var p = ctx.GetPrincipal();
        if (p is null) return false;
        return p.FromLoopback || p.Role is AuthRoles.Admin or AuthRoles.Agent;
    }
}
