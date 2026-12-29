using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Api.Auth;

/// <summary>
/// Server-side actor-harness resolution for every write boundary (report-evidence). The
/// caller's credential selects the harness: cookie session → <c>human</c>; bearer token →
/// the identity's harness, else its username; loopback with a named session → the mirrored
/// session's provider (e.g. <c>zcode</c>); loopback with no session → <c>local</c>. A
/// client-supplied harness value is never consulted.
/// </summary>
public static class CallerHarness
{
    public static string FromPrincipal(AgentHqPrincipal? principal) =>
        principal is null || string.IsNullOrWhiteSpace(principal.Harness)
            ? PlanHarness.Local
            : principal.Harness;

    /// <summary>Resolves the harness for this request. A loopback caller that names a known
    /// session is attributed to that session's provider; otherwise the principal's resolved
    /// harness applies. The session lookup is skipped for authenticated non-loopback callers
    /// (a bearer/cookie identity owns its own harness).</summary>
    public static async Task<string> ResolveAsync(HttpContext? ctx, ISessionStore? sessions,
        string? sessionId = null)
    {
        var principal = ctx?.GetPrincipal();
        if (principal is { FromLoopback: true } && !string.IsNullOrWhiteSpace(sessionId)
            && sessions is not null)
        {
            var row = await sessions.GetAsync(sessionId.Trim());
            if (!string.IsNullOrWhiteSpace(row?.Provider))
                return row.Provider;
        }
        return FromPrincipal(principal);
    }
}
