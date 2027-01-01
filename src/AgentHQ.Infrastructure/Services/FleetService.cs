using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Services;

/// <summary>One repository as the lens sees it: hub-local rows and spoke-owned claims in one
/// shape. <see cref="Worker"/> is null for hub-local rows and the spoke's name for claims.</summary>
public sealed record RepositoryView(
    string Id, string RootPath, string Provider, string? ExternalId, string PlansDir,
    bool IsDefault, DateTimeOffset FirstSeen, string? Worker, string? RepoName)
{
    public bool IsSpoke => Worker is not null;
}

/// <summary>A plan as the lens sees it — hub rows and spoke projections normalized to the same
/// fields. <see cref="Worker"/> is null for hub-local rows and the spoke's name for projections.
/// Claim + write scope (collision-guards R1/R2) and the computed scope clashes ride the same
/// shape so REST, MCP and the board answer identically.</summary>
public sealed record PlanView(
    string Id, string Slug, string Name, string RepositoryId, string FilePath, string Status,
    long Priority, bool IsBlocked, string? BlockedReason, string? SessionExternalId,
    string? ImplementedBySessionId, long Checked, long Total, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset Updated, DateTimeOffset? FinishedAt, string? Worker,
    string Description = "",
    string? ClaimedBy = null, DateTimeOffset? ClaimedAt = null, string? ClaimWorktree = null,
    string? ClaimBranch = null, IReadOnlyList<string>? WriteScope = null,
    IReadOnlyList<PlanClash>? Clashes = null,
    string Title = "", string Summary = "", string UserImpact = "", string Origin = "",
    string? WaitingOn = null, string? LandedSha = null, string? DeployedSha = null,
    string? DeployRunId = null, string? VerifiedBy = null, DateTimeOffset? VerifiedAt = null,
    DateTimeOffset? DoneAt = null,
    IReadOnlyList<PlanDependencyView>? DependsOn = null, IReadOnlyList<PlanDependencyView>? Unblocks = null,
    IReadOnlyList<PlanDependencyView>? Supersedes = null,
    IReadOnlyList<PlanDependencyView>? SupersededBy = null,
    bool FactsBackfilled = false,
    IReadOnlyList<PlanEvidenceGapView>? EvidenceGaps = null,
    PlanDerivedView? Derived = null)
{
    /// <summary>True when the plan has at least one first-class evidence gap (report-evidence).</summary>
    public bool HasEvidenceGap => EvidenceGaps is { Count: > 0 };
}

/// <summary>One overlapping pair from this plan's declared write scope: the other plan and the
/// paths both declared. Advisory — never blocks a transition or a claim.</summary>
public sealed record PlanClash(string PlanId, string Slug, IReadOnlyList<string> Paths);

public sealed record PlanDependencyView(string Id, string Slug, string Status);

/// <summary>A first-class evidence gap as surfaced on plan reads and the digest
/// (report-evidence): deterministic detection at done time (write-up capture unreachable or
/// missing).</summary>
public sealed record PlanEvidenceGapView(
    string Kind, string Reason, string? Detail, DateTimeOffset RecordedAt,
    string? RecordedBy, string ActorHarness);

public sealed record PlanHistoryView(
    string? FromStatus, string ToStatus, string ActorType, string? ActorSessionId,
    string ActorHarness, string? Command, string? GitHead, string? Note, bool SeparationOfDutiesWarning,
    bool ViaShortcut, long At);

public sealed record PlanDetailView(
    PlanView Plan, string? Content, string? ContentError, bool FileMissing,
    IReadOnlyList<PlanDependencyView> Dependencies, IReadOnlyList<PlanHistoryView> History);

public sealed record LessonView(
    string RepositoryId, string EntryId, string Title, string? Category,
    string? SourcePlanId, string ContentHash, long FirstSeenAt);

/// <summary>A repository claim declared by a spoke (worker_repos): the spoke name, its own
/// repository directory name (the routing key), and the spoke-side root path.</summary>
public sealed record SpokeRepoClaim(string WorkerId, string WorkerName, string RepoName, string RootPath)
{
    /// <summary>The repository id the spoke's plans carry (`-home-andy-projects-nastv`).</summary>
    public string RepoId => string.IsNullOrWhiteSpace(RootPath) ? RepoName : PlanSlug.ForRootPath(RootPath);
}

/// <summary>
/// The hub-side lens: one read over hub-local repositories/plans and the spokes' replicated
/// projections (worker_repos / worker_plans / worker_history / worker_lessons). The web UI
/// already joins both stores; REST and the MCP façade must agree with it, not stay blind to
/// the fleet. Also owns repo resolution and the downward route for spoke-owned repos/plans so
/// submit_plan and update_plan_status work for real projects living on a spoke.
/// </summary>
public sealed class FleetService
{
    private readonly IRepositoryStore _repos;
    private readonly IPlanStore _plans;
    private readonly IWorkerStore _workers;
    private readonly PlanService _planService;
    private readonly CommandQueueService _queue;
    private readonly TimeSpan _claimTtl;
    /// <summary>How long a routed plan mutation waits for the spoke's command result before
    /// falling back to the fire-and-forget 202. A spoke that refuses the command (state
    /// machine, done gate) posts the error back within seconds when the SSE down-link is
    /// healthy; the fallback path can take up to a heartbeat, which is why the wait is
    /// bounded, never unbounded.</summary>
    public TimeSpan RoutedResultWait { get; set; } = TimeSpan.FromSeconds(90);
    /// <summary>Hub-read clock for projection aging/comparison. Defaults to wall clock; tests
    /// may pin it to exercise exact 10-minute/15-minute/24-hour boundaries. Stored-status
    /// predicates and clash TTL keep their own wall-clock behavior.</summary>
    public Func<DateTimeOffset> ProjectionNow { get; set; } = () => DateTimeOffset.UtcNow;
    private readonly Serilog.ILogger _log;

    public FleetService(IRepositoryStore repos, IPlanStore plans, IWorkerStore workers,
        PlanService planService, CommandQueueService queue, TimeSpan? claimTtl = null,
        Serilog.ILogger? logger = null)
    {
        _repos = repos;
        _plans = plans;
        _workers = workers;
        _planService = planService;
        _queue = queue;
        _claimTtl = claimTtl ?? planService.ClaimTtl;
        _log = (logger ?? Serilog.Log.ForContext<FleetService>()).ForContext("Subsystem", "plans");
    }

    // ---- repository claims ----

