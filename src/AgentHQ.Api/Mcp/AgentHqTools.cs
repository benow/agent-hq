using System.ComponentModel;
using System.Text.Json;
using AgentHQ.Api.Auth;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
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
        var waitingOn = new
        {
            andy = all.Count(p => p.IsBlocked && p.WaitingOn == "andy"),
            agent = all.Count(p => p.IsBlocked && p.WaitingOn == "agent"),
            external = all.Count(p => p.IsBlocked && p.WaitingOn == "external")
        };
        return new
        {
            repositories = repositories.Select(r => new
            {
                id = r.Id, rootPath = r.RootPath, @default = r.IsDefault, worker = r.Worker
            }),
            plans = all.Select(PlanRowJson),
            blocked = all.Where(p => p.IsBlocked).Select(PlanRowJson),
            waitingOn,
            verificationQueue = all.Where(p => p.Status == "implemented").Select(PlanRowJson),
            derivedComparisonCounts = ProjectionWire.Counts(
                DerivedComparisonCounts.From(all.Select(p => p.Derived!).ToList())),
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

    [McpServerTool, Description("Submit a plan (markdown shape: the hub writes docs/plans/<slug>.md; for a spoke-owned repository the submit is queued to the owning spoke, which writes and registers the file and returns routed=true + workerId/commandId). Author it complete at the start: write the Title as the first H1 (`# <title>`), a `Summary:` line (≤240), a `User impact:` line (≤400), an `Origin:` line (≤240; e.g. QA finding, feature request, Andy request, agent discovery), and the relationships (`Depends on:`, `Supersedes:`, `Superseded by:` header lines or slugs — unresolved slugs come back as warnings) so the report metadata is present without follow-up writes. Convention sections: Goal, Context, Steps (markdown checkboxes = progress), Dependencies, Verification Criteria, Documentation, Status Log. Draft against list_lessons so past oversight classes are designed out. Optional description = terse one-line plan summary (≤240 chars); pass \"\" or omit to derive it deterministically from the plan's Summary/Decision/Goal section, and a longer value is refused (422-style error). optional writeScope = omitted/\"\" for none, else the repo-relative path prefixes this plan will touch (JSON array or comma-separated string; collision-guards: entries must be relative, no '..'). Returns slug, description + soft-validation warnings; repo accepts a repository id, root path, or spoke repo name from list_repositories. To register a plan file that already exists on disk (a drafted single file or a multi-file plan's overview), use the hub UI or POST /plans with filePath — the hub adopts it without writing; the MCP tool does not take filePath to keep this call's contract stable.")]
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
                warnings = outcome.Warnings,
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

    [McpServerTool, Description("Read a plan (hub-local or spoke-projected): metadata (including terse description), progress, content, transition history (actors, commands, git heads), dependencies, linked feature write-ups (completion evidence: title, body, howToView, videoUrl), factsBackfilled (true when done-state facts were recorded by a post-done outcome call), and evidenceGaps/hasEvidenceGap (first-class write-up evidence gaps recorded at done time: writeup-capture-unreachable or writeup-missing).")]
    public static async Task<object> ReadPlan(string planId, FleetService fleet, FeatureWriteupService writeups)
    {
        var detail = await fleet.GetPlanAsync(planId);
        if (detail is null) return new { error = "not found" };
        var plan = detail.Plan;
        return new
        {
            plan.Id, plan.Slug, plan.Name, title = TitleOf(plan), description = plan.Description,
            summary = plan.Summary ?? "", userImpact = plan.UserImpact ?? "", origin = plan.Origin ?? "",
            plan.Status, priority = plan.Priority,
            repositoryId = plan.RepositoryId,
            blocked = plan.IsBlocked, blockedReason = plan.BlockedReason, waitingOn = plan.WaitingOn,
            session = plan.SessionExternalId, implementedBy = plan.ImplementedBySessionId,
            claimedBy = plan.ClaimedBy, claimedAt = plan.ClaimedAt,
            claimWorktree = plan.ClaimWorktree, claimBranch = plan.ClaimBranch,
            writeScope = plan.WriteScope, clashes = plan.Clashes,
            landedSha = plan.LandedSha, deployedSha = plan.DeployedSha, deployRunId = plan.DeployRunId,
            verifiedBy = plan.VerifiedBy, verifiedAt = plan.VerifiedAt, doneAt = plan.DoneAt,
            factsBackfilled = plan.FactsBackfilled,
            evidenceGaps = GapsOf(plan.EvidenceGaps), hasEvidenceGap = plan.HasEvidenceGap,
            dependsOn = LinksOf(plan.DependsOn ?? detail.Dependencies),
            unblocks = LinksOf(plan.Unblocks), supersedes = LinksOf(plan.Supersedes),
            supersededBy = LinksOf(plan.SupersededBy),
            progress = new { checkedCount = plan.Checked, total = plan.Total },
            file = plan.FilePath, worker = plan.Worker,
            content = detail.Content,
            fileMissing = detail.FileMissing, fileError = detail.ContentError,
            history = detail.History.Select(h => new
            {
                h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId, h.ActorHarness,
                h.Command, h.GitHead, h.Note,
                separationOfDutiesWarning = h.SeparationOfDutiesWarning,
                viaShortcut = h.ViaShortcut, at = h.At
            }),
            dependencies = detail.Dependencies.Select(d => new { d.Id, d.Slug, d.Status }),
            writeups = await writeups.ListByPlanAsync(plan.Id),
            derived = ProjectionWire.Derived(plan.Derived)
        };
    }

    [McpServerTool, Description("Manual/fallback status transition; same lifecycle rules as /plan commands. Works for hub-local and spoke-projected plans (a spoke-owned plan is routed to its owning spoke and returns routed=true). Resolves the calling session by newest-active-in-repository when sessionId is omitted. Actor: your authenticated identity when you hold one (an agent-role bearer token), else 'openclaw'. The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. Optional outcome facts (verifiedBy/verifiedAt on a verified transition; doneAt/landedSha/deployedSha/deployRunId on a done transition) are recorded natively on that transition only when supplied — never inferred. Entering done requires a non-empty userImpact and origin (plan header User impact:/Origin: or set_plan_metadata); for engineering-only work use userImpact \"No user impact — engineering only\" (origin is always required). Facts recorded by record_plan_outcome on an already-done plan are flagged as a backfill. For the blocked flag path use set_plan_blocked (accepts blockedReason and waitingOn).")]
    public static async Task<object> UpdatePlanStatus(string planId, string status, string sessionId,
        string by, string note, IPlanStore store, PlanService svc, ISessionStore sessions,
        FleetService fleet, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor,
        JsonElement? harness = null,
        JsonElement? verifiedBy = null, JsonElement? verifiedAt = null, JsonElement? landedSha = null,
        JsonElement? deployedSha = null, JsonElement? deployRunId = null, JsonElement? doneAt = null)
    {
        var actorSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        // Attribution parity with sessions: an MCP call by an authenticated identity (Linda)
        // records that identity as the actor. Loopback callers keep the 'openclaw' convention.
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note;
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, actorSession);
        if (!TryParseOptionalTime(verifiedAt, out var verifiedAtValue)) return new { error = "verifiedAt must be an ISO-8601 timestamp or epoch milliseconds" };
        if (!TryParseOptionalTime(doneAt, out var doneAtValue)) return new { error = "doneAt must be an ISO-8601 timestamp or epoch milliseconds" };
        if (!TryParseOptionalString(verifiedBy, out var verifiedByValue)) return new { error = "verifiedBy must be a string" };
        if (!TryParseOptionalString(landedSha, out var landedShaValue)) return new { error = "landedSha must be a string" };
        if (!TryParseOptionalString(deployedSha, out var deployedShaValue)) return new { error = "deployedSha must be a string" };
        if (!TryParseOptionalString(deployRunId, out var deployRunIdValue)) return new { error = "deployRunId must be a string" };
        var facts = new PlanOutcomeFacts
        {
            VerifiedBy = verifiedByValue, VerifiedAt = verifiedAtValue,
            LandedSha = landedShaValue, DeployedSha = deployedShaValue,
            DeployRunId = deployRunIdValue, DoneAt = doneAtValue
        };

        PlanStatus to;
        try { to = PlanStatusCodes.FromCode(status); }
        catch (ArgumentException) { return new { error = $"unknown status '{status}'" }; }
        var plan = await store.GetAsync(planId);
        if (plan is null)
        {
            // Spoke-projected plan: the spoke owns the tree and the row; route downward.
            var projection = await fleet.GetProjectionAsync(planId);
            if (projection is null) return new { error = "not found" };
            var from = PlanStatusCodes.FromCode(projection.Status);
            var validation = PlanStateMachine.Validate(from, to);
            if (!validation.IsAllowed) return new { ok = false, error = validation.Error };
            if (facts.HasAny)
            {
                var outcome = await fleet.RecordPlanOutcomeAsync(planId, to.Code(), facts, by,
                    actorSession, harnessText, cleanNote);
                if (!outcome.Ok) return new { ok = false, error = outcome.Error };
                return new
                {
                    ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                    status = to.Code(), warnings = validation.Warnings
                };
            }
            var cmd = PlanStateMachine.CommandFor(from, to);
            if (cmd is null)
                return new { ok = false, error = $"no /plan command moves {from.Code()} to {to.Code()}" };
            var claim = await fleet.FindClaimAsync(projection.WorkerId, projection.RepositoryId);
            if (claim is null)
                return new { ok = false, error = $"repository for plan '{projection.Slug}' is not claimed by a spoke" };
            // Surfaced routing (hq-close-stall): the spoke's refusal comes back through this
            // tool call instead of sitting in worker_commands.result_error unseen.
            var routed = await fleet.RoutePlanCommandSurfacedAsync(claim, projection, cmd, cleanNote,
                actorSession ?? by, by, harnessText, actorSession);
            if (!routed.Ok) return new { ok = false, error = routed.Error };
            return new
            {
                ok = true, routed = true, workerId = projection.WorkerId, commandId = routed.CommandId,
                status = to.Code(), warnings = validation.Warnings
            };
        }
        if (actorSession is null)
        {
            var active = (await sessions.ListAsync(repoId: plan.RepositoryId, status: "active"))
                .OrderByDescending(s => s.Updated).FirstOrDefault();
            actorSession = active?.ExternalId;
        }
        harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, actorSession);
        var transition = await svc.ApplyManualTransitionAsync(plan, to, by, actorSession, null,
            cleanNote, harness: harnessText, outcome: facts.HasAny ? facts : null);
        return transition.Ok
            ? new { ok = true, status = transition.Plan!.Status, warnings = transition.Warnings }
            : new { ok = false, error = transition.Error };
    }

    [McpServerTool, Description("Set or clear a plan's blocked flag with its reason and waitingOn (andy|agent|external; case-insensitive; any other value is a clear error on BOTH block and unblock). blocked accepts JSON true/false or the strings \"true\"/\"false\" (required). Blocking requires a non-empty reason: pass it as blockedReason (preferred; the older `reason` argument is still accepted as an alias and `blockedReason` wins when both are non-empty); it is stored as blockedReason. Unblocking clears blockedReason and waitingOn. blockedReason/reason/sessionId/by/note/waitingOn may be \"\" for not supplied. The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. Hub-local plans apply immediately; spoke-projected plans route to the owning spoke.")]
    public static async Task<object> SetPlanBlocked(string planId, JsonElement? blocked, string reason,
        string waitingOn, string sessionId, string by, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null, JsonElement? blockedReason = null)
    {
        if (!TryParseFlag(blocked, out var blockedFlag) || blockedFlag is null)
            return new { ok = false, error = "blocked must be a boolean, 'true', or 'false'" };
        if (!TryParseNullableString(blockedReason, out var blockedReasonText))
            return new { ok = false, error = "blockedReason must be a string" };
        var effectiveReason = !string.IsNullOrWhiteSpace(blockedReasonText) ? blockedReasonText : reason;
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var sessionText = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, sessionText);
        var outcome = await fleet.SetPlanBlockedAsync(planId, blockedFlag.Value,
            string.IsNullOrWhiteSpace(effectiveReason) ? null : effectiveReason.Trim(),
            string.IsNullOrWhiteSpace(waitingOn) ? null : waitingOn.Trim(),
            by, sessionText, harnessText, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
        if (!outcome.Ok) return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke applies the blocked flag on its own row; the projection refreshes with it"
            };
        return new
        {
            ok = true, status = outcome.Plan?.Status, blocked = outcome.Plan?.IsBlockedBool,
            blockedReason = outcome.Plan?.BlockedReason, waitingOn = outcome.Plan?.WaitingOn,
            warnings = outcome.Warnings
        };
    }

    [McpServerTool, Description("Set a plan's author metadata (plan-report-metadata): title, summary (≤240), userImpact (≤400), origin (≤240), waitingOn (andy|agent|external), and structured relationships dependsOn/supersedes/supersededBy (slug or id strings; JSON array or comma-separated). Every field is optional: omitted/null leaves it unchanged; an empty string (or [] for relationships) clears it. Length/validation errors are refused, never truncated; unresolved relationship slugs are returned as warnings, never silently dropped. Unresolved tokens are not stored. Records who/when (metadata history + plan.metadata_changed) and marks supersession housekeeping (plan.superseded). The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. Hub-local plans apply immediately; spoke-projected plans route to the owning spoke.")]
    public static async Task<object> SetPlanMetadata(string planId, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? title = null, JsonElement? summary = null, JsonElement? userImpact = null,
        JsonElement? origin = null, JsonElement? waitingOn = null,
        JsonElement? dependsOn = null, JsonElement? supersedes = null, JsonElement? supersededBy = null,
        JsonElement? harness = null, JsonElement? by = null, JsonElement? note = null,
        JsonElement? sessionId = null)
    {
        var patch = new PlanMetadataPatch();
        if (!TryParsePatchString(title, "title", out var titleValue)) return new { ok = false, error = "title must be a string" };
        if (titleValue.Supplied) { patch.HasTitle = true; patch.Title = titleValue.Value; }
        if (!TryParsePatchString(summary, "summary", out var summaryValue)) return new { ok = false, error = "summary must be a string" };
        if (summaryValue.Supplied) { patch.HasSummary = true; patch.Summary = summaryValue.Value; }
        if (!TryParsePatchString(userImpact, "userImpact", out var impactValue)) return new { ok = false, error = "userImpact must be a string" };
        if (impactValue.Supplied) { patch.HasUserImpact = true; patch.UserImpact = impactValue.Value; }
        if (!TryParsePatchString(origin, "origin", out var originValue)) return new { ok = false, error = "origin must be a string" };
        if (originValue.Supplied) { patch.HasOrigin = true; patch.Origin = originValue.Value; }
        if (!TryParsePatchString(waitingOn, "waitingOn", out var waitingValue)) return new { ok = false, error = "waitingOn must be a string" };
        if (waitingValue.Supplied) { patch.HasWaitingOn = true; patch.WaitingOn = waitingValue.Value; }
        if (!TryParseLinkArg(dependsOn, out var depList, out var depError)) return new { ok = false, error = depError };
        if (depList is not null) { patch.HasDependsOn = true; patch.DependsOn = depList; }
        if (!TryParseLinkArg(supersedes, out var supList, out var supError)) return new { ok = false, error = supError };
        if (supList is not null) { patch.HasSupersedes = true; patch.Supersedes = supList; }
        if (!TryParseLinkArg(supersededBy, out var supByList, out var supByError)) return new { ok = false, error = supByError };
        if (supByList is not null) { patch.HasSupersededBy = true; patch.SupersededBy = supByList; }
        if (!patch.HasAny) return new { ok = false, error = "no metadata fields supplied" };
        var principal = accessor.HttpContext?.GetPrincipal();
        if (!TryParseNullableString(by, out var byText))
            return new { ok = false, error = "by must be a string" };
        byText = string.IsNullOrWhiteSpace(byText)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : byText;
        string? noteText, sessionText;
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        if (!TryParseNullableString(note, out noteText)) return new { ok = false, error = "note must be a string" };
        if (!TryParseNullableString(sessionId, out sessionText)) return new { ok = false, error = "sessionId must be a string" };
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, sessionText);
        var outcome = await fleet.SetPlanMetadataAsync(planId, patch, byText!, sessionText,
            harnessText, noteText);
        if (!outcome.Ok) return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke applies the metadata patch to its own row; the projection refreshes with it"
            };
        var detail = await fleet.GetPlanAsync(outcome.Plan!.Id);
        var p = detail?.Plan;
        return new
        {
            ok = true, id = outcome.Plan.Id, slug = outcome.Plan.Slug,
            title = p is null ? TitleOf(outcome.Plan) : TitleOf(p),
            summary = p?.Summary ?? outcome.Plan.Summary ?? "",
            userImpact = p?.UserImpact ?? outcome.Plan.UserImpact ?? "",
            origin = p?.Origin ?? outcome.Plan.Origin ?? "",
            waitingOn = p?.WaitingOn ?? outcome.Plan.WaitingOn,
            dependsOn = LinksOf(p?.DependsOn), unblocks = LinksOf(p?.Unblocks),
            supersedes = LinksOf(p?.Supersedes), supersededBy = LinksOf(p?.SupersededBy),
            warnings = outcome.Warnings
        };
    }

    [McpServerTool, Description("Record done-state facts on a plan (plan-report-metadata R5), optionally moving status through the same lifecycle state machine. status = \"\" records facts only on a verified/done plan; a non-empty status applies the manual transition first. verifiedBy/verifiedAt apply to verified (and done); doneAt/landedSha/deployedSha/deployRunId apply only to done. Timestamps accept ISO-8601 or epoch milliseconds; pass \"\" for not supplied. All facts are optional and never inferred by the hub — the report distinguishes merged (landedSha) from live (deployedSha/deployRunId). Pass done facts with the transition that enters done (status=\"done\") — that is the native path; calling this facts-only on an already-done plan records the facts as a backfill (transition.backfill=true, plan.factsBackfilled=true). The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. sessionId/by/note use \"\" for not supplied. Hub-local plans apply immediately; spoke-projected plans route to the owning spoke.")]
    public static async Task<object> RecordPlanOutcome(string planId, string status, string verifiedBy,
        string verifiedAt, string landedSha, string deployedSha, string deployRunId, string doneAt,
        string sessionId, string by, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null)
    {
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var sessionText = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, sessionText);
        DateTimeOffset? verifiedAtValue = null, doneAtValue = null;
        if (!string.IsNullOrWhiteSpace(verifiedAt) && !TryParseTimeString(verifiedAt, out verifiedAtValue))
            return new { ok = false, error = "verifiedAt must be an ISO-8601 timestamp or epoch milliseconds" };
        if (!string.IsNullOrWhiteSpace(doneAt) && !TryParseTimeString(doneAt, out doneAtValue))
            return new { ok = false, error = "doneAt must be an ISO-8601 timestamp or epoch milliseconds" };
        var facts = new PlanOutcomeFacts
        {
            VerifiedBy = string.IsNullOrWhiteSpace(verifiedBy) ? null : verifiedBy.Trim(),
            VerifiedAt = verifiedAtValue,
            LandedSha = string.IsNullOrWhiteSpace(landedSha) ? null : landedSha.Trim(),
            DeployedSha = string.IsNullOrWhiteSpace(deployedSha) ? null : deployedSha.Trim(),
            DeployRunId = string.IsNullOrWhiteSpace(deployRunId) ? null : deployRunId.Trim(),
            DoneAt = doneAtValue
        };
        if (!string.IsNullOrWhiteSpace(status) && !PlanStatusCodes.AllCodes.Contains(status.Trim()))
            return new { ok = false, error = $"unknown status '{status}'" };
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var outcome = await fleet.RecordPlanOutcomeAsync(planId,
            string.IsNullOrWhiteSpace(status) ? null : status.Trim(), facts, by,
            sessionText, harnessText,
            string.IsNullOrWhiteSpace(note) ? null : note.Trim());
        if (!outcome.Ok) return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = "the owning spoke records the outcome facts/transition on its own row; the projection refreshes with it"
            };
        var p = outcome.Plan!;
        return new
        {
            ok = true, id = p.Id, slug = p.Slug, status = p.Status,
            landedSha = p.LandedSha, deployedSha = p.DeployedSha, deployRunId = p.DeployRunId,
            verifiedBy = p.VerifiedBy, verifiedAt = p.VerifiedAt, doneAt = p.DoneAt,
            warnings = outcome.Warnings
        };
    }

    [McpServerTool, Description("Read-only daily report feed (plan-report-metadata): the plans that changed status in the half-open window [since, until), with title, slug, status, summary, userImpact, origin, blockedReason, waitingOn, dependsOn/unblocks/supersedes/supersededBy, and done-state facts inline (no full markdown), plus factsBackfilled/evidenceGaps/hasEvidenceGap on each item and the transition (fromStatus→toStatus, at, actor, actorHarness, note, backfill — true when post-done outcome facts were recorded as a backfill) and the plan's linked completion write-ups inline as writeups [{id, title, howToView, videoUrl, summaryUrl, publishedAt, publishedDate}] (empty array when none; for published write-ups videoUrl/summaryUrl are absolute URLs built from the configured public origin so the report can cite recorded evidence without a read_plan per plan; an unpublished step-by-step write-up has those URLs null and only id/title/howToView). Bulk/reconcile/archive and supersede housekeeping is marked housekeeping=true so a report can separate it from a real day's work. since and until are ISO-8601 timestamps or numeric strings of epoch milliseconds (a JSON number is not a string parameter); since must be before until and the range is at most 31 days. Items also carry evidenceGaps/hasEvidenceGap; a top-level flattened evidenceGaps list (planId, slug, kind, reason, detail, recordedAt, recordedBy, actorHarness) covers every gap referenced in the window, deduplicated by plan+kind, so the report needs no read_plan per plan. Ordered deterministically by time, then slug. Read-only; reader role allowed.")]
    public static async Task<object> GetDailyDigest(string since, string until, DailyDigestService digest)
    {
        if (!TryParseTimeString(since, out var sinceValue) || sinceValue is null)
            return new { error = "since must be an ISO-8601 timestamp or numeric string of epoch milliseconds" };
        if (!TryParseTimeString(until, out var untilValue) || untilValue is null)
            return new { error = "until must be an ISO-8601 timestamp or numeric string of epoch milliseconds" };
        if (sinceValue >= untilValue)
            return new { error = "since must be before until" };
        if (untilValue - sinceValue > DailyDigestService.MaxRange)
            return new { error = $"range must be at most {DailyDigestService.MaxRangeDays} days" };
        DailyDigestResult result;
        try
        {
            result = await digest.BuildAsync(sinceValue.Value, untilValue.Value);
        }
        catch (ArgumentException ex)
        {
            return new { error = ex.Message };
        }
        return new
        {
            since = result.Since, until = result.Until,
            items = result.Items.Select(i =>
            {
                var p = i.Plan;
                return new
                {
                    planId = i.PlanId, slug = i.Slug,
                    title = p is null ? null : TitleOf(p), name = p?.Name,
                    status = p?.Status, summary = p?.Summary ?? "", userImpact = p?.UserImpact ?? "",
                    origin = p?.Origin ?? "", blockedReason = p?.BlockedReason,
                    waitingOn = p?.WaitingOn,
                    dependsOn = p is null ? Array.Empty<object>() : LinksOf(p.DependsOn),
                    unblocks = p is null ? Array.Empty<object>() : LinksOf(p.Unblocks),
                    supersedes = p is null ? Array.Empty<object>() : LinksOf(p.Supersedes),
                    supersededBy = p is null ? Array.Empty<object>() : LinksOf(p.SupersededBy),
                    landedSha = p?.LandedSha, deployedSha = p?.DeployedSha,
                    deployRunId = p?.DeployRunId, verifiedBy = p?.VerifiedBy,
                    verifiedAt = p?.VerifiedAt, doneAt = p?.DoneAt,
                    factsBackfilled = p?.FactsBackfilled ?? false,
                    evidenceGaps = p is null ? Array.Empty<object>() : GapsOf(p.EvidenceGaps),
                    hasEvidenceGap = p?.HasEvidenceGap ?? false,
                    writeups = i.Writeups.Select(w => new
                    {
                        id = w.Id, title = w.Title, howToView = w.HowToView,
                        videoUrl = w.VideoUrl, summaryUrl = w.SummaryUrl,
                        publishedAt = w.PublishedAt, publishedDate = w.PublishedDate
                    }).ToList(),
                    housekeeping = i.Transition.Housekeeping,
                    transition = new
                    {
                        type = i.Transition.Type, seq = i.Transition.Seq,
                        at = i.Transition.At, fromStatus = i.Transition.FromStatus,
                        toStatus = i.Transition.ToStatus, actor = i.Transition.Actor,
                        actorType = i.Transition.ActorType, actorHarness = i.Transition.ActorHarness,
                        note = i.Transition.Note, command = i.Transition.Command,
                        backfill = i.Transition.Backfill
                    }
                };
            }).ToList(),
            evidenceGaps = result.EvidenceGaps.Select(g => new
            {
                planId = g.PlanId, slug = g.Slug,
                kind = g.Gap.Kind, reason = g.Gap.Reason, detail = g.Gap.Detail,
                recordedAt = g.Gap.RecordedAt, recordedBy = g.Gap.RecordedBy,
                actorHarness = g.Gap.ActorHarness
            }).ToList()
        };
    }

    [McpServerTool, Description("Close a plan whose file is already archived. Marks done only when the plan file is under docs/plans/done/ or docs/plans/archive/, and re-points the registration at that copy. For rows that are inactive before done (submitted, refining, in_review, deferred) or already done (re-point), and it refuses a live (unarchived) file, abandoned rows, a path another plan already holds, and active work — implementing, implemented, verifying, fixing, and verified. A verified plan closes through the normal lifecycle instead: update_plan_status with status done (or record_plan_outcome with status done) after the file is archived. archivedPath = \"\" discovers done/<basename> then a unique archive/ match; pass a path when several copies exist. Optional outcome facts recorded natively on the done transition (same semantics as update_plan_status): landedSha (merged), deployedSha/deployRunId (live), verifiedBy/verifiedAt, doneAt — omitted/null means not inferred; doneAt defaults to now on entering done. Entering done requires a non-empty userImpact and origin in the archived plan header or via set_plan_metadata; engineering-only uses userImpact \"No user impact — engineering only\". The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. sessionId/by/note use \"\" for not supplied. Hub-local plans apply immediately; spoke-projected plans are routed to the owning spoke and return routed=true. This is the inactive-before-done edge for files already in the archive; update_plan_status still follows the lifecycle and cannot jump submitted → done.")]
    public static async Task<object> CloseArchivedPlan(string planId, string archivedPath,
        string sessionId, string by, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null, JsonElement? verifiedBy = null, JsonElement? verifiedAt = null,
        JsonElement? landedSha = null, JsonElement? deployedSha = null,
        JsonElement? deployRunId = null, JsonElement? doneAt = null)
    {
        var actorSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note;
        var cleanPath = string.IsNullOrWhiteSpace(archivedPath) ? null : archivedPath.Trim();
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, actorSession);
        if (!TryParseOptionalTime(verifiedAt, out var verifiedAtValue))
            return new { ok = false, error = "verifiedAt must be an ISO-8601 timestamp or epoch milliseconds" };
        if (!TryParseOptionalTime(doneAt, out var doneAtValue))
            return new { ok = false, error = "doneAt must be an ISO-8601 timestamp or epoch milliseconds" };
        if (!TryParseOptionalString(verifiedBy, out var verifiedByValue))
            return new { ok = false, error = "verifiedBy must be a string" };
        if (!TryParseOptionalString(landedSha, out var landedShaValue))
            return new { ok = false, error = "landedSha must be a string" };
        if (!TryParseOptionalString(deployedSha, out var deployedShaValue))
            return new { ok = false, error = "deployedSha must be a string" };
        if (!TryParseOptionalString(deployRunId, out var deployRunIdValue))
            return new { ok = false, error = "deployRunId must be a string" };
        var facts = new PlanOutcomeFacts
        {
            VerifiedBy = verifiedByValue, VerifiedAt = verifiedAtValue,
            LandedSha = landedShaValue, DeployedSha = deployedShaValue,
            DeployRunId = deployRunIdValue, DoneAt = doneAtValue
        };
        var outcome = await fleet.CloseArchivedAsync(planId, cleanPath, by, actorSession, cleanNote,
            facts.HasAny ? facts : null, harnessText);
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
            landedSha = outcome.Plan.LandedSha, deployedSha = outcome.Plan.DeployedSha,
            deployRunId = outcome.Plan.DeployRunId, verifiedBy = outcome.Plan.VerifiedBy,
            verifiedAt = outcome.Plan.VerifiedAt, doneAt = outcome.Plan.DoneAt,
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

    [McpServerTool, Description("Restore an accidentally abandoned plan to a lifecycle state (audited repair path). Only a row currently in abandoned may be restored. The target must be one of refining, in_review, implementing, implemented, verifying, fixing, verified, deferred — never done (closure still runs through the normal done/close path) and never submitted. An actor and a non-empty reason are required; the move is recorded as a plan.status_changed event and history row with command restore_plan (actor, harness, note), and restore is not a /plan command edge. verified is for work whose code already landed and whose proof already passed. Hub-local plans apply immediately; spoke-projected plans are routed to the owning spoke and return routed=true. by identifies the actor (authenticated identity, else openclaw); sessionId is the acting session; note is the required reason. The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored.")]
    public static async Task<object> RestorePlan(string planId, string status, string sessionId,
        string by, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null)
    {
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                ? name : "openclaw"
            : by;
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (cleanNote is null)
            return new { ok = false, error = "restore_plan requires a reason (note)" };
        PlanStatus target;
        try { target = PlanStatusCodes.FromCode((status ?? "").Trim()); }
        catch (ArgumentException) { return new { ok = false, error = $"unknown status '{status}'" }; }
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim());
        var outcome = await fleet.RestoreAbandonedAsync(planId, target, by,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId, cleanNote, harnessText);
        if (!outcome.Ok) return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                status = target.Code(),
                note = "the owning spoke revives the row; it appears in read_plan after the next projection refresh"
            };
        return new
        {
            ok = true, status = outcome.Plan!.Status, slug = outcome.Plan.Slug,
            file = outcome.Plan.FilePath, warnings = outcome.Warnings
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

    /// <summary>Parses the blocked argument shared by triage_plan/bulk_triage_plans: "" leaves
    /// the flag unchanged, "true"/"false" (or a JSON boolean) set it, anything else is refused.</summary>
    private static bool? ParseTriageBlocked(JsonElement? element, out string? error)
    {
        error = null;
        if (element is null) return null;
        if (element.Value.ValueKind == JsonValueKind.Null) return null;
        if (element.Value.ValueKind == JsonValueKind.True) return true;
        if (element.Value.ValueKind == JsonValueKind.False) return false;
        if (element.Value.ValueKind == JsonValueKind.String)
        {
            var text = element.Value.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            error = $"blocked must be true, false, or \"\" (got '{text}')";
            return null;
        }
        error = "blocked must be true, false, or \"\"";
        return null;
    }

    private static PlanMetadataPatch TriageMetadataPatch(string? summary, string? userImpact, string? origin)
    {
        var patch = new PlanMetadataPatch();
        if (!string.IsNullOrEmpty(summary)) { patch.HasSummary = true; patch.Summary = summary; }
        if (!string.IsNullOrEmpty(userImpact)) { patch.HasUserImpact = true; patch.UserImpact = userImpact; }
        if (!string.IsNullOrEmpty(origin)) { patch.HasOrigin = true; patch.Origin = origin; }
        return patch;
    }

    private static object ToTriageResult(FleetService.PlanMutationOutcome outcome)
    {
        if (!outcome.Ok) return new { ok = false, error = outcome.Error };
        if (outcome.Routed)
            return new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                status = outcome.Plan?.Status
            };
        return new { ok = true, status = outcome.Plan?.Status, warnings = outcome.Warnings };
    }

    [McpServerTool, Description("Bulk-triage reconciliation: walk ONE plan to a target lifecycle state through the legal edges in a single call, optionally applying priority, the blocked flag and summary/userImpact/origin metadata in the same operation. Built for status reconciliation of many plans (the 2026-12-31 bulk triage): doing it one hop per call cost 3-5 round trips per plan, each waiting for the spoke's next command claim. Every hop is a real transition with its own history row (command triage) and the whole path is validated before the first write; an unreachable target refuses with nothing changed and only legal edges are used (no state-machine bypass). targetStatus: refining | in_review | implementing | implemented | verifying | verified | done | deferred | abandoned (never submitted). A done target on a row inactive before done takes the close_archived_plan path, so the archived file must already be at docs/plans/done/ or archive/. priority: integer (higher = sooner) or -9223372036854775808 to leave unchanged. blocked: true | false | \"\" unchanged; blockedReason is required when blocking. summary/userImpact/origin: \"\" leaves unchanged (requirement for entering done is the same as update_plan_status). sessionId/by/note: the reason (note) is required. Spoke-projected plans are validated here and routed as ONE command, returning routed=true with a commandId (the spoke applies the chain on its next claim); pass awaitResult=true to have the command's refusal surfaced before returning. See bulk_triage_plans for the many-plan call.")]
    public static async Task<object> TriagePlan(string planId, string targetStatus, long priority,
        string blocked, string blockedReason, string waitingOn, string summary, string userImpact,
        string origin, string sessionId, string by, string note, bool awaitResult,
        FleetService fleet, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor,
        ISessionStore sessions, JsonElement? harness = null)
    {
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var sessionText = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, sessionText);
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        bool? blockedFlag;
        if (string.IsNullOrWhiteSpace(blocked)) blockedFlag = null;
        else if (blocked.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) blockedFlag = true;
        else if (blocked.Trim().Equals("false", StringComparison.OrdinalIgnoreCase)) blockedFlag = false;
        else return new { ok = false, error = $"blocked must be true, false, or \"\" (got '{blocked}')" };
        var patch = TriageMetadataPatch(summary, userImpact, origin);
        var outcome = await fleet.TriagePlanAsync(planId, targetStatus,
            priority == long.MinValue ? null : priority, blockedFlag, blockedReason, waitingOn,
            patch.HasAny ? patch : null, by, sessionText, harnessText,
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(), awaitResult);
        return ToTriageResult(outcome);
    }

    [McpServerTool, Description("Bulk-triage MANY plans in one MCP call: plansJson is a JSON array of {planId, targetStatus, note?, priority?, blocked?, blockedReason?, waitingOn?, summary?, userImpact?, origin?, sessionId?, by?}. Each row is validated and applied like triage_plan: hub-local rows walk the chain immediately; spoke-projected rows validate the reachable path here and enqueue ONE triage command each (enqueue-only, no per-plan wait) — the spoke applies the chain on its next command claim, so one call can reconcile a whole backlog without the 3-5 round trips per plan that individual hops require. blocked is true|false|absent (absent = unchanged); priority is an integer or absent; summary/userImpact/origin are applied as supplied metadata. Top-level sessionId/by/note are defaults; a row may override them. Per-row failures are reported in results[] without aborting the rest; ok is true only when every row was accepted. Returns counts + one result object per row (planId, ok, error, routed, commandId, status).")]
    public static async Task<object> BulkTriagePlans(string plansJson, string sessionId, string by,
        string note, FleetService fleet, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor,
        ISessionStore sessions, JsonElement? harness = null)
    {
        _ = harness;
        var defaultSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, defaultSession);
        var principal = accessor.HttpContext?.GetPrincipal();
        var defaultBy = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(plansJson) ? "[]" : plansJson); }
        catch (JsonException ex) { return new { ok = false, error = $"plansJson is not valid JSON: {ex.Message}" }; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return new { ok = false, error = "plansJson must be a JSON array" };
            var results = new List<object>();
            var accepted = 0;
            var failed = 0;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    failed++;
                    results.Add(new { ok = false, error = "row is not a JSON object" });
                    continue;
                }
                string? Text(string name) =>
                    row.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                JsonElement? Element(string name) =>
                    row.TryGetProperty(name, out var p) ? p : null;
                var planId = Text("planId");
                var target = Text("targetStatus");
                if (string.IsNullOrWhiteSpace(planId) || string.IsNullOrWhiteSpace(target))
                {
                    failed++;
                    results.Add(new { planId, ok = false, error = "planId and targetStatus are required" });
                    continue;
                }
                long? priority = null;
                if (row.TryGetProperty("priority", out var pr) && pr.ValueKind == JsonValueKind.Number
                    && pr.TryGetInt64(out var pv)) priority = pv;
                bool? blockedFlag = ParseTriageBlocked(Element("blocked"), out var blockedError);
                if (blockedError is not null)
                {
                    failed++;
                    results.Add(new { planId, ok = false, error = blockedError });
                    continue;
                }
                var sessionText = string.IsNullOrWhiteSpace(Text("sessionId")) ? defaultSession : Text("sessionId");
                var rowBy = string.IsNullOrWhiteSpace(Text("by")) ? defaultBy : Text("by");
                var rowNote = string.IsNullOrWhiteSpace(Text("note")) ? note : Text("note");
                var patch = TriageMetadataPatch(Text("summary"), Text("userImpact"), Text("origin"));
                var outcome = await fleet.TriagePlanAsync(planId!, target!,
                    priority == long.MinValue ? null : priority, blockedFlag, Text("blockedReason"),
                    Text("waitingOn"), patch.HasAny ? patch : null, rowBy,
                    string.IsNullOrWhiteSpace(sessionText) ? null : sessionText, harnessText,
                    string.IsNullOrWhiteSpace(rowNote) ? null : rowNote.Trim(), awaitResult: false);
                if (outcome.Ok) accepted++; else failed++;
                results.Add(new
                {
                    planId, ok = outcome.Ok, error = outcome.Error, routed = outcome.Routed,
                    commandId = outcome.CommandId, status = outcome.Plan?.Status
                });
            }
            return new
            {
                ok = failed == 0, total = accepted + failed, accepted, failed, results
            };
        }
    }

    [McpServerTool, Description("Claim a plan for implementing (agent-hq-collision-guards): first writer wins. Refused while another session holds a live claim (the error names the holder, the claim time and the release path); your own re-claim refreshes it; a claim older than the TTL (default 30 min, AGENTHQ_CLAIM_TTL_MINUTES) is taken over. worktree/branch default to the plan file's Worktree/Branch header — pass them only to override. The `implement` transition claims through the same rule, so this tool is for claiming before you start or re-claiming with a note. sessionId = the holder of record (pass \"\" to use your authenticated identity); note = \"\" for none. The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. Hub-local plans apply immediately; spoke-projected plans are checked against the projection first — a live foreign claim is refused immediately (ok=false, naming holder, claim time and release path), otherwise the claim routes to the owning spoke and returns routed=true (the spoke still enforces first-writer-wins on a stale-projection race).")]
    public static async Task<object> ClaimPlan(string planId, string sessionId, string worktree,
        string branch, string note, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null)
    {
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId);
        var principal = accessor.HttpContext?.GetPrincipal();
        var holder = string.IsNullOrWhiteSpace(sessionId)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                ? name : "openclaw"
            : sessionId;
        var outcome = await fleet.ClaimPlanAsync(planId, holder,
            string.IsNullOrWhiteSpace(worktree) ? null : worktree.Trim(),
            string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            holder, harnessText);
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

    [McpServerTool, Description("Release a plan claim (agent-hq-collision-guards). The holder always may; anyone may release a claim older than the claim TTL (default 30 min) by passing a note — do that when the holder is clearly gone. sessionId = the releasing session (pass \"\" when releasing a stale claim as an outsider). Refused (ok=false) for a live foreign claim: the error names the holder, claim time and release path. The actor harness is resolved server-side from the authenticated caller (cookie -> human, bearer -> identity harness else username, loopback session -> provider, loopback no session -> local); a client-supplied harness argument is ignored. Hub-local plans apply immediately; spoke-projected plans refuse a live foreign claim immediately at the hub (including an outsider with sessionId=\"\") and otherwise route to the owning spoke (routed=true), which remains the first-writer-wins authority on a stale-projection race. Claims also clear automatically when a plan reaches done or abandoned.")]
    public static async Task<object> ReleasePlan(string planId, string sessionId, string note,
        string by, FleetService fleet,
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null)
    {
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim());
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var outcome = await fleet.ReleasePlanAsync(planId,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(),
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            by, harnessText);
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
        Microsoft.AspNetCore.Http.IHttpContextAccessor accessor, ISessionStore sessions,
        JsonElement? harness = null)
    {
        _ = harness; // deprecated: the server resolves the harness from the authenticated caller
        var harnessText = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim());
        var principal = accessor.HttpContext?.GetPrincipal();
        by = string.IsNullOrWhiteSpace(by)
            ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name) ? name : "openclaw"
            : by;
        var (scope, parseError) = ParseScopeArgument(writeScope);
        if (parseError is not null) return new { ok = false, error = parseError };
        var outcome = await fleet.SetWriteScopeAsync(planId, scope,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(), by, harnessText);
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
        id = p.Id, slug = p.Slug, name = p.Name, title = TitleOf(p), description = p.Description,
        summary = p.Summary ?? "", userImpact = p.UserImpact ?? "", origin = p.Origin ?? "",
        repositoryId = p.RepositoryId,
        filePath = p.FilePath, status = p.Status, priority = p.Priority,
        isBlocked = p.IsBlocked, isBlockedBool = p.IsBlocked, blocked = p.IsBlocked,
        blockedReason = p.BlockedReason, waitingOn = p.WaitingOn,
        landedSha = p.LandedSha, deployedSha = p.DeployedSha, deployRunId = p.DeployRunId,
        verifiedBy = p.VerifiedBy, verifiedAt = p.VerifiedAt, doneAt = p.DoneAt,
        factsBackfilled = p.FactsBackfilled,
        evidenceGaps = GapsOf(p.EvidenceGaps), hasEvidenceGap = p.HasEvidenceGap,
        dependsOn = LinksOf(p.DependsOn), unblocks = LinksOf(p.Unblocks),
        supersedes = LinksOf(p.Supersedes), supersededBy = LinksOf(p.SupersededBy),
        sessionExternalId = p.SessionExternalId, session = p.SessionExternalId,
        implementedBySessionId = p.ImplementedBySessionId, implementedBy = p.ImplementedBySessionId,
        claimedBy = p.ClaimedBy, claimedAt = p.ClaimedAt,
        claimWorktree = p.ClaimWorktree, claimBranch = p.ClaimBranch,
        writeScope = p.WriteScope, clashes = p.Clashes,
        checkedCount = p.Checked, total = p.Total,
        progress = new { checkedCount = p.Checked, total = p.Total },
        version = p.Version, updated = p.Updated, worker = p.Worker,
        derived = ProjectionWire.Derived(p.Derived)
    };

    private static string TitleOf(PlanView p) => string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title;
    private static string TitleOf(AgentHQ.Models.PlanRow p) => string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title!;

    private static object LinksOf(IReadOnlyList<PlanDependencyView>? links) =>
        (links ?? Array.Empty<PlanDependencyView>())
            .Select(d => new { id = d.Id, slug = d.Slug, status = d.Status }).ToList();

    private static object GapsOf(IReadOnlyList<PlanEvidenceGapView>? gaps) =>
        (gaps ?? Array.Empty<PlanEvidenceGapView>())
            .Select(g => new
            {
                kind = g.Kind, reason = g.Reason, detail = g.Detail,
                recordedAt = g.RecordedAt, recordedBy = g.RecordedBy,
                actorHarness = g.ActorHarness
            }).ToList();

    /// <summary>
    /// Boolean filter binding: MCP clients naturally send JSON booleans for flag parameters
    /// (a string-typed parameter fails in the SDK marshaller before the tool runs). Accepts
    /// JSON true/false, the string spellings "true"/"false"/"" (sentinel = off), and
    /// omitted/null (off); anything else is rejected so the tool returns its error object.
    /// </summary>
    /// <summary>Optional metadata string with clear semantics (plan-report-metadata):
    /// omitted/null = not supplied; a JSON string = supplied (empty string trims to null =
    /// clear); any other JSON type is refused.</summary>
    private static bool TryParsePatchString(JsonElement? raw, string field, out (bool Supplied, string? Value) result)
    {
        result = (false, null);
        if (raw is null) return true;
        switch (raw.Value.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                var text = (raw.Value.GetString() ?? "").Trim();
                result = (true, text.Length == 0 ? null : text);
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseLinkArg(JsonElement? raw, out IReadOnlyList<string>? list, out string? error)
    {
        list = null;
        error = null;
        if (raw is null) return true;
        if (raw.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
        if (raw.Value.ValueKind == JsonValueKind.String)
        {
            var (parsed, parseError) = ParseScopeArgument(raw.Value.GetString() ?? "");
            if (parseError is not null) { error = parseError; return false; }
            list = parsed ?? Array.Empty<string>();
            return true;
        }
        if (raw.Value.ValueKind == JsonValueKind.Array)
        {
            var result = new List<string>();
            foreach (var item in raw.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "relationship lists must be a JSON array of strings or a comma-separated list";
                    return false;
                }
                var text = (item.GetString() ?? "").Trim();
                if (text.Length > 0) result.Add(text);
            }
            list = result;
            return true;
        }
        error = "relationship lists must be a JSON array of strings or a comma-separated list";
        return false;
    }

    private static bool TryParseOptionalTime(JsonElement? raw, out DateTimeOffset? value)
    {
        value = null;
        if (raw is null) return true;
        if (raw.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
        if (raw.Value.ValueKind == JsonValueKind.Number && raw.Value.TryGetInt64(out var ms))
        {
            value = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            return true;
        }
        if (raw.Value.ValueKind == JsonValueKind.String)
        {
            var text = (raw.Value.GetString() ?? "").Trim();
            if (text.Length == 0) return true;
            if (long.TryParse(text, out var epoch))
            {
                value = DateTimeOffset.FromUnixTimeMilliseconds(epoch);
                return true;
            }
            if (DateTimeOffset.TryParse(text, out var parsed))
            {
                value = parsed;
                return true;
            }
        }
        return false;
    }

    private static bool TryParseTimeString(string? raw, out DateTimeOffset? value)
    {
        value = null;
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return false;
        if (long.TryParse(text, out var epoch))
        {
            value = DateTimeOffset.FromUnixTimeMilliseconds(epoch);
            return true;
        }
        if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    /// <summary>Optional nullable-string binding for MCP arguments: omitted/null means not
    /// supplied; a JSON string is trimmed (empty becomes null); anything else is refused.</summary>
    private static bool TryParseNullableString(JsonElement? raw, out string? value)
    {
        value = null;
        if (raw is null) return true;
        switch (raw.Value.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                var text = (raw.Value.GetString() ?? "").Trim();
                value = text.Length == 0 ? null : text;
                return true;
            default:
                return false;
        }
    }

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
