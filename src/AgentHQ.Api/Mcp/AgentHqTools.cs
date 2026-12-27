using System.ComponentModel;
using System.Text.Json;
using AgentHQ.Api.Auth;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using ModelContextProtocol.Server;

namespace AgentHQ.Api.Mcp;

/// <summary>
/// MCP tool façade — thin wrappers over the same service handlers as REST, so both stay in
/// sync by construction. Tool descriptions carry the contract and etiquette (updatedSince,
/// ready=true, herding on stuck states) per the layered guidance model.
/// </summary>
[McpServerToolType]
public static class AgentHqTools
{
    [McpServerTool, Description("One-call operational picture: repositories and plans across the hub AND its spokes (blocked with reasons), verification queue, last event seq, and build (named lease holders with since-when and pidAlive, UAT slots nastv-it and nastv-it-2, current step). Orient with this first; then use get_events(sinceSeq, types) to stay current — never re-list. Pass types=\"\" for every type.")]
    public static async Task<object> GetOverview(IEventStore events, FleetService fleet, BuildService build)
    {
        var repositories = await fleet.ListRepositoriesAsync();
        var all = await fleet.ListPlansAsync();
        return new
        {
            repositories = repositories.Select(r => new
            {
                id = r.Id, rootPath = r.RootPath, @default = r.IsDefault, worker = r.Worker
            }),
            plans = all.Select(PlanRowJson),
            blocked = all.Where(p => p.IsBlocked).Select(PlanRowJson),
            verificationQueue = all.Where(p => p.Status == "implemented").Select(PlanRowJson),
            lastEventSeq = await events.LastSeqAsync(),
            build = await build.StatusAsync()
        };
    }

    [McpServerTool, Description("Live build-system picture: named lease holders including uat-it and uat-it-2 (empty allowed) with session, acquiredAt, and pidAlive; each UAT slot up/down and buildSha matching that slot's /api/health; current step or idle; recent step durations vs norm; open build-system problems.")]
    public static async Task<object> GetBuildStatus(BuildService build) => await build.StatusAsync();

    [McpServerTool, Description("Open build-system problems (slow step, failed step, stale holder, stack down, reuse skipped). Pass \"\" for unused filters.")]
    public static async Task<object> ListBuildProblems(string fingerprint, BuildService build)
    {
        var rows = await build.ListProblemsAsync();
        if (string.IsNullOrWhiteSpace(fingerprint)) return rows;
        return rows;
    }

    [McpServerTool, Description("List registered repositories (id, root path, provider, default flag, worker when spoke-owned). Includes repositories claimed by paired spokes, so real projects living on a spoke are visible here.")]
    public static async Task<object> ListRepositories(FleetService fleet) =>
        (await fleet.ListRepositoriesAsync()).Select(r => new
        {
            id = r.Id, rootPath = r.RootPath, provider = r.Provider,
            @default = r.IsDefault, worker = r.Worker
        });

    [McpServerTool, Description("List development agent sessions. Required: rootPath, updatedSince, status — pass \"\" for unused filters. Pass updatedSince to cheaply catch up instead of re-listing.")]
    public static async Task<object> ListSessions(Core.Domain.IAgentProvider provider, string rootPath, string updatedSince, string status) =>
        await provider.ListSessionsAsync(new Core.Domain.SessionQuery(
            string.IsNullOrWhiteSpace(rootPath) ? null : rootPath,
            DateTimeOffset.TryParse(updatedSince, out var since) ? since : null,
            string.IsNullOrWhiteSpace(status) ? null : status));

    [McpServerTool, Description("Deterministic markdown digest of a session (L1): user messages verbatim, tail-weighted assistant text, tool one-liners. budget = chars (pass -9223372036854775808 for the default 8000).")]
    public static async Task<string> GetSessionDigest(string sessionId, long budget, Core.Domain.IAgentProvider provider)
    {
        var detail = await provider.GetSessionAsync(sessionId);
        if (detail is null) return $"session {sessionId} not found";
        var delta = await provider.GetMessagesAsync(sessionId, new Core.Domain.SessionMessageQuery());
        var limit = budget == long.MinValue
            ? Core.Digest.DigestBuilder.DefaultBudget
            : (int)Math.Clamp(budget, 1, int.MaxValue);
        return Core.Digest.DigestBuilder.Render(detail.Info, delta.Messages, limit);
    }

