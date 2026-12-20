using System.ComponentModel;
using AgentHQ.Api.Auth;
using AgentHQ.Infrastructure.Services;
using ModelContextProtocol.Server;

namespace AgentHQ.Api.Mcp;

/// <summary>MCP façade for feature write-ups. Listing unseen does not mark items seen.</summary>
[McpServerToolType]
public static class FeatureWriteupTools
{
    [McpServerTool, Description("Record a feature write-up (title + short user-perspective body, max 800 characters). Recording does not publish it onto the summary page. Pass \"\" for unused createdBy to use the signed-in account.")]
    public static async Task<object> FeatureWriteupRecord(string title, string body, string createdBy,
        FeatureWriteupService svc, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        try
        {
            var by = string.IsNullOrWhiteSpace(createdBy) ? Username(accessor) : createdBy.Trim();
            var row = await svc.RecordAsync(title, body, by);
            return new { ok = true, id = row.Id, recordedAt = row.RecordedAt };
        }
        catch (ArgumentException ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    [McpServerTool, Description("Publish a recorded write-up onto Andy's summary page. Requires a stored video. Also notifies: stamps notified_at and returns the generated date-range link. Mail is optional and is not sent here.")]
    public static async Task<object> FeatureWriteupPublish(string id, FeatureWriteupService svc)
    {
        try
        {
            var (row, link) = await svc.PublishAsync(id);
            return new { ok = true, id = row.Id, publishedAt = row.PublishedAt, notifiedAt = row.NotifiedAt, link };
        }
        catch (KeyNotFoundException)
        {
            return new { ok = false, error = "not found" };
        }
        catch (InvalidOperationException ex)
        {
            return new { ok = false, error = ex.Message };
        }
        catch (ArgumentException ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    [McpServerTool, Description("List unseen published write-ups for an HQ username. Pass \"\" to use the signed-in account (or andy on loopback). Listing does not mark items seen. Returns titles and the generated summary link.")]
    public static async Task<object> FeatureWriteupListUnseen(string username, FeatureWriteupService svc,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var user = string.IsNullOrWhiteSpace(username) ? Username(accessor) : username.Trim();
        var items = await svc.ListUnseenAsync(user);
        var (from, to) = await svc.ResolveRangeAsync(null, null, user);
        return new
        {
            username = user,
            link = svc.GeneratedLink(from, to),
            unseenCount = items.Count,
            items = items.Select(i => new { i.Id, i.Title, i.Body, i.PublishedDate, i.VideoUrl, i.Unseen })
        };
    }

    private static string Username(Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        if (principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name))
            return name;
        return "andy";
    }
}
