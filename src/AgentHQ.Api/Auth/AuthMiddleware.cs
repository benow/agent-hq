using AgentHQ.Api.Auth;
using AgentHQ.Infrastructure.Services;
using Microsoft.AspNetCore.Http.Json;

namespace AgentHQ.Api.Auth;

/// <summary>
/// The perimeter (part 2, distributed-agent-hq). Requests arriving on loopback are trusted —
/// the ZCode hook keeps its no-token contract, local curl and the in-memory test host just
/// work. Everything else requires a valid bearer token or session cookie on every route,
/// REST, SSE, MCP and static alike. Requests through the trusted edge proxy (the shared
/// secret header) are restricted to <c>/auth/login</c> and <c>/mcp</c>; every other path
/// answers 404, never 401 — a remote caller must not be able to confirm which surfaces exist.
/// </summary>
public sealed class AuthMiddleware
{
    public const string CookieName = "agent_hq_token";
    public const string EdgeHeader = "X-AgentHQ-Edge";

    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext("Subsystem", "auth");

    private readonly RequestDelegate _next;
    private readonly IdentityService _identities;
    private readonly string? _edgeToken;

    public AuthMiddleware(RequestDelegate next, IdentityService identities, string? edgeToken)
    {
        _next = next;
        _identities = identities;
        _edgeToken = string.IsNullOrWhiteSpace(edgeToken) ? null : edgeToken;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        var source = remote?.ToString();
        var path = ctx.Request.Path.Value ?? "/";
        var method = ctx.Request.Method;

        // Loopback is the trusted perimeter: no credentials, full access (hook, local curl,
        // test host). A null remote is the in-process test server — same trust. A token
        // presented on loopback still resolves its identity so a local client stamps its
        // identity harness (cookie -> human, bearer -> identity harness/username) instead of
        // the loopback default 'local'; an invalid token falls back to the loopback admin
        // (never a 401 on the trusted perimeter) and is logged at Debug.
        if (remote is null || System.Net.IPAddress.IsLoopback(remote))
        {
            var loopbackIdentity = await ResolveTokenAsync(ctx, path, source, denyOnFailure: false);
            ctx.Items[AgentHqPrincipalExtensions.ItemsKey] =
                loopbackIdentity is null
                    ? AgentHqPrincipal.LoopbackAdmin
                    : loopbackIdentity with { FromLoopback = true };
            await _next(ctx);
            return;
        }

        var isLoginRequest = path == "/auth/login" && method == "POST";
        var viaEdge = _edgeToken is not null && ctx.Request.Headers.TryGetValue(EdgeHeader, out var v)
                      && string.Equals(v.ToString(), _edgeToken, StringComparison.Ordinal);

        if (viaEdge)
        {
            // External posture: only the login route and MCP exist. 404 everything else,
            // authenticated or not — 401 would confirm the surface exists.
            if (!isLoginRequest && !path.StartsWith("/mcp", StringComparison.Ordinal))
            {
                await _identities.DenyAsync("external edge: restricted path", path, source);
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (isLoginRequest)
            {
                ctx.Items[AgentHqPrincipalExtensions.ItemsKey] = null; // anonymous login
                await _next(ctx);
                return;
            }
            var edgePrincipal = await ResolveTokenAsync(ctx, path, source, denyOnFailure: true);
            if (edgePrincipal is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await WriteErrorAsync(ctx, "unauthorized");
                return;
            }
            // Role policy still applies through the edge. A worker or ci bearer that
            // reached /mcp only because the path was allowlisted is 403 here.
            if (!AuthPolicy.IsAllowed(edgePrincipal, method, path))
            {
                await _identities.DenyAsync(
                    $"role '{edgePrincipal.Role}' not permitted on route", path, source, edgePrincipal.Username);
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await WriteErrorAsync(ctx, "forbidden");
                return;
            }
            ctx.Items[AgentHqPrincipalExtensions.ItemsKey] = edgePrincipal;
            await _next(ctx);
            return;
        }

        if (isLoginRequest || path == "/login")
        {
            ctx.Items[AgentHqPrincipalExtensions.ItemsKey] = null; // anonymous login (rate-limited in the service)
            await _next(ctx);
            return;
        }

        // The pairing bootstrap (part 3, rule 10): the only anonymous contract routes this
        // part adds — create and poll are unauthenticated by design (rate limit + TTL are the
        // abuse controls); approve stays behind the admin cookie below. Not on the edge
        // allowlist, so through the edge these stay 404 like every other non-/mcp path.
        var isPairingCreate = path == "/workers/pairing" && method == "POST";
        var isPairingPoll = path.StartsWith("/workers/pairing/", StringComparison.Ordinal)
                            && method == "GET"
                            && !path.EndsWith("/approve", StringComparison.Ordinal);
        if (isPairingCreate || isPairingPoll)
        {
            ctx.Items[AgentHqPrincipalExtensions.ItemsKey] = null;
            await _next(ctx);
            return;
        }

        var principal = await ResolveTokenAsync(ctx, path, source);
        if (principal is null)
        {
            // A browser navigating gets the login page, not a JSON 401: API clients keep the
            // machine shape. Navigation is GET/HEAD with text/html accepted (an SSE
            // EventSource sends text/event-stream and still gets the JSON 401).
            var wantsHtml = (method == "GET" || method == "HEAD")
                            && ctx.Request.Headers.Accept.ToString().Contains("text/html");
            if (wantsHtml)
            {
                // Keep the original path and query so sign-in can return there. The login
                // page allow-lists next; this redirect only ever names this request's own URL.
                var returnTo = path + (ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value : "");
                if (string.IsNullOrEmpty(returnTo)) returnTo = "/";
                var loginUrl = "/login?next=" + Uri.EscapeDataString(returnTo);
                Log.Information("[auth] HTML navigation {ReturnTo} from {Source} redirected to login with next",
                    returnTo, source);
                ctx.Response.Redirect(loginUrl);
                return;
            }
            await _identities.DenyAsync("no valid token", path, source);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await WriteErrorAsync(ctx, "unauthorized");
            return;
        }
        if (!AuthPolicy.IsAllowed(principal, method, path))
        {
            await _identities.DenyAsync($"role '{principal.Role}' not permitted on route", path, source, principal.Username);
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteErrorAsync(ctx, "forbidden");
            return;
        }
        ctx.Items[AgentHqPrincipalExtensions.ItemsKey] = principal;
        await _next(ctx);
    }

    /// <summary>Bearer header first, then the browser cookie. Returns null when neither
    /// carries a token that resolves to an unrevoked identity. The credential kind decides
    /// the server-resolved actor harness: cookie -> human, bearer -> identity harness or
    /// username (report-evidence).</summary>
    private async Task<AgentHqPrincipal?> ResolveTokenAsync(HttpContext ctx, string path, string? source,
        bool denyOnFailure = true)
    {
        string? raw = null;
        var kind = CredentialKinds.Bearer;
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            raw = auth["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(raw))
        {
            raw = ctx.Request.Cookies[CookieName];
            kind = CredentialKinds.Cookie;
        }
        if (string.IsNullOrEmpty(raw)) return null;

        var resolved = await _identities.AuthenticateAsync(raw);
        if (resolved is null)
        {
            if (denyOnFailure)
                await _identities.DenyAsync("unknown or revoked token", path, source);
            else
                Log.Debug("[auth] loopback request presented an unknown/revoked token; using loopback admin");
            return null;
        }
        var identity = resolved.Value.Identity;
        var harness = kind == CredentialKinds.Cookie
            ? AgentHQ.Core.Plans.PlanHarness.Human
            : AgentHQ.Core.Plans.PlanHarness.FromIdentity(identity.Harness, identity.Username);
        return new AgentHqPrincipal(identity.Username, identity.Role, resolved.Value.Token.Id,
            FromLoopback: false, kind, harness);
    }

    private static async Task WriteErrorAsync(HttpContext ctx, string error)
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsJsonAsync(new { ok = false, error });
    }
}

public static class AuthMiddlewareExtensions
{
    /// <summary>Registered in the composition root with the edge token from options/env.
    /// A factory, not UseMiddleware<T>(args): the reflection binder chokes on the string
    /// argument, and this keeps the construction explicit.</summary>
    public static IApplicationBuilder UseAuth(this IApplicationBuilder app, string? edgeToken)
    {
        var identities = app.ApplicationServices.GetRequiredService<IdentityService>();
        return app.Use(next => new AuthMiddleware(next, identities, edgeToken).InvokeAsync);
    }
}