    [McpServerTool, Description("Filtered message delta for a session (L2): after = sequence (pass -9223372036854775808 for the start), include = comma-separated reasoning,tool (pass \"\" for none).")]
    public static async Task<object> GetSessionMessages(string sessionId, long after, string include, Core.Domain.IAgentProvider provider)
    {
        var set = include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return await provider.GetMessagesAsync(sessionId, new Core.Domain.SessionMessageQuery(
            after == long.MinValue ? null : after,
            set.Contains("reasoning"), set.Contains("tool"), set.Contains("steps")));
    }

    [McpServerTool, Description("Submit a plan (markdown shape: the hub writes docs/plans/<slug>.md; for a spoke-owned repository the submit is queued to the owning spoke, which writes and registers the file and returns routed=true + workerId/commandId). Convention sections: Goal, Context, Steps (markdown checkboxes = progress), Dependencies, Verification Criteria, Documentation, Status Log. Draft against list_lessons so past oversight classes are designed out. Optional description = terse one-line plan summary (≤240 chars); pass \"\" or omit to derive it deterministically from the plan's Summary/Decision/Goal section, and a longer value is refused (422-style error). optional writeScope = omitted/\"\" for none, else the repo-relative path prefixes this plan will touch (JSON array or comma-separated string; collision-guards: entries must be relative, no '..'). Returns slug, description + soft-validation warnings; repo accepts a repository id, root path, or spoke repo name from list_repositories. To register a plan file that already exists on disk (a drafted single file or a multi-file plan's overview), use the hub UI or POST /plans with filePath — the hub adopts it without writing; the MCP tool does not take filePath to keep this call's contract stable.")]
    public static async Task<object> SubmitPlan(string repo, string name, string markdown,
        FleetService fleet, JsonElement? description = null, JsonElement? writeScope = null)
    {
        if (!TryParseOptionalString(description, out var descriptionText))
            return new { error = "description must be a string" };
        var (scope, scopeError) = ParseScopeElement(writeScope);
        if (scopeError is not null) return new { error = scopeError };
        var outcome = await fleet.SubmitAsync(repo, name, markdown,
            description: descriptionText, writeScope: scope);
        if (!outcome.Ok)
            return outcome.Detail is null
                ? new { error = outcome.Error }
                : new { error = outcome.Error, detail = outcome.Detail };
        if (outcome.Routed)
            return new
            {
                routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                status = "queued",
                note = "the owning spoke writes the plan file and registers it; it appears in list_plans after the next projection refresh"
            };
        // Plain names: MCP tool results are serialized by the SDK, not the host's JSON options.
        return new { Id = outcome.Plan!.Id, Slug = outcome.Plan.Slug, Status = outcome.Plan.Status,
            Description = outcome.Plan.Description ?? "", Warnings = outcome.Warnings };
    }

    [McpServerTool, Description("List plans across the hub AND its spokes. Filters: repo = repository id, root path, or spoke repo name (pass \"\" for all); status = exact status code or \"\"; ready = true for in_review + not blocked + dependencies verified/done (off when omitted/null or \"\"); blocked = true for the needs-attention queue (off when omitted/null or \"\"); includeClaimed = true keeps ready-queue rows that a live implement claim holds (default: claimed rows drop out of ready — a claim means somebody is on it). All three flags accept JSON booleans (true/false) and the strings \"true\"/\"false\"/\"\" (\"\" is the sentinel for off); any other value returns an error object. Rows carry claimedBy/claimedAt/claimWorktree/claimBranch, the declared writeScope, and clashes (advisory scope overlaps with other live plans).")]
    public static async Task<object> ListPlans(string repo, string status, FleetService fleet,
        JsonElement? ready = null, JsonElement? blocked = null, JsonElement? includeClaimed = null)
    {
        if (!TryParseFlag(ready, out var readyFlag))
            return new { error = "ready must be a boolean, 'true', 'false', or \"\"" };
        if (!TryParseFlag(blocked, out var blockedFlag))
            return new { error = "blocked must be a boolean, 'true', 'false', or \"\"" };
        if (!TryParseFlag(includeClaimed, out var includeClaimedFlag))
            return new { error = "includeClaimed must be a boolean, 'true', 'false', or \"\"" };
        var rows = await fleet.ListPlansAsync(
            string.IsNullOrWhiteSpace(repo) ? null : repo,
            string.IsNullOrWhiteSpace(status) ? null : status,
            readyFlag, blockedFlag, includeClaimed: includeClaimedFlag);
        return rows.Select(PlanRowJson).ToList();
    }