    /// <summary>Every repository claim across spokes, with the spoke's name attached.</summary>
    public async Task<IReadOnlyList<SpokeRepoClaim>> ClaimsAsync()
    {
        var workers = await _workers.ListAsync();
        var names = workers.ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);
        var claims = new List<SpokeRepoClaim>();
        foreach (var w in workers)
        {
            foreach (var r in await _workers.ListReposAsync(w.Id))
                claims.Add(new SpokeRepoClaim(w.Id, names.GetValueOrDefault(w.Id, ""), r.RepoName, r.RootPath));
        }
        return claims;
    }

    private static bool ClaimMatches(SpokeRepoClaim claim, string repoRef) =>
        string.Equals(claim.RepoName, repoRef, StringComparison.Ordinal)
        || string.Equals(claim.RepoId, repoRef, StringComparison.Ordinal)
        || string.Equals(claim.RootPath, repoRef, StringComparison.Ordinal)
        || (Path.IsPathRooted(repoRef)
            && string.Equals(claim.RepoId, PlanSlug.ForRootPath(repoRef), StringComparison.Ordinal));

    // ---- merged reads ----

    public async Task<IReadOnlyList<RepositoryView>> ListRepositoriesAsync()
    {
        var hub = (await _repos.ListAsync()).Select(r => new RepositoryView(
            r.Id, r.RootPath, r.Provider, r.ExternalId, r.PlansDir, r.IsDefaultBool, r.FirstSeen,
            Worker: null, RepoName: null)).ToList();
        var seen = hub.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var claim in await ClaimsAsync())
        {
            if (!seen.Add(claim.RepoId)) continue;
            hub.Add(new RepositoryView(claim.RepoId, claim.RootPath, "zcode", null, "docs/plans",
                false, DateTimeOffset.UnixEpoch, claim.WorkerName, claim.RepoName));
        }
        return hub;
    }

    /// <summary>Resolves a repository reference (hub id, hub root path, spoke repo name, spoke
    /// repo id, or spoke root path) to its lens view; null when no hub row or spoke claim
    /// matches. Hub-local rows win when both exist.</summary>
    public async Task<RepositoryView?> ResolveRepositoryAsync(string repoRef)
    {
        if (string.IsNullOrWhiteSpace(repoRef)) return null;
        var hub = await _repos.GetAsync(repoRef);
        if (hub is not null)
            return new RepositoryView(hub.Id, hub.RootPath, hub.Provider, hub.ExternalId,
                hub.PlansDir, hub.IsDefaultBool, hub.FirstSeen, Worker: null, RepoName: null);
        var claim = (await ClaimsAsync()).FirstOrDefault(c => ClaimMatches(c, repoRef));
        return claim is null
            ? null
            : new RepositoryView(claim.RepoId, claim.RootPath, "zcode", null, "docs/plans",
                false, DateTimeOffset.UnixEpoch, claim.WorkerName, claim.RepoName);
    }

    public async Task<IReadOnlyList<PlanView>> ListPlansAsync(
        string? repo = null, string? status = null, bool? ready = null,
        bool? blocked = null, bool? now = null, bool? includeClaimed = null)
    {
        if (repo is not null && repo.Length == 0) repo = null;
        if (status is not null && status.Length == 0) status = null;

        // Hub-local rows: resolve a root path/name to its repository id when possible, then
        // let the store apply its own filters (ready and now included).
        var hubRepo = repo is null ? null : await _repos.GetAsync(repo);
        var hubFilter = repo is null ? null : hubRepo?.Id ?? repo;
        var hubRows = await _plans.ListAsync(hubFilter, status, ready, blocked, now);

        var claims = await ClaimsAsync();
        var workerRows = await _workers.ListAsync();
        var workers = workerRows.ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);
        var projections = await _workers.ListPlansAsync();
        var repoRows = await _repos.ListAsync();
        var projectionContext = new HubProjectionContext(repoRows, workerRows, claims, projections,
            ProjectionNow());
        var nowAt = DateTimeOffset.UtcNow;

        // Build the FULL view set first: the scope-clash matrix (collision-guards R2) is
        // advisory output for every plan, so a filtered list still names a partner that the
        // filter excluded. One computation site — the board reads the same field.
        // Derived overlay is computed before attachments/filters and uses the independent
        // projection set (including spoke rows hidden by hub-id dedupe).
        var all = hubRows.Select(p =>
        {
            var v = ToView(p);
            return v with { Derived = HubProjectionRead.ForHubRow(v, projectionContext) };
        }).ToList();
        var hubIds = all.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var p in projections)
        {
            if (hubIds.Contains(p.Id)) continue;
            var v = ToView(p, workers.GetValueOrDefault(p.WorkerId, ""));
            all.Add(v with { Derived = HubProjectionRead.ForSpokeRow(v, p, projectionContext) });
        }
        all = (await AttachRelationsAsync(all)).ToList();
        all = (await AttachEvidenceGapsAsync(all)).ToList();
        IReadOnlyList<PlanView> enriched = AttachClashes(all, nowAt);

        // Filters apply to the enriched views. The ready queue excludes plans a live claim
        // holds (collision-guards R1) unless the caller asked to include claimed rows.
        var views = new List<PlanView>();
        foreach (var v in enriched)
        {
            if (hubIds.Contains(v.Id))
            {
                // Hub rows: the store already applied repo/status/blocked/ready/now.
                if (ready == true && includeClaimed != true
                    && PlanClaim.IsLive(v.ClaimedBy, v.ClaimedAt, nowAt, _claimTtl)) continue;
                views.Add(v);
                continue;
            }
            var projection = projections.FirstOrDefault(p => p.Id == v.Id);
            if (projection is null) continue;
            if (repo is not null && !SpokePlanMatchesRepo(projection, repo, claims)) continue;
            if (status is not null && !string.Equals(v.Status, status, StringComparison.Ordinal)) continue;
            if (blocked is not null && v.IsBlocked != blocked.Value) continue;
            if (ready == true && (v.Status != PlanStatusCodes.FromCode("in_review").Code() || v.IsBlocked)) continue;
            if (ready == true && includeClaimed != true
                && PlanClaim.IsLive(v.ClaimedBy, v.ClaimedAt, nowAt, _claimTtl)) continue;
            if (now == true && !PlanNow.IsNow(v.Status, v.IsBlocked, v.Updated, nowAt)) continue;
            views.Add(v);
        }
        return views.OrderByDescending(v => v.Priority).ThenByDescending(v => v.Updated).ToList();
    }

    /// <summary>Attaches the per-plan clash lists computed over the full view set (advisory,
    /// never blocking). Every plan with an overlapping partner gets
    /// <c>clashes: [{planId, slug, paths}]</c>; a plan with none stays null (omitted on the wire).</summary>
    private IReadOnlyList<PlanView> AttachClashes(IReadOnlyList<PlanView> views, DateTimeOffset now)
    {
        var matrix = WriteScope.FindClashes(
            views.Select(v => (v.Id, v.Slug, v.Status, v.ClaimedBy,
                v.ClaimedAt is { } at ? at.ToUnixTimeMilliseconds() : (long?)null,
                (IReadOnlyList<string>)(v.WriteScope ?? Array.Empty<string>()))),
            now, _claimTtl);
        if (matrix.Count == 0) return views;
        var byPlan = new Dictionary<string, List<PlanClash>>(StringComparer.Ordinal);
        foreach (var clash in matrix)
        {
            if (!byPlan.TryGetValue(clash.PlanId, out var mine)) byPlan[clash.PlanId] = mine = [];
            mine.Add(new PlanClash(clash.OtherPlanId, clash.OtherPlanSlug, clash.Paths));
            if (!byPlan.TryGetValue(clash.OtherPlanId, out var theirs)) byPlan[clash.OtherPlanId] = theirs = [];
            theirs.Add(new PlanClash(clash.PlanId, clash.PlanSlug, clash.Paths));
        }
        return views.Select(v => byPlan.TryGetValue(v.Id, out var clashes)
            ? v with { Clashes = clashes.OrderBy(c => c.Slug, StringComparer.Ordinal).ToList() }
            : v).ToList();
    }

    private static bool SpokePlanMatchesRepo(WorkerPlanRow p, string repoRef,
        IReadOnlyList<SpokeRepoClaim> claims)
    {
        if (string.Equals(p.RepositoryId, repoRef, StringComparison.Ordinal)) return true;
        if (Path.IsPathRooted(repoRef)
            && string.Equals(p.RepositoryId, PlanSlug.ForRootPath(repoRef), StringComparison.Ordinal))
            return true;
        // Match the plan against the SPECIFIC claim named by repoRef — never "the worker has
        // a claim matching repoRef" (that would return every repository's plans on the spoke).
        return claims.Where(c => c.WorkerId == p.WorkerId && ClaimMatches(c, repoRef))
            .Any(c => string.Equals(p.RepositoryId, c.RepoId, StringComparison.Ordinal)
                || p.RepositoryId.EndsWith("-" + c.RepoName, StringComparison.Ordinal));
    }

    /// <summary>One plan's detail from either store: hub file-backed rows (with content,
    /// history, dependencies) or a spoke projection (content + history + relationship lists
    /// from the snapshot; <see cref="PlanDetailView.Dependencies"/> mirrors the projected
    /// dependsOn so both the REST alias and MCP read_plan agree). The detail carries the
    /// plan's scope clashes computed against the whole fleet (same matrix the list applies).</summary>
    public async Task<PlanDetailView?> GetPlanAsync(string id)
    {
        var hubRow = await _plans.GetAsync(id);
        if (hubRow is not null)
        {
            var content = await _planService.TryReadContentAsync(hubRow);
            var history = (await _plans.HistoryAsync(id)).Select(h => new PlanHistoryView(
                h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId,
                string.IsNullOrWhiteSpace(h.ActorHarness) ? "unknown" : h.ActorHarness,
                h.Command, h.GitHead, h.Note, h.SodWarning, h.ViaShortcutBool, h.At)).ToList();
            var deps = (await _plans.DependenciesAsync(id))
                .Select(d => new PlanDependencyView(d.Id, d.Slug, d.Status)).ToList();
            var view = ToView(hubRow);
            var gaps = (await _plans.EvidenceGapsAsync(id)).Select(ToEvidenceGapView).ToList();
            view = view with
            {
                DependsOn = deps,
                Unblocks = (await _plans.DependentsAsync(id)).Select(ToLink).ToList(),
                Supersedes = (await _plans.SupersessionsAsync(id)).Select(ToLink).ToList(),
                SupersededBy = (await _plans.SupersededByAsync(id)).Select(ToLink).ToList(),
                EvidenceGaps = gaps.Count == 0 ? null : gaps,
                Clashes = await ClashesForPlanAsync(view)
            };
            var hubProjectionContext = await LoadProjectionContextAsync();
            view = view with { Derived = HubProjectionRead.ForHubRow(view, hubProjectionContext) };
            return new PlanDetailView(view,
                content.IsFound ? content.Markdown : null,
                content.IsFound ? null : content.Detail,
                !content.IsFound, deps, history);
        }

        var allProjections = await _workers.ListPlansAsync();
        var projection = allProjections.FirstOrDefault(p => p.Id == id);
        if (projection is null) return null;
        var workerRows = await _workers.ListAsync();
        var workerName = workerRows.FirstOrDefault(w => w.Id == projection.WorkerId)?.Name ?? "";
        var projectionContext = new HubProjectionContext(await _repos.ListAsync(), workerRows,
            await ClaimsAsync(), allProjections, ProjectionNow());
        var spokeHistory = (await _workers.ListHistoryAsync(projection.WorkerId))
            .Where(h => h.PlanId == id)
            .Select(h => new PlanHistoryView(
                h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId,
                string.IsNullOrWhiteSpace(h.ActorHarness) ? "unknown" : h.ActorHarness,
                h.Command, h.GitHead, h.Note, h.SeparationOfDutiesWarning != 0, h.ViaShortcut != 0, h.At)).ToList();
        var spokeView = ToView(projection, workerName);
        spokeView = spokeView with
        {
            Derived = HubProjectionRead.ForSpokeRow(spokeView, projection, projectionContext),
            Clashes = await ClashesForPlanAsync(spokeView)
        };
        var spokeDeps = spokeView.DependsOn ?? Array.Empty<PlanDependencyView>();
        return new PlanDetailView(spokeView, projection.Markdown, null,
            false, spokeDeps, spokeHistory);
    }

    private async Task<HubProjectionContext> LoadProjectionContextAsync()
    {
        var repoRows = await _repos.ListAsync();
        var workerRows = await _workers.ListAsync();
        var claims = await ClaimsAsync();
        var projections = await _workers.ListPlansAsync();
        return new HubProjectionContext(repoRows, workerRows, claims, projections, ProjectionNow());
    }

    /// <summary>The clash entries for ONE plan, computed over the full fleet set — the drawer
    /// and read_plan read this, so a single-plan payload agrees with the list payload.</summary>
    private async Task<IReadOnlyList<PlanClash>?> ClashesForPlanAsync(PlanView view)
    {
        var all = new List<PlanView> { view };
        foreach (var p in await _plans.ListAsync())
            if (p.Id != view.Id) all.Add(ToView(p));
        foreach (var p in await _workers.ListPlansAsync())
            if (p.Id != view.Id) all.Add(ToView(p, ""));
        var now = DateTimeOffset.UtcNow;
        var matrix = WriteScope.FindClashes(
            all.Select(v => (v.Id, v.Slug, v.Status, v.ClaimedBy,
                v.ClaimedAt is { } at ? at.ToUnixTimeMilliseconds() : (long?)null,
                (IReadOnlyList<string>)(v.WriteScope ?? Array.Empty<string>()))),
            now, _claimTtl);
        var mine = matrix
            .Where(c => c.PlanId == view.Id || c.OtherPlanId == view.Id)
            .Select(c => c.PlanId == view.Id
                ? new PlanClash(c.OtherPlanId, c.OtherPlanSlug, c.Paths)
                : new PlanClash(c.PlanId, c.PlanSlug, c.Paths))
            .OrderBy(c => c.Slug, StringComparer.Ordinal)
            .ToList();
        return mine.Count == 0 ? null : mine;
    }

    /// <summary>Parsed lessons for a repository: hub-local rows, or the owning spoke's
    /// projection filtered to that repository. Pre-attribution snapshots (rows with an empty
    /// repository id) fall back to the worker's whole lesson set.</summary>
    public async Task<IReadOnlyList<LessonView>> ListLessonsAsync(string repoRef)
    {
        if (string.IsNullOrWhiteSpace(repoRef)) return Array.Empty<LessonView>();
        var hub = await _repos.GetAsync(repoRef);
        if (hub is not null)
            return (await _plans.LessonsAsync(hub.Id)).Select(ToView).ToList();
        var claim = (await ClaimsAsync()).FirstOrDefault(c => ClaimMatches(c, repoRef));
        if (claim is null) return Array.Empty<LessonView>();
        var all = await _workers.ListLessonsAsync(claim.WorkerId);
        var attributed = all.Where(l => !string.IsNullOrWhiteSpace(l.RepositoryId)).ToList();
        var mine = attributed.Count > 0
            ? attributed.Where(l => string.Equals(l.RepositoryId, claim.RepoId, StringComparison.Ordinal)
                || l.RepositoryId.EndsWith("-" + claim.RepoName, StringComparison.Ordinal))
            : all;
        return mine.Select(l => ToView(l, claim.RepoId)).ToList();
    }

    // ---- downward routing ----

    /// <summary>Enqueues a markdown submit to the spoke that owns <paramref name="claim"/>:
    /// the spoke writes the plan file and registers it (the tree lives there).</summary>
    public Task<string> RouteSubmitAsync(SpokeRepoClaim claim, string name, string markdown,
        string? slug, string actor, string? description = null,
        IReadOnlyList<string>? writeScope = null) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                submit = true, repoName = claim.RepoName, name, slug, markdown,
                description, writeScope, actor, actorType = "submittal"
            }, Dtos.Json));

    /// <summary>Enqueues a `/plan` command to a spoke-owned repository, preserving the
    /// original actor so the spoke's history names who acted.</summary>
    public Task<string> RoutePlanCommandAsync(SpokeRepoClaim claim, string slug, string command,
        string? note, string actor, string actorType, string? harness = null, string? sessionId = null)
    {
        var prompt = $"/plan {command} {slug}{(string.IsNullOrWhiteSpace(note) ? "" : " " + note)}";
        return _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt, repoName = claim.RepoName, slug, actor, actorType, harness, sessionId,
                // Explicit note so the spoke does not lose it to the /plan parser for commands
                // whose prompt vocabulary has no reason tail (start/review/implement/...).
                note = string.IsNullOrWhiteSpace(note) ? null : note
            }, Dtos.Json));
    }

    /// <summary>Routes a `/plan` command AND surfaces the spoke's result (hq-close-stall):
    /// the fire-and-forget 202 hid spoke-side refusals — the state machine or the done gate
    /// rejecting a routed verified→done landed only in worker_commands.result_error while the
    /// caller polled for a status change that never came. Returns the spoke's refusal as a
    /// 422, the applied result as routed=true, or the legacy 202 past
    /// <see cref="RoutedResultWait"/>.</summary>
    public async Task<PlanMutationOutcome> RoutePlanCommandSurfacedAsync(SpokeRepoClaim claim,
        WorkerPlanRow projection, string command, string? note, string actor, string actorType,
        string? harness = null, string? sessionId = null)
    {
        var commandId = await RoutePlanCommandAsync(claim, projection.Slug, command, note,
            actor, actorType, harness, sessionId);
        return await RoutedOutcomeAsync(commandId, projection.WorkerId);
    }

    /// <summary>Enqueues a metadata update (priority / implementing-session link) to a
    /// spoke-owned plan; the spoke applies it to its own row and the next snapshot refreshes
    /// the projection.</summary>
    public Task<string> RouteMetaAsync(SpokeRepoClaim claim, string slug, long? priority,
        string? sessionId, string actor, string actorType) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                meta = true, repoName = claim.RepoName, slug, priority, sessionId, actor, actorType
            }, Dtos.Json));

    /// <summary>Enqueues an archived-plan close to the spoke that owns the tree and the row.</summary>
    public Task<string> RouteCloseArchivedAsync(SpokeRepoClaim claim, string slug, string? archivedPath,
        string? note, string actor, string actorType, string? sessionId,
        PlanOutcomeFacts? outcome = null, string? harness = null) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", closeArchived = true, repoName = claim.RepoName, slug,
                archivedPath, note, actor, actorType, sessionId, harness, facts = outcome
            }, Dtos.Json));

    /// <summary>Enqueues a duplicate-holder retire to the spoke that owns the row.</summary>
    public Task<string> RouteRetireDuplicateAsync(SpokeRepoClaim claim, string holderSlug,
        string? canonicalSlug, string? note, string actor, string actorType, string? sessionId) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", retireDuplicate = true, repoName = claim.RepoName,
                slug = holderSlug, canonicalSlug, note, actor, actorType, sessionId
            }, Dtos.Json));

    /// <summary>Enqueues an audited abandoned-plan restore to the spoke that owns the row.</summary>
    public Task<string> RouteRestoreAbandonedAsync(SpokeRepoClaim claim, string slug,
        string targetStatus, string? note, string actor, string actorType, string? sessionId,
        string? harness = null) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", restore = true, restoreStatus = targetStatus, repoName = claim.RepoName,
                slug, note, actor, actorType, sessionId, harness
            }, Dtos.Json));

    /// <summary>Enqueues an implement claim to the spoke that owns the row (collision-guards
    /// R1): the spoke's row is the truth, and the claim's first-writer-wins rule runs there.</summary>
    public Task<string> RouteClaimAsync(SpokeRepoClaim claim, string slug, string holder,
        string? worktree, string? branch, string? note, string actor, string actorType,
        string? harness = null) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", claim = true, repoName = claim.RepoName, slug, holder,
                worktree, branch, note, actor, actorType, harness
            }, Dtos.Json));

    /// <summary>Enqueues a claim release to the spoke that owns the row.</summary>
    public Task<string> RouteReleaseAsync(SpokeRepoClaim claim, string slug, string? sessionId,
        string? note, string actor, string actorType, string? harness = null) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", release = true, repoName = claim.RepoName, slug,
                sessionId, note, actor, actorType, harness
            }, Dtos.Json));

    /// <summary>Enqueues a write-scope replacement to the spoke that owns the row
    /// (collision-guards R2). An empty list clears the scope.</summary>
    public Task<string> RouteSetWriteScopeAsync(SpokeRepoClaim claim, string slug,
        IReadOnlyList<string>? writeScope, string? sessionId, string actor, string actorType,
        string? harness = null) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", setWriteScope = true, repoName = claim.RepoName, slug,
                writeScope, sessionId, actor, actorType, harness
            }, Dtos.Json));

    /// <summary>Enqueues a metadata patch to the spoke that owns the plan (plan-report-metadata
    /// R2/R3): the spoke validates/applies to its own row; the next snapshot refreshes the
    /// projection, including resolved relationships.</summary>
    public Task<string> RouteMetadataAsync(SpokeRepoClaim claim, string slug, PlanMetadataPatch patch,
        string actor, string actorType, string? sessionId, string? harness, string? note) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", metadata = true, repoName = claim.RepoName, slug, patch,
                actor, actorType, sessionId, harness, note
            }, Dtos.Json));

    /// <summary>Enqueues an outcome record/transition to the owning spoke.</summary>
    public Task<string> RouteOutcomeAsync(SpokeRepoClaim claim, string slug, string? targetStatus,
        PlanOutcomeFacts facts, string actor, string actorType, string? sessionId, string? harness,
        string? note) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", outcome = true, repoName = claim.RepoName, slug, targetStatus,
                facts, actor, actorType, sessionId, harness, note
            }, Dtos.Json));

    /// <summary>Enqueues a blocked-flag change (with waitingOn) to the owning spoke.</summary>
    public Task<string> RouteBlockedAsync(SpokeRepoClaim claim, string slug, bool blocked,
        string? reason, string? waitingOn, string actor, string actorType, string? sessionId,
        string? harness, string? note) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", setBlocked = true, repoName = claim.RepoName, slug, blocked,
                reason, waitingOn, actor, actorType, sessionId, harness, note
            }, Dtos.Json));

    /// <summary>REST + MCP metadata setter (plan-report-metadata R2/R3): hub-local applies
    /// immediately; a spoke-projected plan routes the patch to the owning spoke. Scalar
    /// validation (length limits / waitingOn vocabulary) runs here BEFORE routing so an
    /// over-long or invalid patch is refused synchronously instead of being accepted at the
    /// door and failing later on the spoke.</summary>
    public async Task<PlanMutationOutcome> SetPlanMetadataAsync(string planId, PlanMetadataPatch patch,
        string actorType, string? actorSessionId, string? harness, string? note)
    {
        if (!patch.HasAny)
            return new(false, 422, "no metadata fields supplied", false, null, null, null, []);
        try
        {
            if (patch.HasTitle) patch.Title = PlanMetadataValidation.ValidateTitle(patch.Title);
            if (patch.HasSummary) patch.Summary = PlanMetadataValidation.ValidateSummary(patch.Summary);
            if (patch.HasUserImpact) patch.UserImpact = PlanMetadataValidation.ValidateUserImpact(patch.UserImpact);
            if (patch.HasOrigin) patch.Origin = PlanMetadataValidation.ValidateOrigin(patch.Origin);
            if (patch.HasWaitingOn) patch.WaitingOn = PlanWaitingOn.Normalize(patch.WaitingOn);
        }
        catch (ArgumentException ex)
        {
            return new(false, 422, ex.Message, false, null, null, null, []);
        }
        return await ApplyOrRouteAsync(planId,
            plan => _planService.SetMetadataAsync(plan, patch, actorType, actorSessionId, harness, note),
            _ => null,
            (claim, projection) => RouteMetadataAsync(claim, projection.Slug, patch,
                actorSessionId ?? actorType, actorType, actorSessionId, harness, note));
    }

    /// <summary>REST + MCP outcome recorder (plan-report-metadata R5): optionally transitions
    /// the plan (same state machine) while recording supplied done-state facts; a projection
    /// routes to the owning spoke.</summary>
    public async Task<PlanMutationOutcome> RecordPlanOutcomeAsync(string planId, string? targetStatus,
        PlanOutcomeFacts facts, string actorType, string? actorSessionId, string? harness, string? note)
    {
        var hub = await _plans.GetAsync(planId);
        if (hub is not null)
        {
            TransitionOutcome outcome;
            if (!string.IsNullOrWhiteSpace(targetStatus))
            {
                PlanStatus to;
                try { to = PlanStatusCodes.FromCode(targetStatus.Trim()); }
                catch (ArgumentException) { return new(false, 422, $"unknown status '{targetStatus}'", false, null, null, hub, []); }
                outcome = await _planService.ApplyManualTransitionAsync(hub, to, actorType,
                    actorSessionId, null, note, harness: harness, outcome: facts);
            }
            else
            {
                outcome = await _planService.RecordOutcomeAsync(hub, facts, actorType,
                    actorSessionId, harness, note);
            }
            return outcome.Ok
                ? new(true, 200, null, false, null, null, outcome.Plan, outcome.Warnings)
                : new(false, 422, outcome.Error, false, null, null, outcome.Plan, outcome.Warnings);
        }
        var projection = await GetProjectionAsync(planId);
        if (projection is null)
            return new(false, 404, "not found", false, null, null, null, []);
        var claim = await FindClaimAsync(projection.WorkerId, projection.RepositoryId);
        if (claim is null)
            return new(false, 422, $"repository for plan '{projection.Slug}' is not claimed by a spoke",
                false, null, null, null, []);
        var commandId = await RouteOutcomeAsync(claim, projection.Slug,
            string.IsNullOrWhiteSpace(targetStatus) ? null : targetStatus.Trim(), facts,
            actorSessionId ?? actorType, actorType, actorSessionId, harness, note);
        return await RoutedOutcomeAsync(commandId, projection.WorkerId);
    }

    /// <summary>REST + MCP blocked-set path (plan-report-metadata R4): hub-local applies
    /// immediately; a projection routes to the owning spoke. waitingOn is validated here so an
    /// invalid value is a synchronous clear error on BOTH the block and unblock paths (it used
    /// to be silently ignored on unblock); unblocking always clears it.</summary>
    public async Task<PlanMutationOutcome> SetPlanBlockedAsync(string planId, bool blocked, string? reason,
        string? waitingOn, string actorType, string? actorSessionId, string? harness, string? note)
    {
        string? normalizedWaitingOn;
        try { normalizedWaitingOn = PlanWaitingOn.Normalize(waitingOn); }
        catch (ArgumentException ex)
        {
            return new(false, 422, ex.Message, false, null, null, null, []);
        }
        if (!blocked) normalizedWaitingOn = null;
        return await ApplyOrRouteAsync(planId,
            plan => _planService.SetBlockedAsync(plan, blocked, reason, normalizedWaitingOn, actorType,
                actorSessionId, harness, note),
            _ => null,
            (claim, projection) => RouteBlockedAsync(claim, projection.Slug, blocked, reason,
                normalizedWaitingOn, actorSessionId ?? actorType, actorType, actorSessionId, harness, note));
    }

    /// <summary>REST + MCP close of an archived plan: hub-local applies immediately;
    /// a spoke-owned plan is queued to the owning spoke.</summary>
    public sealed record CloseArchivedOutcome(
        bool Ok, int StatusCode, string? Error, bool Routed, string? WorkerId, string? CommandId,
        PlanRow? Plan, IReadOnlyList<string> Warnings);

    public async Task<CloseArchivedOutcome> CloseArchivedAsync(string planId, string? archivedPath,
        string actorType, string? actorSessionId, string? note,
        PlanOutcomeFacts? facts = null, string? harness = null)
    {
        var hub = await _plans.GetAsync(planId);
        if (hub is not null)
        {
            var outcome = await _planService.CloseArchivedAsync(hub, archivedPath, actorType,
                actorSessionId, note, facts, harness);
            return outcome.Ok
                ? new(true, 200, null, false, null, null, outcome.Plan, outcome.Warnings)
                : new(false, 422, outcome.Error, false, null, null, outcome.Plan, outcome.Warnings);
        }

        var projection = await GetProjectionAsync(planId);
        if (projection is null)
            return new(false, 404, "not found", false, null, null, null, []);
        var claim = await FindClaimAsync(projection.WorkerId, projection.RepositoryId);
        if (claim is null)
            return new(false, 422,
                $"repository for plan '{projection.Slug}' is not claimed by a spoke",
                false, null, null, null, []);
        var commandId = await RouteCloseArchivedAsync(claim, projection.Slug, archivedPath, note,
            actorSessionId ?? actorType, actorType, actorSessionId, facts, harness);
        return ToCloseArchived(await RoutedOutcomeAsync(commandId, projection.WorkerId));
    }

    /// <summary>CloseArchivedOutcome and PlanMutationOutcome carry the same fields; this adapts
    /// the shared routed-result result to the close shape.</summary>
    private static CloseArchivedOutcome ToCloseArchived(PlanMutationOutcome o) =>
        new(o.Ok, o.StatusCode, o.Error, o.Routed, o.WorkerId, o.CommandId, o.Plan, o.Warnings);

    /// <summary>REST + MCP retire of a watcher-created duplicate holder: hub-local applies
    /// immediately; a spoke-owned plan is queued to the owning spoke.</summary>
    public async Task<CloseArchivedOutcome> RetireDuplicateHolderAsync(string holderPlanId,
        string? canonicalPlanId, string actorType, string? note)
    {
        var hub = await _plans.GetAsync(holderPlanId);
        if (hub is not null)
        {
            var outcome = await _planService.RetireDuplicateHolderAsync(hub, canonicalPlanId, actorType);
            return outcome.Ok
                ? new(true, 200, null, false, null, null, outcome.Plan, outcome.Warnings)
                : new(false, 422, outcome.Error, false, null, null, outcome.Plan, outcome.Warnings);
        }

        var projection = await GetProjectionAsync(holderPlanId);
        if (projection is null)
            return new(false, 404, "not found", false, null, null, null, []);
        var claim = await FindClaimAsync(projection.WorkerId, projection.RepositoryId);
        if (claim is null)
            return new(false, 422,
                $"repository for plan '{projection.Slug}' is not claimed by a spoke",
                false, null, null, null, []);

        string? canonicalSlug = null;
        if (!string.IsNullOrWhiteSpace(canonicalPlanId))
        {
            var canonicalHub = await _plans.GetAsync(canonicalPlanId.Trim());
            var canonicalProj = canonicalHub is null ? await GetProjectionAsync(canonicalPlanId.Trim()) : null;
            canonicalSlug = canonicalHub?.Slug ?? canonicalProj?.Slug;
            if (canonicalSlug is null)
                return new(false, 422, $"canonical plan {canonicalPlanId} not found",
                    false, null, null, null, []);
        }
        else
        {
            canonicalSlug = DuplicatePlanHolder.CanonicalSlugOf(projection.Slug);
        }

        var commandId = await RouteRetireDuplicateAsync(claim, projection.Slug, canonicalSlug, note,
            actorType, actorType, null);
        return ToCloseArchived(await RoutedOutcomeAsync(commandId, projection.WorkerId));
    }

    /// <summary>
    /// Audited restore of an accidentally abandoned plan (the explicit repair path): hub-local
    /// applies immediately; a spoke-owned row is validated against the projection and queued
    /// to the owning spoke. Restore is NOT a lifecycle edge and never reaches done.
    /// </summary>
    public async Task<PlanMutationOutcome> RestoreAbandonedAsync(string planId, PlanStatus target,
        string actorType, string? actorSessionId, string? note, string? harness = null)
    {
        var hub = await _plans.GetAsync(planId);
        if (hub is not null)
        {
            var outcome = await _planService.RestoreAbandonedAsync(hub, target, actorType,
                actorSessionId, note, harness);
            return outcome.Ok
                ? new(true, 200, null, false, null, null, outcome.Plan, outcome.Warnings)
                : new(false, 422, outcome.Error, false, null, null, outcome.Plan, outcome.Warnings);
        }

        var projection = await GetProjectionAsync(planId);
        if (projection is null)
            return new(false, 404, "not found", false, null, null, null, []);
        if (string.IsNullOrWhiteSpace(actorType))
            return new(false, 422, "restore_plan requires an actor", false, null, null, null, []);
        if (string.IsNullOrWhiteSpace(note))
            return new(false, 422, "restore_plan requires a reason", false, null, null, null, []);
        if (!PlanStatusCodes.AllCodes.Contains(projection.Status))
            return new(false, 422, $"plan has unknown status '{projection.Status}'",
                false, null, null, null, []);
        var from = PlanStatusCodes.FromCode(projection.Status);
        if (from != PlanStatus.Abandoned)
            return new(false, 422,
                $"plan is {projection.Status}; restore_plan only revives an abandoned plan",
                false, null, null, null, []);
        if (!PlanStateMachine.IsRestorableTarget(target))
            return new(false, 422,
                $"restore_plan cannot restore to '{target.Code()}'; allowed targets: " +
                string.Join(", ", PlanStateMachine.RestorableTargets.Select(t => t.Code())),
                false, null, null, null, []);

        var claim = await FindClaimAsync(projection.WorkerId, projection.RepositoryId);
        if (claim is null)
            return new(false, 422,
                $"repository for plan '{projection.Slug}' is not claimed by a spoke",
                false, null, null, null, []);
        var commandId = await RouteRestoreAbandonedAsync(claim, projection.Slug, target.Code(), note,
            actorSessionId ?? actorType, actorType, actorSessionId, harness);
        return await RoutedOutcomeAsync(commandId, projection.WorkerId);
    }

    /// <summary>Enqueues a bulk-triage reconciliation to the spoke that owns the row: one
    /// command carries the target state, the optional metadata/priority/blocked patch, and
    /// the reason; the spoke walks the legal lifecycle edges in ONE claim.</summary>
    public Task<string> RouteTriageAsync(SpokeRepoClaim claim, string slug, PlanStatus target,
        long? priority, bool? blocked, string? blockedReason, string? waitingOn,
        PlanMetadataPatch? patch, string? note, string actor, string actorType,
        string? sessionId, string? harness) =>
        _queue.EnqueueAsync(AgentHqContract.CommandKindPlan, claim.RepoName, actor,
            JsonSerializer.SerializeToElement(new
            {
                prompt = "", triage = true, repoName = claim.RepoName, slug,
                triageStatus = target.Code(), triagePriority = priority, triageBlocked = blocked,
                triageBlockedReason = blockedReason, triageWaitingOn = waitingOn,
                triageSummary = patch?.HasSummary == true ? patch.Summary : null,
                triageUserImpact = patch?.HasUserImpact == true ? patch.UserImpact : null,
                triageOrigin = patch?.HasOrigin == true ? patch.Origin : null,
                note, actor, actorType, sessionId, harness
            }, Dtos.Json));

    /// <summary>
    /// REST + MCP bulk-triage reconciliation (triage_plan / bulk_triage_plans): walk a plan
    /// to a target lifecycle state in ONE call, optionally applying metadata, priority and
    /// the blocked flag. Hub-local applies the chain immediately; a spoke-projected plan
    /// validates the reachable path here (fail fast on an impossible target) and enqueues
    /// ONE triage command to the owning spoke, which walks the same legal edges locally.
    /// awaitResult=false is the bulk path (enqueue and return 202 — no per-plan wait).
    /// </summary>
    public async Task<PlanMutationOutcome> TriagePlanAsync(string planId, string targetStatus,
        long? priority, bool? blocked, string? blockedReason, string? waitingOn,
        PlanMetadataPatch? patch, string actorType, string? actorSessionId, string? harness,
        string? note, bool awaitResult = true)
    {
        PlanStatus target;
        try { target = PlanStatusCodes.FromCode((targetStatus ?? "").Trim()); }
        catch (ArgumentException)
        {
            return new(false, 422, $"unknown status '{targetStatus}'", false, null, null, null, []);
        }
        var hub = await _plans.GetAsync(planId);
        if (hub is not null)
        {
            var outcome = await _planService.TriageAsync(hub, target, priority, blocked,
                blockedReason, waitingOn, patch, actorType, actorSessionId, note, harness);
            return outcome.Ok
                ? new(true, 200, null, false, null, null, outcome.Plan, outcome.Warnings)
                : new(false, 422, outcome.Error, false, null, null, outcome.Plan, outcome.Warnings);
        }
        var projection = await GetProjectionAsync(planId);
        if (projection is null)
            return new(false, 404, "not found", false, null, null, null, []);
        if (!PlanStatusCodes.AllCodes.Contains(projection.Status))
            return new(false, 422, $"plan has unknown status '{projection.Status}'",
                false, null, null, null, []);
        if (target == PlanStatus.Submitted)
            return new(false, 422, "triage cannot target 'submitted' (progress is never erased)",
                false, null, null, null, []);
        var from = PlanStatusCodes.FromCode(projection.Status);
        var inactiveBeforeDone = from is PlanStatus.Submitted or PlanStatus.Refining
            or PlanStatus.InReview or PlanStatus.Deferred;
        if (from != target && !(target == PlanStatus.Done && inactiveBeforeDone)
            && PlanStateMachine.PathTo(from, target) is null)
            return new(false, 422,
                $"no legal lifecycle path from '{from.Code()}' to '{target.Code()}' (triage walks legal edges only; restore_plan revives an abandoned row)",
                false, null, null, null, []);
        if (blocked == true && string.IsNullOrWhiteSpace(blockedReason))
            return new(false, 422, "blocking requires a reason (blockedReason)",
                false, null, null, null, []);
        string? normalizedWaitingOn;
        try
        {
            normalizedWaitingOn = PlanWaitingOn.Normalize(waitingOn);
            if (patch is { HasAny: true })
            {
                if (patch.HasSummary) patch.Summary = PlanMetadataValidation.ValidateSummary(patch.Summary);
                if (patch.HasUserImpact) patch.UserImpact = PlanMetadataValidation.ValidateUserImpact(patch.UserImpact);
                if (patch.HasOrigin) patch.Origin = PlanMetadataValidation.ValidateOrigin(patch.Origin);
            }
        }
        catch (ArgumentException ex)
        {
            return new(false, 422, ex.Message, false, null, null, null, []);
        }
        if (blocked == false) normalizedWaitingOn = null;
        var claim = await FindClaimAsync(projection.WorkerId, projection.RepositoryId);
        if (claim is null)
            return new(false, 422,
                $"repository for plan '{projection.Slug}' is not claimed by a spoke",
                false, null, null, null, []);
        var commandId = await RouteTriageAsync(claim, projection.Slug, target, priority, blocked,
            blockedReason, normalizedWaitingOn, patch, note, actorSessionId ?? actorType, actorType,
            actorSessionId, harness);
        if (!awaitResult)
            return new(true, 202, null, true, projection.WorkerId, commandId, null, []);
        return await RoutedOutcomeAsync(commandId, projection.WorkerId);
    }

    /// <summary>Finds the spoke projection for a plan id (null for hub-local plans).</summary>
    public async Task<WorkerPlanRow?> GetProjectionAsync(string planId) =>
        (await _workers.ListPlansAsync()).FirstOrDefault(p => p.Id == planId);

    /// <summary>Routed-result surfacing (hq-close-stall): a routed plan mutation previously
    /// returned routed=true 202 immediately, so a spoke-side refusal (state machine, the
    /// done gate) landed only in worker_commands.result_error — invisible to the caller,
    /// which polled for a status change that never came. Within <see cref="RoutedResultWait"/>
    /// this polls the command row: a recorded failure is re-thrown at the caller as a 422
    /// carrying the spoke's own message; a success resolves as 200 routed=true. Past the
    /// window (spoke offline or on the heartbeat fallback) the caller gets the legacy 202
    /// routed=true shape with the commandId, and the failure still reaches get_events via
    /// CommandQueueService's command.failed event.</summary>
    private async Task<PlanMutationOutcome> RoutedOutcomeAsync(string commandId, string workerId)
    {
        var deadline = DateTimeOffset.UtcNow + RoutedResultWait;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var row = await _workers.GetCommandAsync(commandId);
            if (row?.ResultOk is { } okFlag)
            {
                if (okFlag != 0) return new(true, 200, null, true, workerId, commandId, null, []);
                return new(false, 422,
                    $"routed command {commandId} refused by spoke {workerId}: {row.ResultError}",
                    false, workerId, commandId, null, []);
            }
            await Task.Delay(250);
        }
        _log.Information("routed command {CommandId} on {WorkerId} not finished within {Wait}s — returning routed=true",
            commandId, workerId, RoutedResultWait.TotalSeconds);
        return new(true, 202, null, true, workerId, commandId, null, []);
    }

    /// <summary>Outcome shape for the claim/release/write-scope dispatchers: hub-local plans
    /// apply immediately (200/422), spoke-projected plans route downward (202).</summary>
    public sealed record PlanMutationOutcome(
        bool Ok, int StatusCode, string? Error, bool Routed,
        string? WorkerId, string? CommandId, PlanRow? Plan, IReadOnlyList<string> Warnings);

    private const string ReleaseHint = "release_plan (MCP) or POST /plans/{id}/release";

    /// <summary>The claim time when the projection shows a LIVE claim held by someone other
    /// than <paramref name="caller"/> (null caller = an outsider, never the holder); null
    /// when the claim is absent, stale, or held by the caller. Mirrors the hub-local rule in
    /// PlanService so both routes refuse with the same wording.</summary>
    private DateTimeOffset? LiveForeignClaimTime(WorkerPlanRow projection, string? caller)
    {
        if (!PlanClaim.IsLive(projection.ClaimedBy, projection.ClaimedAt, DateTimeOffset.UtcNow, _claimTtl))
            return null;
        if (caller is not null
            && string.Equals(projection.ClaimedBy, caller, StringComparison.Ordinal))
            return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(projection.ClaimedAt!.Value);
    }

    private async Task<PlanMutationOutcome> ApplyOrRouteAsync(string planId,
        Func<PlanRow, Task<TransitionOutcome>> hubApply,
        Func<WorkerPlanRow, string?> preRouteClaimRefusal,
        Func<SpokeRepoClaim, WorkerPlanRow, Task<string>> route)
    {
        var hub = await _plans.GetAsync(planId);
        if (hub is not null)
        {
            var outcome = await hubApply(hub);
            return outcome.Ok
                ? new(true, 200, null, false, null, null, outcome.Plan, outcome.Warnings)
                : new(false, 422, outcome.Error, false, null, null, outcome.Plan, outcome.Warnings);
        }
        var projection = await GetProjectionAsync(planId);
        if (projection is null)
            return new(false, 404, "not found", false, null, null, null, []);
        // Hub-side synchronous guard (verifier defect 2): refuse a live foreign claim shown by
        // the projection BEFORE enqueueing anything, so the caller is not told "routed" when
        // the spoke will reject the command. The spoke still enforces first-writer-wins on its
        // own row: an unavoidable stale-projection race (the claim changed after the snapshot)
        // still resolves there and is recorded on the failed worker command.
        if (preRouteClaimRefusal(projection) is { } refusal)
            return new(false, 422, refusal, false, null, null, null, []);
        var claim = await FindClaimAsync(projection.WorkerId, projection.RepositoryId);
        if (claim is null)
            return new(false, 422,
                $"repository for plan '{projection.Slug}' is not claimed by a spoke",
                false, null, null, null, []);
        var commandId = await route(claim, projection);
        return await RoutedOutcomeAsync(commandId, projection.WorkerId);
    }

    /// <summary>REST + MCP claim of a plan (collision-guards R1): hub-local applies
    /// immediately; a spoke-projected plan is refused synchronously when the projection
    /// shows a live foreign claim (same-session re-claim and stale takeover still route).</summary>
    public Task<PlanMutationOutcome> ClaimPlanAsync(string planId, string holder,
        string? worktree, string? branch, string? note, string actorType, string? harness = null)
    {
        string? PreRouteClaimRefusal(WorkerPlanRow p) =>
            LiveForeignClaimTime(p, holder) is { } at
                ? PlanClaim.Refusal(p.ClaimedBy!, at, _claimTtl, ReleaseHint)
                : null;
        return ApplyOrRouteAsync(planId,
            plan => _planService.ClaimPlanAsync(plan, holder, worktree, branch, note, actorType, harness),
            PreRouteClaimRefusal,
            (claim, projection) => RouteClaimAsync(claim, projection.Slug, holder, worktree,
                branch, note, actorType, actorType, harness));
    }

    /// <summary>REST + MCP release of a plan claim: the holder always may, a stale claim by
    /// anyone with a note; a spoke-projected plan refuses a live foreign claim synchronously
    /// (holder release and stale release still route to the owning spoke).</summary>
    public Task<PlanMutationOutcome> ReleasePlanAsync(string planId, string? sessionId,
        string? note, string actorType, string? harness = null)
    {
        string? PreRouteClaimRefusal(WorkerPlanRow p) =>
            LiveForeignClaimTime(p, sessionId) is { } at
                ? PlanClaim.ReleaseRefusal(p.ClaimedBy!, at, _claimTtl, ReleaseHint)
                : null;
        return ApplyOrRouteAsync(planId,
            plan => _planService.ReleasePlanAsync(plan, sessionId, note, actorType, harness),
            PreRouteClaimRefusal,
            (claim, projection) => RouteReleaseAsync(claim, projection.Slug, sessionId, note,
                actorType, actorType, harness));
    }

    /// <summary>REST + MCP write-scope replacement (collision-guards R2); an empty list clears.
    /// A spoke-projected plan refuses a live foreign claim synchronously before routing.</summary>
    public Task<PlanMutationOutcome> SetWriteScopeAsync(string planId,
        IReadOnlyList<string>? writeScope, string? sessionId, string actorType, string? harness = null)
    {
        string? PreRouteClaimRefusal(WorkerPlanRow p) =>
            LiveForeignClaimTime(p, sessionId) is { } at
                ? PlanClaim.WriteScopeRefusal(p.ClaimedBy!, at, _claimTtl, ReleaseHint)
                : null;
        return ApplyOrRouteAsync(planId,
            plan => _planService.SetWriteScopeAsync(plan, writeScope, sessionId, actorType, harness),
            PreRouteClaimRefusal,
            (claim, projection) => RouteSetWriteScopeAsync(claim, projection.Slug, writeScope,
                sessionId, actorType, actorType, harness));
    }

    /// <summary>The claim on the owning spoke for a projection's repository id.</summary>
    public async Task<SpokeRepoClaim?> FindClaimAsync(string workerId, string repositoryId) =>
        (await ClaimsAsync()).FirstOrDefault(c => c.WorkerId == workerId
            && (string.Equals(c.RepoId, repositoryId, StringComparison.Ordinal)
                || repositoryId.EndsWith("-" + c.RepoName, StringComparison.Ordinal)
                || repositoryId.EndsWith(c.RepoName, StringComparison.Ordinal)));

    /// <summary>Resolves a repository reference to a spoke claim (null when hub-local or unknown).</summary>
    public async Task<SpokeRepoClaim?> ResolveClaimAsync(string repoRef) =>
        (await ClaimsAsync()).FirstOrDefault(c => ClaimMatches(c, repoRef));

    /// <summary>The REST + MCP submit path, one place: hub-local markdown write / file adopt,
    /// or downward routing when the repository is owned by a spoke (the tree lives there).
    /// Preserves the endpoint's status-code semantics (400/422/201/202).</summary>
    public sealed record SubmitOutcome(
        bool Ok, int StatusCode, string? Error, string? Detail, bool Routed,
        string? WorkerId, string? CommandId, PlanRow? Plan, bool Adopted, bool Existing,
        IReadOnlyList<string> Warnings);

    /// <summary>Hub-side preflight warnings for a routed submit: the same soft-section and
    /// document-metadata checks the spoke will run, with relationship tokens resolved against
    /// every fleet-known plan id/slug (hub rows plus spoke projections) and preflight-relevant
    /// routed submit targets for the same worker/repository — queued creates AND creates whose
    /// command finished successfully but whose plan is not projected yet (projection lag); failed
    /// commands are excluded — so a known dependency never produces a false warning. Unresolved
    /// tokens are warnings, never stored links; the spoke remains the authoritative resolver.</summary>
    private async Task<IReadOnlyList<string>> SubmitPreflightWarningsAsync(string markdown,
        string repositoryId, string workerId, string repoName)
    {
        var known = new List<(string Id, string Slug)>();
        foreach (var p in await _plans.ListAsync()) known.Add((p.Id, p.Slug));
        foreach (var p in await _workers.ListPlansAsync()) known.Add((p.Id, p.Slug));
        var takenSlugs = known.Select(k => k.Slug)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var cmd in await _workers.ListPreflightCommandsAsync(workerId,
                     AgentHqContract.CommandKindPlan, repoName))
        {
            string? target;
            try
            {
                using var doc = JsonDocument.Parse(cmd.Payload);
                target = PendingSubmitTarget(doc.RootElement, slug => takenSlugs.Contains(slug));
            }
            catch (JsonException ex)
            {
                _log.Warning(ex,
                    "routed submit preflight: skipping unreadable preflight command payload command={CommandId} worker={WorkerId} — payload is not valid JSON; the spoke remains authoritative for the queued/finished submit",
                    cmd.Id, workerId);
                continue;
            }
            if (target is null) continue;
            known.Add((target, target));
            takenSlugs.Add(target);
        }
        var warnings = PlanDocument.MissingSections(markdown)
            .Select(s => $"plan is missing the '{s}' section (soft validation)")
            .ToList();
        warnings.AddRange(PlanDocumentMetadataService.PreflightDocumentWarnings(
            markdown, repositoryId, known));
        return warnings;
    }

    /// <summary>Target slug a queued routed submit will create on the spoke: the explicit
    /// slug when supplied (validated like ChooseSlugAsync), else the same derived default
    /// with the collision suffix chain (PlanSlug.Derive) computed against the taken set.
    /// Null for non-submit/synthetic commands and unparseable shapes.</summary>
    private static string? PendingSubmitTarget(JsonElement payload, Func<string, bool> slugTaken)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        if (!payload.TryGetProperty("submit", out var submit) || submit.ValueKind != JsonValueKind.True)
            return null;
        if (payload.TryGetProperty("slug", out var slugEl) && slugEl.ValueKind == JsonValueKind.String)
        {
            var explicitSlug = (slugEl.GetString() ?? "").Trim();
            if (explicitSlug.Length > 0)
                return PlanSlug.IsValid(explicitSlug) ? explicitSlug : null;
        }
        if (!payload.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            return null;
        var name = nameEl.GetString();
        if (string.IsNullOrWhiteSpace(name)) return null;
        return PlanSlug.Derive(name, slugTaken);
    }

    public async Task<SubmitOutcome> SubmitAsync(string repoRef, string? name, string? markdown,
        string? slug = null, string? filePath = null, string actor = "submittal",
        string? description = null, IReadOnlyList<string>? writeScope = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return new(false, 400, "name is required", null, false, null, null, null, false, false, []);
        string? explicitDescription;
        try
        {
            explicitDescription = PlanDescription.ValidateExplicit(description);
        }
        catch (ArgumentException ex)
        {
            return new(false, 422, ex.Message, null, false, null, null, null, false, false, []);
        }
        // Declared write scope (collision-guards R2) validates on both routes before anything
        // is written or queued — an invalid entry refuses the submit with 422.
        var (scope, scopeErrors) = WriteScope.Validate(writeScope);
        if (scopeErrors.Count > 0)
            return new(false, 422, "writeScope refused: " + string.Join("; ", scopeErrors), null,
                false, null, null, null, false, false, []);
        var hubRepo = await _repos.GetAsync(repoRef);
        SpokeRepoClaim? spokeClaim = null;
        if (hubRepo is not null)
        {
            var repoName = Path.GetFileName(hubRepo.RootPath.TrimEnd('/'));
            var owner = await _workers.RouteByRepoAsync(repoName);
            if (owner is not null)
                spokeClaim = (await ClaimsAsync()).FirstOrDefault(c =>
                    c.WorkerId == owner && c.RepoName == repoName);
        }
        else
        {
            spokeClaim = await ResolveClaimAsync(repoRef);
        }

        if (spokeClaim is not null)
        {
            if (!string.IsNullOrWhiteSpace(filePath))
                return new(false, 422, null,
                    "adopt is spoke-side for spoke-owned repositories: draft the file on the spoke, " +
                    "then adopt it there (or submit markdown here to have the spoke create it)",
                    false, spokeClaim.WorkerId, null, null, false, false, []);
            if (string.IsNullOrWhiteSpace(markdown))
                return new(false, 400, "markdown is required", null, false, null, null, null, false, false, []);
            // Preflight the document's metadata/relationship warnings against the fleet-known
            // plans so a routed submit is not silent about unresolved slugs (the spoke still
            // applies the authoritative resolution and emits its own warnings on plan.created).
            var routedWarnings = await SubmitPreflightWarningsAsync(markdown, spokeClaim.RepoId,
                spokeClaim.WorkerId, spokeClaim.RepoName);
            var commandId = await RouteSubmitAsync(spokeClaim, name, markdown, slug, actor,
                explicitDescription is { Length: > 0 } ? explicitDescription : null, scope);
            return new(true, 202, null, null, true, spokeClaim.WorkerId, commandId, null, false, false,
                routedWarnings);
        }
        if (hubRepo is null)
            return new(false, 400, $"unknown repository '{repoRef}'", null, false, null, null, null, false, false, []);

        try
        {
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                var warnings = new List<string>();
                if (!string.IsNullOrWhiteSpace(markdown))
                    warnings.Add("markdown ignored: an existing file was adopted (filePath)");
                var (plan, adoptWarnings, existing) =
                    await _planService.RegisterExistingAsync(hubRepo, filePath.Trim(), name, slug,
                        explicitDescription is { Length: > 0 } ? explicitDescription : null);
                warnings.AddRange(adoptWarnings);
                return new(true, existing ? 200 : 201, null, null, false, null, null, plan,
                    Adopted: true, existing, warnings);
            }
            if (string.IsNullOrWhiteSpace(markdown))
                return new(false, 400, "markdown is required when filePath is not supplied",
                    null, false, null, null, null, false, false, []);
            var (created, createWarnings) = await _planService.SubmitAsync(hubRepo, name, markdown, slug,
                explicitDescription is { Length: > 0 } ? explicitDescription : null, scope);
            return new(true, 201, null, null, false, null, null, created, false, false, createWarnings);
        }
        catch (PlanService.SlugTakenException ex)
        {
            // D10: a chosen slug is refused, never suffixed — the author asked for that name.
            var holder = await _plans.FindBySlugAsync(hubRepo.Id, ex.Slug);
            return new(false, 422, $"slug '{ex.Slug}' is already used by plan '{holder?.Id}'",
                null, false, null, null, null, false, false, []);
        }
        catch (ArgumentException ex)
        {
            return new(false, 422, ex.Message, null, false, null, null, null, false, false, []);
        }
    }

    // ---- mapping ----

    /// <summary>Attaches structured relationship lists (plan-report-metadata R3) to every
    /// view: dependsOn from the dependency edges, unblocks as their inverse, and
    /// supersedes/supersededBy from plan_supersessions. Spoke projection rows carry their own
    /// serialized lists from the snapshot; hub-local rows are computed here.</summary>
    private async Task<IReadOnlyList<PlanView>> AttachRelationsAsync(IReadOnlyList<PlanView> views)
    {
        var depEdges = await _plans.ListDependenciesAsync();
        var supEdges = await _plans.ListSupersessionsAsync();
        var byId = views.GroupBy(v => v.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        PlanDependencyView Link(string id) =>
            byId.TryGetValue(id, out var target)
                ? new PlanDependencyView(target.Id, target.Slug, target.Status)
                : new PlanDependencyView(id, id, "unknown");
        return views.Select(v =>
        {
            if (v.Worker is not null) return v;
            return v with
            {
                DependsOn = depEdges.Where(e => e.PlanId == v.Id).Select(e => Link(e.RequiresPlanId)).ToList(),
                Unblocks = depEdges.Where(e => e.RequiresPlanId == v.Id).Select(e => Link(e.PlanId)).ToList(),
                Supersedes = supEdges.Where(e => e.PlanId == v.Id).Select(e => Link(e.SupersedesPlanId)).ToList(),
                SupersededBy = supEdges.Where(e => e.SupersedesPlanId == v.Id).Select(e => Link(e.PlanId)).ToList()
            };
        }).ToList();
    }

    private static PlanDependencyView ToLink(PlanRow p) => new(p.Id, p.Slug, p.Status);

    /// <summary>Attaches first-class evidence gaps to hub-local views; spoke projections carry
    /// their gaps in the snapshot (worker_plans.evidence_gaps).</summary>
    private async Task<IReadOnlyList<PlanView>> AttachEvidenceGapsAsync(IReadOnlyList<PlanView> views)
    {
        var gapRows = await _plans.EvidenceGapsAsync();
        var byPlan = gapRows.GroupBy(g => g.PlanId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PlanEvidenceGapView>)g.Select(ToEvidenceGapView).ToList(),
                StringComparer.Ordinal);
        if (byPlan.Count == 0) return views;
        return views.Select(v => v.Worker is null && byPlan.TryGetValue(v.Id, out var gaps)
            ? v with { EvidenceGaps = gaps }
            : v).ToList();
    }

    private static PlanEvidenceGapView ToEvidenceGapView(PlanEvidenceGapRow r) => new(
        r.Kind, r.Reason, r.Detail, r.Recorded, r.RecordedBy, r.ActorHarness);

    private static IReadOnlyList<PlanEvidenceGapView>? ParseEvidenceGaps(string? json, string planId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<List<PlanEvidenceGapView>>(json, Dtos.Json);
            return parsed is { Count: > 0 } ? parsed : null;
        }
        catch (JsonException ex)
        {
            Serilog.Log.Warning(ex,
                "projected evidence_gaps JSON is unreadable for plan {PlanId}; showing no gaps", planId);
            return null;
        }
    }

    private static IReadOnlyList<PlanDependencyView> ParseLinks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<PlanDependencyView>();
        try
        {
            return JsonSerializer.Deserialize<List<PlanDependencyView>>(json, Dtos.Json)
                   ?? new List<PlanDependencyView>();
        }
        catch (JsonException)
        {
            return Array.Empty<PlanDependencyView>();
        }
    }

    private static PlanView ToView(PlanRow p) => new(
        p.Id, p.Slug, p.Name, p.RepositoryId, p.FilePath, p.Status, p.Priority, p.IsBlockedBool,
        p.BlockedReason, p.SessionExternalId, p.ImplementedBySessionId, p.Checked, p.Total,
        p.Version, p.Created, p.Updated, p.Finished, Worker: null, Description: p.Description ?? "",
        ClaimedBy: p.ClaimedBy, ClaimedAt: p.Claimed, ClaimWorktree: p.ClaimWorktree,
        ClaimBranch: p.ClaimBranch, WriteScope: ScopeOrNone(p.WriteScope),
        Title: string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title!, Summary: p.Summary ?? "",
        UserImpact: p.UserImpact ?? "", Origin: p.Origin ?? "", WaitingOn: p.WaitingOn,
        LandedSha: p.LandedSha, DeployedSha: p.DeployedSha, DeployRunId: p.DeployRunId,
        VerifiedBy: p.VerifiedBy, VerifiedAt: p.Verified, DoneAt: p.Done,
        FactsBackfilled: p.FactsBackfilledBool);

    private static PlanView ToView(WorkerPlanRow p, string worker) => new(
        p.Id, p.Slug, p.Name, p.RepositoryId, p.FilePath, p.Status, p.Priority, p.IsBlocked != 0,
        p.BlockedReason, p.SessionExternalId, p.ImplementedBySessionId, p.Checked, p.Total,
        p.Version, DateTimeOffset.FromUnixTimeMilliseconds(p.CreatedAt),
        DateTimeOffset.FromUnixTimeMilliseconds(p.UpdatedAt),
        p.FinishedAt is { } finished ? DateTimeOffset.FromUnixTimeMilliseconds(finished) : null,
        worker, Description: p.Description ?? "",
        ClaimedBy: p.ClaimedBy,
        ClaimedAt: p.ClaimedAt is { } claimed ? DateTimeOffset.FromUnixTimeMilliseconds(claimed) : null,
        ClaimWorktree: p.ClaimWorktree, ClaimBranch: p.ClaimBranch,
        WriteScope: ScopeOrNone(p.WriteScope),
        Title: string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title!, Summary: p.Summary ?? "",
        UserImpact: p.UserImpact ?? "", Origin: p.Origin ?? "", WaitingOn: p.WaitingOn,
        LandedSha: p.LandedSha, DeployedSha: p.DeployedSha, DeployRunId: p.DeployRunId,
        VerifiedBy: p.VerifiedBy,
        VerifiedAt: p.VerifiedAt is { } va ? DateTimeOffset.FromUnixTimeMilliseconds(va) : null,
        DoneAt: p.DoneAt is { } da ? DateTimeOffset.FromUnixTimeMilliseconds(da) : null,
        DependsOn: ParseLinks(p.DependsOn), Unblocks: ParseLinks(p.Unblocks),
        Supersedes: ParseLinks(p.Supersedes), SupersededBy: ParseLinks(p.SupersededBy),
        FactsBackfilled: p.FactsBackfilled != 0,
        EvidenceGaps: ParseEvidenceGaps(p.EvidenceGaps, p.Id));

    /// <summary>An undeclared (null/empty) scope stays null so the wire shape is unchanged
    /// for plans that never declared one — an empty JSON array would read as a declaration.</summary>
    private static IReadOnlyList<string>? ScopeOrNone(string? stored)
    {
        var parsed = WriteScope.Parse(stored);
        return parsed.Count == 0 ? null : parsed;
    }

    private static LessonView ToView(LessonRow l) => new(
        l.RepositoryId, l.EntryId, l.Title, l.Category, l.SourcePlanId, l.ContentHash, l.FirstSeenAt);

    private static LessonView ToView(WorkerLessonRow l, string fallbackRepositoryId) => new(
        string.IsNullOrWhiteSpace(l.RepositoryId) ? fallbackRepositoryId : l.RepositoryId,
        l.EntryId, l.Title, l.Category, l.SourcePlanId, l.ContentHash, l.FirstSeenAt);
}
