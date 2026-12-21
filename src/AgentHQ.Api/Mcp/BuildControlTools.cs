using System.ComponentModel;
using AgentHQ.Infrastructure.Events;
using ModelContextProtocol.Server;

namespace AgentHQ.Api.Mcp;

/// <summary>
/// HQ is the command and observation surface for pause/resume/cancel.
/// These tools record an audited receipt and never grant a lease or slot.
/// Live apply waits for the legion coordinator; a routed receipt is not completion.
/// </summary>
[McpServerToolType]
public static class BuildControlTools
{
    [McpServerTool, Description("Request pause of a job, plan, or the managed proof/land fleet. HQ never grants a slot. Returns a command receipt; re-read coordinator/HQ state before treating pause as applied. Required: requestId, scope (job|plan|fleet), actor, reason, expectedEpoch.")]
    public static Task<object> PauseBuild(string requestId, string scope, string actor, string reason, long expectedEpoch, IEventStore events) =>
        RecordAsync("pause", requestId, scope, actor, reason, expectedEpoch, events);

    [McpServerTool, Description("Resume a paused job, plan, or fleet at the current epoch. Cancelled scopes cannot resume. A child resume cannot override a paused ancestor. HQ never grants a slot.")]
    public static Task<object> ResumeBuild(string requestId, string scope, string actor, string reason, long expectedEpoch, IEventStore events) =>
        RecordAsync("resume", requestId, scope, actor, reason, expectedEpoch, events);

    [McpServerTool, Description("Cancel a job, plan, or fleet. Cancel is terminal and cannot resume. HQ never grants a slot.")]
    public static Task<object> CancelBuild(string requestId, string scope, string actor, string reason, long expectedEpoch, IEventStore events) =>
        RecordAsync("cancel", requestId, scope, actor, reason, expectedEpoch, events);

    private static async Task<object> RecordAsync(string verb, string requestId, string scope, string actor, string reason, long expectedEpoch, IEventStore events)
    {
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(scope)
            || string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("requestId, scope, actor and reason are required");
        if (scope is not ("job" or "plan" or "fleet") && !scope.StartsWith("job:", StringComparison.Ordinal)
            && !scope.StartsWith("plan:", StringComparison.Ordinal))
            throw new ArgumentException("scope must be job, plan, fleet, job:<id> or plan:<name>");

        var commandId = Guid.NewGuid().ToString();
        await events.AppendAsync("build.control", new
        {
            verb,
            requestId,
            commandId,
            scope,
            actor,
            reason,
            expectedEpoch,
            grantedSlot = false,
            applied = false,
            note = "receipt only; coordinator apply is a separate readback"
        });
        return new
        {
            ok = true,
            routed = true,
            applied = false,
            grantedSlot = false,
            verb,
            requestId,
            commandId,
            scope
        };
    }
}
