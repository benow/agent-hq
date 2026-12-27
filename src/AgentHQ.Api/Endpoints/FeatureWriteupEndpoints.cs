using System.Net;
using System.Text;
using AgentHQ.Api.Auth;
using AgentHQ.Core.Auth;
using AgentHQ.Infrastructure.Services;

namespace AgentHQ.Api.Endpoints;

/// <summary>REST + HTML for Andy's feature digest. MCP tools call the same service.</summary>
public static class FeatureWriteupEndpoints
{
    public static WebApplication MapFeatureWriteups(this WebApplication app)
    {
        app.MapGet("/summary", RenderSummaryAsync);
        app.MapGet("/summary/{id}", RenderItemAsync);
        app.MapGet("/api/feature-writeups", ListRangeAsync);
        app.MapGet("/api/feature-writeups/unseen", ListUnseenAsync);
        app.MapGet("/api/feature-writeups/plan/{planId}", ListForPlanAsync);
        app.MapGet("/api/feature-writeups/{id}", GetOneAsync);
        app.MapPost("/api/feature-writeups", RecordAsync);
        app.MapPatch("/api/feature-writeups/{id}/link", LinkAsync);
        app.MapPost("/api/feature-writeups/{id}/video", UploadVideoAsync);
        app.MapPost("/api/feature-writeups/{id}/publish", PublishAsync);
        app.MapPost("/api/feature-writeups/{id}/notify", NotifyAsync);
        app.MapGet("/feature-videos/{id}", PlayVideoAsync);
        return app;
    }

    private static async Task RenderSummaryAsync(HttpContext ctx, FeatureWriteupService svc)
    {
        if (!CanOpenPage(ctx)) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        var username = Username(ctx);
        var fromRaw = ctx.Request.Query["from"].ToString();
        var toRaw = ctx.Request.Query["to"].ToString();
        var (from, to) = await svc.ResolveRangeAsync(fromRaw, toRaw, username);
        if (string.IsNullOrWhiteSpace(fromRaw) || string.IsNullOrWhiteSpace(toRaw))
        {
            ctx.Response.Redirect($"/summary?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
            return;
        }
        var items = await svc.ListForPageAsync(from, to, username);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SummaryHtml(from, to, items, svc.GeneratedLink(from, to)));
    }