    [McpServerTool, Description("Read a plan (hub-local or spoke-projected): metadata (including terse description), progress, content, transition history (actors, commands, git heads), dependencies, and linked feature write-ups (completion evidence: title, body, howToView, videoUrl).")]
    public static async Task<object> ReadPlan(string planId, FleetService fleet, FeatureWriteupService writeups)
    {
        var detail = await fleet.GetPlanAsync(planId);
        if (detail is null) return new { error = "not found" };
        var plan = detail.Plan;
        return new
        {
            plan.Id, plan.Slug, plan.Name, description = plan.Description, plan.Status, priority = plan.Priority,
            repositoryId = plan.RepositoryId,
            blocked = plan.IsBlocked, blockedReason = plan.BlockedReason,
            session = plan.SessionExternalId, implementedBy = plan.ImplementedBySessionId,
            claimedBy = plan.ClaimedBy, claimedAt = plan.ClaimedAt,
            claimWorktree = plan.ClaimWorktree, claimBranch = plan.ClaimBranch,
            writeScope = plan.WriteScope, clashes = plan.Clashes,
            progress = new { checkedCount = plan.Checked, total = plan.Total },
            file = plan.FilePath, worker = plan.Worker,
            content = detail.Content,
            fileMissing = detail.FileMissing, fileError = detail.ContentError,
            history = detail.History.Select(h => new
            {
                h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId, h.Command, h.GitHead,
                h.Note, separationOfDutiesWarning = h.SeparationOfDutiesWarning,
                viaShortcut = h.ViaShortcut, at = h.At
            }),
            dependencies = detail.Dependencies.Select(d => new { d.Id, d.Slug, d.Status }),
            writeups = await writeups.ListByPlanAsync(plan.Id)
        };
    }

    [McpServerTool, Description("Manual/fallback status transition; same lifecycle rules as /plan commands. Works for hub-local and spoke-projected plans (a spoke-owned plan is routed to its spoke as the equivalent /plan command and returns routed=true). Resolves the calling session by newest-active-in-repository when sessionId is omitted. Actor: your authenticated identity when you hold one (an agent-role bearer token), else 'openclaw'.")]
    public static async Task<object> UpdatePlanStatus(string planId, string status, string sessionId,
        string by, string note, IPlanStore store, PlanService svc, ISessionStore sessions,
        FleetService fleet, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var actorSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        // Attribution parity with sessions: an MCP call by an authenticated identity (Linda)
        // records that identity as the actor. Loopback callers keep the 'openclaw' convention.
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note;
        PlanStatus to;
        try { to = PlanStatusCodes.FromCode(status); }
        catch (ArgumentException) { return new { error = $"unknown status '{status}'" }; }
        var plan = await store.GetAsync(planId);
        if (plan is null)
        {
            // Spoke-projected plan: the spoke owns the tree and the row; route the equivalent
            // /plan command downward (same state machine, original actor preserved).
            var projection = await fleet.GetProjectionAsync(planId);
            if (projection is null) return new { error = "not found" };
            var from = PlanStatusCodes.FromCode(projection.Status);
            var validation = PlanStateMachine.Validate(from, to);
            if (!validation.IsAllowed) return new { ok = false, error = validation.Error };
            var cmd = PlanStateMachine.CommandFor(from, to);
            if (cmd is null)
                return new { ok = false, error = $"no /plan command moves {from.Code()} to {to.Code()}" };
            var claim = await fleet.FindClaimAsync(projection.WorkerId, projection.RepositoryId);
            if (claim is null)
                return new { ok = false, error = $"repository for plan '{projection.Slug}' is not claimed by a spoke" };
            var commandId = await fleet.RoutePlanCommandAsync(claim, projection.Slug, cmd, cleanNote,
                actorSession ?? by, by);
            return new
            {
                ok = true, routed = true, workerId = projection.WorkerId, commandId,
                status = to.Code(), warnings = validation.Warnings
            };
        }
        if (actorSession is null)
        {
            var active = (await sessions.ListAsync(repoId: plan.RepositoryId, status: "active"))
                .OrderByDescending(s => s.Updated).FirstOrDefault();
            actorSession = active?.ExternalId;
        }
        var outcome = await svc.ApplyManualTransitionAsync(plan, to, by, actorSession, null, cleanNote);
        return outcome.Ok
            ? new { ok = true, status = outcome.Plan!.Status, warnings = outcome.Warnings }
            : new { ok = false, error = outcome.Error };
    }

