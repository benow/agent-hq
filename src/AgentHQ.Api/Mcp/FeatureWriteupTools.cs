using System.ComponentModel;
using System.Text.Json;
using AgentHQ.Api.Auth;
using AgentHQ.Infrastructure.Services;
using ModelContextProtocol.Server;

namespace AgentHQ.Api.Mcp;

/// <summary>MCP façade for feature write-ups. Listing unseen does not mark items seen.</summary>
[McpServerToolType]
public static class FeatureWriteupTools
{
    [McpServerTool, Description("Record a feature write-up (title + short user-perspective body, max 800 characters). Recording does not publish it onto the summary page. Pass \"\" for unused createdBy to use the signed-in account. Optional planId links the write-up to the plan it is completion evidence for (unknown planId is refused); optional howToView is the operator's how-to-view line (≤400 chars). Omitted/null planId or howToView means not supplied.")]
    public static async Task<object> FeatureWriteupRecord(string title, string body, string createdBy,
        FeatureWriteupService svc, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor,
        JsonElement? planId = null, JsonElement? howToView = null)
    {
        if (!TryParseOptionalString(planId, out var planIdText))
            return new { ok = false, error = "planId must be a string" };
        if (!TryParseOptionalString(howToView, out var howToViewText))
            return new { ok = false, error = "howToView must be a string" };
        try
        {
            var by = string.IsNullOrWhiteSpace(createdBy) ? Username(accessor) : createdBy.Trim();
            var row = await svc.RecordAsync(title, body, by, planIdText, howToViewText);
            return new
            {
                ok = true, id = row.Id, recordedAt = row.RecordedAt,
                planId = row.PlanId, howToView = row.HowToView
            };
        }
        catch (ArgumentException ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    [McpServerTool, Description("Admin: link an existing feature write-up to its completion-evidence plan and/or set its how-to-view line (≤400 chars). Pass \"\" for planId to leave any existing link untouched (never clears it); a non-empty planId must match a known plan. Pass \"\" for howToView to clear the line. Idempotent; logs the change and returns the updated row.")]
    public static async Task<object> FeatureWriteupLink(string id, string planId, string howToView,
        FeatureWriteupService svc, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        try
        {
            var row = await svc.LinkAsync(id, string.IsNullOrWhiteSpace(planId) ? null : planId,
                howToView ?? "", Username(accessor));
            return new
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
            };
        }
        catch (KeyNotFoundException)
        {
            return new { ok = false, error = "not found" };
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
            items = items.Select(i => new
            {
                i.Id, i.Title, i.Body, i.PublishedDate, i.VideoUrl, i.Unseen,
                i.PlanId, i.HowToView
            })
        };
    }

    private static bool TryParseOptionalString(JsonElement? raw, out string? value)
    {
        value = null;
        if (raw is null) return true;
        switch (raw.Value.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                var text = raw.Value.GetString() ?? "";
                value = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                return true;
            default:
                return false;
        }
    }

    private static string Username(Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        if (principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name))
            return name;
        return "andy";
    }
}