    private static async Task RenderItemAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanOpenPage(ctx)) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        try
        {
            var item = await svc.OpenItemAsync(id, Username(ctx));
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(ItemHtml(item));
        }
        catch (KeyNotFoundException)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        catch (ArgumentException)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        catch (InvalidOperationException ex)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync(ex.Message);
        }
    }

    private static async Task<IResult> ListRangeAsync(HttpContext ctx, FeatureWriteupService svc)
    {
        if (!CanReadDigest(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        var username = Username(ctx);
        var (from, to) = await svc.ResolveRangeAsync(ctx.Request.Query["from"], ctx.Request.Query["to"], username);
        var items = await svc.ListForPageAsync(from, to, username);
        return Results.Json(new { from = from.ToString("yyyy-MM-dd"), to = to.ToString("yyyy-MM-dd"), link = svc.GeneratedLink(from, to), items });
    }

    private static async Task<IResult> ListUnseenAsync(HttpContext ctx, FeatureWriteupService svc)
    {
        if (!CanReadDigest(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        var username = ctx.Request.Query["username"].ToString();
        if (string.IsNullOrWhiteSpace(username)) username = Username(ctx);
        var items = await svc.ListUnseenAsync(username);
        var (from, to) = await svc.ResolveRangeAsync(null, null, username);
        return Results.Json(new { username, link = svc.GeneratedLink(from, to), items, unseenCount = items.Count });
    }

    private static async Task<IResult> GetOneAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanReadDigest(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        var row = await svc.GetAsync(id);
        if (row is null) return Results.Json(new { ok = false, error = "not found" }, statusCode: 404);
        return Results.Json(row);
    }

    private static async Task<IResult> RecordAsync(HttpContext ctx, FeatureWriteupService svc)
    {
        if (!CanPublish(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        var body = await ctx.Request.ReadFromJsonAsync<RecordRequest>();
        try
        {
            var row = await svc.RecordAsync(body?.Title ?? "", body?.Body ?? "", Username(ctx),
                body?.PlanId, body?.HowToView);
            return Results.Json(new
            {
                ok = true, id = row.Id, recordedAt = row.RecordedAt,
                planId = row.PlanId, howToView = row.HowToView
            });
        }
        catch (ArgumentException ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
        }
    }

    private static async Task<IResult> LinkAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanPublish(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        LinkRequest? body;
        try
        {
            body = await ctx.Request.ReadFromJsonAsync<LinkRequest>();
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.Json(new { ok = false, error = "invalid JSON body" }, statusCode: 400);
        }
        try
        {
            // Absent planId (null) or "" leaves any existing link untouched; non-empty must exist.
            // Absent/null howToView leaves the line untouched; "" clears it.
            var row = await svc.LinkAsync(id, body?.PlanId, body?.HowToView, Username(ctx));
            return Results.Json(new
            {
                ok = true,
                id = row.Id,
                title = row.Title,
                body = row.Body,
                recordedAt = row.RecordedAt,
                publishedAt = row.PublishedAt,
                notifiedAt = row.NotifiedAt,
                createdBy = row.CreatedBy,
                planId = row.PlanId,
                howToView = row.HowToView
            });
        }
        catch (KeyNotFoundException)
        {
            return Results.Json(new { ok = false, error = "not found" }, statusCode: 404);
        }
        catch (ArgumentException ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
        }
    }

    private static async Task<IResult> ListForPlanAsync(HttpContext ctx, FeatureWriteupService svc, string planId)
    {
        if (!CanReadDigest(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        var items = await svc.ListByPlanAsync(planId);
        return Results.Json(new { planId, items });
    }

    private static async Task<IResult> UploadVideoAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanPublish(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        try
        {
            var row = await svc.AttachVideoAsync(id, ctx.Request.Body, ctx.Request.ContentType, ctx.RequestAborted);
            return Results.Json(new { ok = true, id = row.Id, videoKey = row.VideoKey, videoBytes = row.VideoBytes });
        }
        catch (KeyNotFoundException)
        {
            return Results.Json(new { ok = false, error = "not found" }, statusCode: 404);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, statusCode: 413);
        }
        catch (ArgumentException ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400);
        }
    }

    private static async Task<IResult> PublishAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanPublish(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        try
        {
            var (row, link) = await svc.PublishAsync(id);
            return Results.Json(new
            {
                ok = true,
                id = row.Id,
                publishedAt = row.PublishedAt,
                notifiedAt = row.NotifiedAt,
                link
            });
        }
        catch (KeyNotFoundException)
        {
            return Results.Json(new { ok = false, error = "not found" }, statusCode: 404);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
        }
    }

    private static async Task<IResult> NotifyAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanPublish(ctx)) return Results.Json(new { ok = false, error = "forbidden" }, statusCode: 403);
        try
        {
            var (row, link) = await svc.NotifyAsync(id);
            return Results.Json(new { ok = true, id = row.Id, notifiedAt = row.NotifiedAt, link });
        }
        catch (KeyNotFoundException)
        {
            return Results.Json(new { ok = false, error = "not found" }, statusCode: 404);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
        }
    }

    private static async Task PlayVideoAsync(HttpContext ctx, FeatureWriteupService svc, string id)
    {
        if (!CanOpenPage(ctx) && !CanReadDigest(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        string path;
        try
        {
            path = svc.Videos.FindExisting(id) ?? "";
        }
        catch (ArgumentException)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var row = await svc.GetAsync(id);
        var contentType = row?.VideoContentType ?? "video/mp4";
        ctx.Response.ContentType = contentType;
        ctx.Response.Headers.AcceptRanges = "bytes";
        await Results.File(path, contentType, enableRangeProcessing: true).ExecuteAsync(ctx);
    }

    private static bool CanOpenPage(HttpContext ctx)
    {
        var p = ctx.GetPrincipal();
        if (p is null) return false;
        if (p.FromLoopback) return true;
        return p.Role is AuthRoles.Admin or AuthRoles.Agent;
    }

    private static bool CanReadDigest(HttpContext ctx) => CanOpenPage(ctx);

    private static bool CanPublish(HttpContext ctx)
    {
        var p = ctx.GetPrincipal();
        if (p is null) return false;
        if (p.FromLoopback) return true;
        return p.Role is AuthRoles.Admin or AuthRoles.Agent;
    }

    private static string Username(HttpContext ctx)
    {
        var p = ctx.GetPrincipal();
        if (p is null || string.IsNullOrWhiteSpace(p.Username) || p.FromLoopback) return "andy";
        return p.Username;
    }

    private static string SummaryHtml(DateOnly from, DateOnly to, IReadOnlyList<FeatureWriteupView> items, string link)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>What's new</title><link rel=\"stylesheet\" href=\"/summary.css\"></head>");
        sb.Append("<body data-feature-summary=\"1\"><header><h1>What's new</h1>");
        sb.Append("<p class=\"range\">").Append(WebUtility.HtmlEncode($"{from:yyyy-MM-dd} to {to:yyyy-MM-dd}")).Append("</p>");
        sb.Append("<p class=\"link\">").Append(WebUtility.HtmlEncode(link)).Append("</p></header><main>");
        if (items.Count == 0)
            sb.Append("<p class=\"empty\">No published features in this range.</p>");
        foreach (var item in items)
        {
            sb.Append("<article class=\"item").Append(item.Unseen ? " unseen" : "").Append("\">");
            if (item.Unseen) sb.Append("<span class=\"new\">New</span>");
            sb.Append("<h2><a href=\"/summary/").Append(WebUtility.HtmlEncode(item.Id)).Append("\">")
                .Append(WebUtility.HtmlEncode(item.Title)).Append("</a></h2>");
            sb.Append("<p class=\"date\">").Append(WebUtility.HtmlEncode(item.PublishedDate ?? "")).Append("</p>");
            sb.Append("<p class=\"body\">").Append(WebUtility.HtmlEncode(item.Body)).Append("</p>");
            if (!string.IsNullOrEmpty(item.HowToView))
                sb.Append("<p class=\"howto\">How to view: ").Append(WebUtility.HtmlEncode(item.HowToView)).Append("</p>");
            if (!string.IsNullOrEmpty(item.VideoUrl))
            {
                sb.Append("<video playsinline controls preload=\"metadata\" src=\"")
                    .Append(WebUtility.HtmlEncode(item.VideoUrl)).Append("\"></video>");
            }
            sb.Append("</article>");
        }
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    private static string ItemHtml(FeatureWriteupView item)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(WebUtility.HtmlEncode(item.Title)).Append("</title>");
        sb.Append("<link rel=\"stylesheet\" href=\"/summary.css\"></head>");
        sb.Append("<body data-feature-summary-item=\"1\"><p><a class=\"back\" href=\"/summary\">Back</a></p>");
        sb.Append("<article class=\"item\"><h1>").Append(WebUtility.HtmlEncode(item.Title)).Append("</h1>");
        sb.Append("<p class=\"date\">").Append(WebUtility.HtmlEncode(item.PublishedDate ?? "")).Append("</p>");
        sb.Append("<p class=\"body\">").Append(WebUtility.HtmlEncode(item.Body)).Append("</p>");
        if (!string.IsNullOrEmpty(item.HowToView))
            sb.Append("<p class=\"howto\">How to view: ").Append(WebUtility.HtmlEncode(item.HowToView)).Append("</p>");
        if (!string.IsNullOrEmpty(item.VideoUrl))
        {
            sb.Append("<video playsinline controls preload=\"metadata\" src=\"")
                .Append(WebUtility.HtmlEncode(item.VideoUrl)).Append("\"></video>");
        }
        sb.Append("</article></body></html>");
        return sb.ToString();
    }

    private sealed record RecordRequest(string? Title, string? Body, string? PlanId, string? HowToView);
    private sealed record LinkRequest(string? PlanId, string? HowToView);
}