    [McpServerTool, Description("Close a plan whose file is already archived. Marks done only when the plan file is under docs/plans/done/ or docs/plans/archive/, and re-points the registration at that copy. Refuses a live (unarchived) file, active work, abandoned rows, and a path another plan already holds. archivedPath = \"\" discovers done/<basename> then a unique archive/ match; pass a path when several copies exist. sessionId/by/note use \"\" for not supplied. Hub-local plans apply immediately; spoke-projected plans are routed to the owning spoke and return routed=true. This is the submitted-to-done edge for files already in the archive; update_plan_status still follows the lifecycle and cannot jump submitted → done.")]
    public static async Task<object> CloseArchivedPlan(string planId, string archivedPath,
        string sessionId, string by, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var actorSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note;
        var cleanPath = string.IsNullOrWhiteSpace(archivedPath) ? null : archivedPath.Trim();
        var outcome = await fleet.CloseArchivedAsync(planId, cleanPath, by, actorSession, cleanNote);
        if (!outcome.Ok)
            return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke re-points the registration and marks the plan done; it appears in list_plans after the next projection refresh"
            };
        return new
        {
            ok = true, status = outcome.Plan!.Status, file = outcome.Plan.FilePath,
            warnings = outcome.Warnings
        };
    }

    [McpServerTool, Description("Retire a watcher-created duplicate plan row ({slug}-N). Deletes the duplicate registration and keeps the file. Archive-path holders unblock close_archived_plan. A live-path holder is retired only when the canonical row still owns that same path; the canonical row is left unchanged. Refuses a genuine plan (slug must be canonical-N). Archive-path retire still refuses active work. planId is the duplicate holder. canonicalPlanId = \"\" discovers the canonical slug by stripping the -N suffix. sessionId/by/note use \"\" for not supplied. Hub-local plans apply immediately; spoke-projected plans are routed to the owning spoke and return routed=true. After an archive-path retire, call close_archived_plan on the canonical plan.")]
    public static async Task<object> RetireDuplicateHolder(string planId, string canonicalPlanId,
        string sessionId, string by, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var cleanCanonical = string.IsNullOrWhiteSpace(canonicalPlanId) ? null : canonicalPlanId.Trim();
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note;
        _ = sessionId;
        var outcome = await fleet.RetireDuplicateHolderAsync(planId, cleanCanonical, by, cleanNote);
        if (!outcome.Ok)
            return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke deletes the duplicate registration and keeps the file; a live-path canonical row stays as it is, and an archive-path canonical row still needs close_archived_plan"
            };
        return new
        {
            ok = true, slug = outcome.Plan!.Slug, file = outcome.Plan.FilePath, fileKept = true,
            warnings = outcome.Warnings
        };
    }

    [McpServerTool, Description("Update plan metadata: priority (integer, higher = sooner; pass -9223372036854775808 to leave unchanged) and/or manually link the implementing session of record (pass \"\" to leave unchanged; fallback for missed hooks). Spoke-projected plans are routed to the owning spoke.")]
    public static async Task<object> UpdatePlan(string planId, long priority, string sessionId,
        IPlanStore store, FleetService fleet)
    {
        var plan = await store.GetAsync(planId);
        if (plan is null)
        {
            var projection = await fleet.GetProjectionAsync(planId);
            if (projection is null) return new { error = "not found" };
            var claim = await fleet.FindClaimAsync(projection.WorkerId, projection.RepositoryId);
            if (claim is null)
                return new { error = $"repository for plan '{projection.Slug}' is not claimed by a spoke" };
            var commandId = await fleet.RouteMetaAsync(claim, projection.Slug,
                priority == long.MinValue ? null : priority,
                string.IsNullOrWhiteSpace(sessionId) ? null : sessionId, "openclaw", "openclaw");
            return new { ok = true, routed = true, workerId = projection.WorkerId, commandId };
        }
        await store.UpdateMetaAsync(planId,
            priority == long.MinValue ? null : priority,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId);
        return new { ok = true };
    }

    [McpServerTool, Description("Claim a plan for implementing (agent-hq-collision-guards): first writer wins. Refused while another session holds a live claim (the error names the holder, the claim time and the release path); your own re-claim refreshes it; a claim older than the TTL (default 30 min, AGENTHQ_CLAIM_TTL_MINUTES) is taken over. worktree/branch default to the plan file's Worktree/Branch header — pass them only to override. The `implement` transition claims through the same rule, so this tool is for claiming before you start or re-claiming with a note. sessionId = the holder of record (pass \"\" to use your authenticated identity); note = \"\" for none. Hub-local plans apply immediately; spoke-projected plans are checked against the projection first — a live foreign claim is refused immediately (ok=false, naming holder, claim time and release path), otherwise the claim routes to the owning spoke and returns routed=true (the spoke still enforces first-writer-wins on a stale-projection race).")]
    public static async Task<object> ClaimPlan(string planId, string sessionId, string worktree,
        string branch, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        var holder = string.IsNullOrWhiteSpace(sessionId)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                ? name : "openclaw"
            : sessionId;
        var outcome = await fleet.ClaimPlanAsync(planId, holder,
            string.IsNullOrWhiteSpace(worktree) ? null : worktree.Trim(),
            string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            holder);
        if (!outcome.Ok)
            return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke records the claim on its own row; the projection refreshes with it"
            };
        return new
        {
            ok = true, claimedBy = outcome.Plan?.ClaimedBy,
            worktree = outcome.Plan?.ClaimWorktree, branch = outcome.Plan?.ClaimBranch,
            warnings = outcome.Warnings
        };
    }

    [McpServerTool, Description("Release a plan claim (agent-hq-collision-guards). The holder always may; anyone may release a claim older than the claim TTL (default 30 min) by passing a note — do that when the holder is clearly gone. sessionId = the releasing session (pass \"\" when releasing a stale claim as an outsider). Refused (ok=false) for a live foreign claim: the error names the holder, claim time and release path. Hub-local plans apply immediately; spoke-projected plans refuse a live foreign claim immediately at the hub (including an outsider with sessionId=\"\") and otherwise route to the owning spoke (routed=true), which remains the first-writer-wins authority on a stale-projection race. Claims also clear automatically when a plan reaches done or abandoned.")]
    public static async Task<object> ReleasePlan(string planId, string sessionId, string note,
        string by, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var outcome = await fleet.ReleasePlanAsync(planId,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(),
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            by);
        if (!outcome.Ok)
            return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke releases the claim on its own row; the projection refreshes with it"
            };
        return new { ok = true, warnings = outcome.Warnings };
    }

    [McpServerTool, Description("Declare or replace a plan's write scope (agent-hq-collision-guards): the repo-relative path prefixes the plan will touch (files or directories). writeScope accepts a JSON array string ('[\"src/x\", \"docs/y\"]') or a comma/newline-separated list; pass \"\" to clear the scope. Entries must be repository-relative (no leading '/', no '..'); an empty or undeclared scope clashes with nothing. While a live claim holds, only the claimant may change the scope. Overlaps with other live plans' scopes are ADVISORY (clashes on list_plans/read_plan/get_dashboard) — never blocking. Set it at claim time and keep it current if it grows. Hub-local plans apply immediately; spoke-projected plans are refused immediately (ok=false, naming holder, claim time and release path) when the projection shows a live foreign claim, otherwise routed to the owning spoke (routed=true).")]
    public static async Task<object> SetPlanWriteScope(string planId, string writeScope,
        string sessionId, string by, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var (scope, parseError) = ParseScopeArgument(writeScope);
        if (parseError is not null) return new { ok = false, error = parseError };
        var outcome = await fleet.SetWriteScopeAsync(planId, scope,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(), by);
        if (!outcome.Ok)
            return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke applies the write scope to its own row; the projection refreshes with it"
            };
        return new
        {
            ok = true, writeScope = outcome.Plan is null ? scope : WriteScope.Parse(outcome.Plan.WriteScope),
            warnings = outcome.Warnings
        };
    }

    /// <summary>set_plan_write_scope's text argument: a JSON array string is parsed strictly
    /// (a malformed array is refused, never half-read); otherwise comma/newline separation.</summary>
    private static (IReadOnlyList<string>? Scope, string? Error) ParseScopeElement(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (Array.Empty<string>(), null);
        if (element.Value.ValueKind == JsonValueKind.String)
            return ParseScopeArgument(element.Value.GetString() ?? "");
        if (element.Value.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in element.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return (null, "writeScope must be a JSON array of strings or a comma-separated list");
                list.Add(item.GetString() ?? "");
            }
            return (list, null);
        }
        return (null, "writeScope must be a JSON array of strings or a comma-separated list");
    }

    private static (IReadOnlyList<string>? Scope, string? Error) ParseScopeArgument(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return (Array.Empty<string>(), null); // explicit clear
        if (text.StartsWith('['))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<string>>(text);
                return (list, null);
            }
            catch (JsonException ex)
            {
                return (null, $"writeScope must be a JSON array of strings or a comma-separated list: {ex.Message}");
            }
        }
        return (text.Split(new[] { ',', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), null);
    }

    [McpServerTool, Description("List parsed lesson entries (docs/plans/lessons.md) for a repository — consult when drafting Verification Criteria. repositoryId accepts a repository id or spoke repo name; hub-local and spoke-projected repositories both answer.")]
    public static async Task<object> ListLessons(string repositoryId, FleetService fleet) =>
        (await fleet.ListLessonsAsync(repositoryId)).Select(l => new
        {
            repositoryId = l.RepositoryId, entryId = l.EntryId, title = l.Title,
            category = l.Category, sourcePlanId = l.SourcePlanId,
            contentHash = l.ContentHash, firstSeenAt = l.FirstSeenAt
        }).ToList();

    [McpServerTool, Description("Catch-up poll: events since seq N. Required: sinceSeq (0 is the start of the stream) and types (pass \"\" for every type; comma-separated type names to filter). The rhythm: get_overview first, then this each turn. Returns lastSeq for the next call.")]
    public static async Task<object> GetEvents(long sinceSeq, string types, IEventStore events)
    {
        var filter = types?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        List<Core.Events.AgentHqEvent> rows;
        try { rows = (await events.ReadSinceAsync(sinceSeq, filter)).ToList(); }
        catch (Exception ex) { return new { Error = "READ: " + ex }; }
        return new
        {
            events = rows.Select(e => new
            {
                e.Seq,
                e.Type,
                // Embedded as JSON text: the SDK's serializer would render a JsonElement as
                // {"ValueKind": ...}.
                Payload = System.Text.Json.JsonSerializer.Serialize(e.Payload, Core.Events.AgentHqEvent.JsonOpts),
                e.At
            }),
            LastSeq = await events.LastSeqAsync()
        };
    }

    [McpServerTool, Description("The full Agent HQ playbook: plan convention, lifecycle semantics and who moves what, digest usage, catch-up rhythm, separation of duties, lesson consultation.")]
    public static string GetGuide() => GuideText;

    /// <summary>Wire shape shared by get_overview and list_plans: camelCase, carrying the
    /// fields the original PlanRow serialization exposed plus the lens's worker marker, the
    /// implement claim (collision-guards R1) and the declared write scope + advisory clash
    /// list (R2), so existing MCP consumers keep reading the same keys and new consumers see
    /// who holds what. Nulls are omitted by the SDK serializer policy.</summary>
    private static object PlanRowJson(PlanView p) => new
    {
        id = p.Id, slug = p.Slug, name = p.Name, description = p.Description,
        repositoryId = p.RepositoryId,
        filePath = p.FilePath, status = p.Status, priority = p.Priority,
        isBlocked = p.IsBlocked, isBlockedBool = p.IsBlocked, blocked = p.IsBlocked,
        blockedReason = p.BlockedReason,
        sessionExternalId = p.SessionExternalId, session = p.SessionExternalId,
        implementedBySessionId = p.ImplementedBySessionId, implementedBy = p.ImplementedBySessionId,
        claimedBy = p.ClaimedBy, claimedAt = p.ClaimedAt,
        claimWorktree = p.ClaimWorktree, claimBranch = p.ClaimBranch,
        writeScope = p.WriteScope, clashes = p.Clashes,
        checkedCount = p.Checked, total = p.Total,
        progress = new { checkedCount = p.Checked, total = p.Total },
        version = p.Version, updated = p.Updated, worker = p.Worker
    };

    /// <summary>
    /// Boolean filter binding: MCP clients naturally send JSON booleans for flag parameters
    /// (a string-typed parameter fails in the SDK marshaller before the tool runs). Accepts
    /// JSON true/false, the string spellings "true"/"false"/"" (sentinel = off), and
    /// omitted/null (off); anything else is rejected so the tool returns its error object.
    /// </summary>
    /// <summary>Optional string argument binding: omitted/null means not supplied; a JSON string
    /// is trimmed; anything else is refused so the tool returns an error object.</summary>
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

    private static bool TryParseFlag(JsonElement? raw, out bool? flag)
    {
        flag = null;
        if (raw is null) return true;
        switch (raw.Value.ValueKind)
        {
            case JsonValueKind.True: flag = true; return true;
            case JsonValueKind.False: flag = false; return true;
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                var text = (raw.Value.GetString() ?? "").Trim();
                if (text.Length == 0) return true;
                if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) { flag = true; return true; }
                if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) { flag = false; return true; }
                return false;
            default:
                return false;
        }
    }

    public const string GuideText = """
        # Agent HQ guide

        ## Mission
        You are the project manager. Development agents (ZCode sessions) do the work; you
        scope, submit, herd, and verify. Plans are not only development: research, operations
        and writing run through the same lifecycle. You never touch code, and you never verify
        a plan you implemented yourself (you never implement — separation of duties holds by
        construction).

        ## Orientation rhythm
        1. get_overview once at conversation start.
        2. get_events(sinceSeq, types) each turn to stay current — never re-list. Pass types="" for every type.
        3. All list tools take updatedSince for cheap catch-up.

        ## Plan lifecycle
        submitted → refining → in_review → implementing → implemented → verifying → verified → done,
        with rework verifying → fixing → implemented. deferred/abandoned from any state.
        Moves are recorded by /plan commands from sessions (actor = session id); you act via
        update_plan_status (actor 'openclaw'). A plan whose file is already in docs/plans/done/
        or docs/plans/archive/ is closed with close_archived_plan (re-points the registration
        and marks done); update_plan_status cannot jump submitted → done. If close_archived_plan
        refuses because another row already holds the archive path, retire that duplicate with
        retire_duplicate_holder, then retry the close. A live-path {slug}-N holder whose
        canonical row still owns the same path is also retired with retire_duplicate_holder;
        leave the canonical row in its current status. Blocked is an
        orthogonal flag: blocked=true is the needs-attention queue — surface blocked plans
        with their reasons; that is your primary herding trigger.

        ## Plan convention
        Sections: Goal, Context, Steps (checkboxes = progress), Dependencies, Verification
        Criteria (concrete and testable), Documentation (written during implementation), Status
        Log (append-only phase claims and evidence). Draft Verification Criteria against
        list_lessons so past classes of oversight get caught at authoring time.

        ## Verification
        GET /plans?status=implemented is the verification queue. You may judge criteria checkable
        from recorded evidence and session digests (get_session_digest). Verdicts: verified on
        pass, fixing on fail. The implementing session's claims live in the plan's Status Log —
        read_plan carries them; audit, don't trust.

        ## Sessions
        L0 list → L1 digest per session → L2 messages only when needed. Digests are deterministic;
        condense into your own notes (workspace MEMORY.md) — re-derive, don't remember.

        ## Feature write-ups
        After a user-visible feature is verified, record a short user-perspective note with
        feature_writeup_record, store the demo video, then feature_writeup_publish (which notifies
        and returns the generated /summary link). List unseen items with feature_writeup_list_unseen;
        listing does not mark them seen. Capture is same-session on the stack that proved the build.
        """;
}
