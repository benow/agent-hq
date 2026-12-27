namespace AgentHQ.Core.Plans;

/// <summary>
/// One plan as the activity board's Core sees it. A projection of hub rows and spoke
/// projections (FleetService's lens), carrying only what the buckets need: lifecycle status,
/// queue priority, creation/finish times, the linked session, step progress and the spoke
/// marker. FinishedAt is null for plans that never entered verified/done and for spoke rows
/// projected before the finished_at column existed. Claim + write scope (collision-guards
/// R1/R2) ride the same shape; Clashes is the lens's computed overlap list (advisory).
/// </summary>
public sealed record BoardPlan(
    string Id, string Slug, string Name, string RepositoryId, string Status, long Priority,
    bool IsBlocked, string? BlockedReason, string? SessionExternalId, string? ImplementedBySessionId,
    long Checked, long Total, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? FinishedAt, string? Worker,
    string? Description = null,
    string? ClaimedBy = null, DateTimeOffset? ClaimedAt = null, string? ClaimWorktree = null,
    string? ClaimBranch = null, IReadOnlyList<string>? WriteScope = null,
    IReadOnlyList<BoardClash>? Clashes = null,
    string Title = "", string Summary = "", string UserImpact = "", string Origin = "",
    string? WaitingOn = null, string? LandedSha = null, string? DeployedSha = null,
    string? DeployRunId = null, string? VerifiedBy = null, DateTimeOffset? VerifiedAt = null,
    DateTimeOffset? DoneAt = null, IReadOnlyList<BoardDependencyState>? Unblocks = null,
    IReadOnlyList<BoardDependencyState>? Supersedes = null, IReadOnlyList<BoardDependencyState>? SupersededBy = null);

/// <summary>One overlapping pair from a plan's declared write scope (collision-guards R2):
/// the other plan and the paths both declared. Advisory — never blocks.</summary>
public sealed record BoardClash(string PlanId, string Slug, IReadOnlyList<string> Paths);

/// <summary>An unordered scope-overlap pair for the attention strip: the two clashing plans
/// and the paths both declared. Advisory — the strip shows it, nothing blocks.</summary>
public sealed record BoardClashPair(string PlanId, string PlanSlug, string OtherPlanId,
    string OtherPlanSlug, IReadOnlyList<string> Paths);

/// <summary>A direct dependency edge: <see cref="PlanId"/> requires <see cref="RequiresPlanId"/>.</summary>
public sealed record BoardDependency(string PlanId, string RequiresPlanId);

/// <summary>One session from the fleet registry (hub mirror or an online spoke's projection),
/// or a build-active session derived from build.step events (<see cref="Source"/> = "build").
/// A build row lives only while its step is inside <see cref="PlanBoard.BuildLiveWindow"/>; a
/// registry row lives for <see cref="PlanBoard.SessionLiveWindow"/>.</summary>
public sealed record BoardSession(
    string ExternalId, string Title, DateTimeOffset Updated, string? Worker,
    string Source = "registry");

public sealed record BoardProgress(int CheckedCount, int Total);

/// <summary>The linked session's state as shown on a card. Live is true when the session was
/// touched within <see cref="PlanBoard.SessionLiveWindow"/>; Status is active, idle or missing
/// (missing = the plan names a session the registry does not know, so it cannot be live).</summary>
public sealed record BoardSessionState(
    string Id, bool Live, string Status, string? Title, string? Worker, DateTimeOffset? Updated);

/// <summary>A direct dependency with the status it currently has. Met means the requirement is
/// satisfied for readiness: verified or done.</summary>
public sealed record BoardDependencyState(string Id, string Slug, string Status, bool Met);

/// <summary>One card in a dashboard bucket. Rank is set for queued rows (1 = next up) and
/// null elsewhere. Dependencies/UnmetDependencies are populated on queued and blocked rows
/// (the plan says those are the rows that expose them); other rows carry empty lists.
/// Stalled is true only on non-blocked in-progress rows with no live linked session and no
/// live claim — a fresh claim counts as active work even when the worker never registers a
/// session. Claim fields (collision-guards R1) carry the live implement claim; ClaimLive is
/// the TTL freshness the snapshot computed, so a card can show the owner without re-deriving
/// staleness.
/// Clashes lists the scope-overlapping partner plans (advisory).</summary>
public sealed record BoardItem(
    string Id, string Slug, string Name, string RepositoryId, string Status, long Priority,
    bool Blocked, string? BlockedReason,
    BoardSessionState? Session, bool SessionLive, bool Stalled,
    string? ImplementedBy, BoardProgress Progress, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? FinishedAt, string? Worker,
    int? Rank, IReadOnlyList<BoardDependencyState> Dependencies,
    IReadOnlyList<BoardDependencyState> UnmetDependencies, string Description = "",
    string? ClaimedBy = null, DateTimeOffset? ClaimedAt = null, string? ClaimWorktree = null,
    string? ClaimBranch = null, bool ClaimLive = false, IReadOnlyList<string>? WriteScope = null,
    IReadOnlyList<BoardClash>? Clashes = null,
    string Title = "", string Summary = "", string UserImpact = "", string Origin = "",
    string? WaitingOn = null, string? LandedSha = null, string? DeployedSha = null,
    string? DeployRunId = null, string? VerifiedBy = null, DateTimeOffset? VerifiedAt = null,
    DateTimeOffset? DoneAt = null, IReadOnlyList<BoardDependencyState>? Unblocks = null,
    IReadOnlyList<BoardDependencyState>? Supersedes = null, IReadOnlyList<BoardDependencyState>? SupersededBy = null);

/// <summary>The attention strip: blocked plans, in-progress plans with no live session or
/// live claim, the
/// verification queue repeated, and the declared write-scope clashes (one entry per
/// overlapping pair — advisory, listed so two agents see a collision before they edit).</summary>
public sealed record BoardAttention(
    IReadOnlyList<BoardItem> Blocked,
    IReadOnlyList<BoardItem> StalledInProgress,
    IReadOnlyList<BoardItem> VerificationQueue,
    IReadOnlyList<BoardClashPair>? Clashes = null)
{
    /// <summary>Never null in a real snapshot (the assembler always supplies the list); a
    /// default-constructed record renders as empty rather than throwing.</summary>
    public IReadOnlyList<BoardClashPair> ClashList => Clashes ?? [];
}

/// <summary>Bucket totals before list bounds are applied, plus the distinct attention count
/// (a plan that is both blocked and in the verification queue counts once).</summary>
public sealed record BoardCounts(
    int InProgress, int Queued, int VerificationQueue, int RecentlyFinished,
    int Blocked, int Stalled, int Attention);

/// <summary>A live session, with the plan it is working when its id is a plan's session of
/// record. Source is "registry" when the fleet registry row is fresh, "build" when the session
/// is live only because a build.step for it landed inside <see cref="PlanBoard.BuildLiveWindow"/>
/// (Cursor/DSH/external agents that never enter the registry).</summary>
public sealed record BoardActiveSession(
    string Id, string Title, string? Worker, DateTimeOffset Updated, string Status,
    string? PlanId, string? PlanSlug, string Source = "registry");

/// <summary>The wire snapshot shared by GET /dashboard and the MCP get_dashboard tool.</summary>
public sealed record DashboardSnapshot(
    int WindowDays,
    BoardCounts Counts,
    IReadOnlyList<BoardItem> InProgress,
    IReadOnlyList<BoardItem> Queued,
    IReadOnlyList<BoardItem> VerificationQueue,
    IReadOnlyList<BoardItem> RecentlyFinished,
    BoardAttention Attention,
    IReadOnlyList<BoardActiveSession> ActiveSessions,
    int FinishedMinutes = PlanBoard.DefaultFinishedMinutes,
    int FinishedInWindow = 0);

/// <summary>
/// The activity dashboard's pure rules (activity-dashboard plan, V1). Bucket predicates,
/// queue ordering and attention membership live here — one definition for the REST endpoint,
/// the MCP tool and the web UI — with no I/O. The page assembles fleet rows and reads the
/// result; the web UI renders it and never re-derives a bucket.
///
/// Buckets:
///   inProgress        implementing, verifying, fixing — excluding blocked rows (a parked
///                     lane is attention.blocked, not current activity)
///   queued            ready: in_review, not blocked, every dependency verified/done
///                     (ordered priority DESC, then created_at ASC; rank 1 = next up) — and
///                     not held by a live claim (collision-guards R1: claimed work is
///                     somebody's, not available)
///   verificationQueue implemented
///   recentlyFinished  verified/done with finishedAt inside the finishedMinutes window (30 min default)
///   attention         blocked (a flag, any status); stalled in-progress (not blocked, no live
///                     linked session and no live claim — a fresh claim is active work);
///                     the verification queue repeated
/// A plan may appear in more than one bucket (e.g. an implemented plan is in the verification
/// queue and in attention.verificationQueue; a blocked in_review plan is in attention.blocked
/// and — because it is blocked — not in queued; a blocked implementing plan is in
/// attention.blocked only, not in inProgress and not stalled).
/// </summary>
public static class PlanBoard
{
    /// <summary>The board's "Recently finished" lane is the last half hour (R4); the
    /// legacy windowDays input is kept only for the finished-in-N-days compatibility count.</summary>
    public const int DefaultFinishedMinutes = 30;
    public const int MinFinishedMinutes = 1;
    public const int MaxFinishedMinutes = 10080; // 7 days

    public const int DefaultWindowDays = 7;
    public const int MinWindowDays = 1;
    public const int MaxWindowDays = 365;

    /// <summary>Same liveness rule as the sessions registry (SessionStore.DeriveStatus and
    /// /overview's session pulse): touched within the last 30 minutes.</summary>
    public static readonly TimeSpan SessionLiveWindow = TimeSpan.FromMinutes(30);

    /// <summary>A session with a build.step event inside this window is live even when the
    /// tool-session registry has never seen it (Cursor/DSH/external agents emit build steps
    /// without a registry row). Both sides of the boundary are tested.</summary>
    public const int BuildLiveMinutes = 15;
    public static readonly TimeSpan BuildLiveWindow = TimeSpan.FromMinutes(BuildLiveMinutes);

    // Bounded list sizes: the snapshot stays small enough for an MCP context and a browser
    // render while the counts keep the true totals. Cards are ordered before the cap, so the
    // cap only ever trims the tail of the priority order.
    public const int MaxInProgress = 60;
    public const int MaxQueued = 100;
    public const int MaxVerificationQueue = 60;
    public const int MaxRecentlyFinished = 60;
    public const int MaxAttentionBlocked = 100;
    public const int MaxAttentionStalled = 60;
    public const int MaxActiveSessions = 15;

    public static readonly IReadOnlySet<string> InProgressStatuses =
        new HashSet<string>(StringComparer.Ordinal) { "implementing", "verifying", "fixing" };

    public static readonly IReadOnlySet<string> TerminalStatuses =
        new HashSet<string>(StringComparer.Ordinal) { "verified", "done" };

    public static bool IsInProgress(string status) => InProgressStatuses.Contains(status);

    public static bool IsVerificationQueue(string status) => status == "implemented";

    public static bool IsTerminal(string status) => TerminalStatuses.Contains(status);

    /// <summary>The dependency rule the ready queue shares with GET /plans?ready=true.</summary>
    public static bool IsSatisfiedDependency(string status) => status is "verified" or "done";

    /// <summary>Ready = in_review, not blocked, every direct dependency currently
    /// verified/done. A dependency that is missing from the plan set is unmet. A plan a live
    /// claim holds is not ready work either (collision-guards R1) — no one may pick it up
    /// without including claimed rows explicitly.</summary>
    public static bool IsQueued(BoardPlan plan,
        IReadOnlyDictionary<string, BoardPlan> byId,
        ILookup<string, string> dependencyIds,
        DateTimeOffset? now = null, TimeSpan? claimTtl = null)
    {
        if (plan.Status != "in_review" || plan.IsBlocked) return false;
        if (now is { } at && PlanClaim.IsLive(plan.ClaimedBy, plan.ClaimedAt, at,
                claimTtl ?? TimeSpan.FromMinutes(PlanClaim.DefaultTtlMinutes))) return false;
        foreach (var requires in dependencyIds[plan.Id])
        {
            if (!byId.TryGetValue(requires, out var dependency)) return false;
            if (!IsSatisfiedDependency(dependency.Status)) return false;
        }
        return true;
    }

    /// <summary>Liveness by source: a registry row for <see cref="SessionLiveWindow"/> (30 min),
    /// a build row for <see cref="BuildLiveWindow"/> (15 min).</summary>
    public static bool IsSessionLive(BoardSession? session, DateTimeOffset now) =>
        session is not null
        && now - session.Updated <= (session.Source == "build" ? BuildLiveWindow : SessionLiveWindow);

    /// <summary>The windowDays contract shared by REST and MCP: null means the default 7;
    /// anything outside 1..365 is invalid and reported by the caller, never silently clamped.</summary>
    public static bool IsValidWindowDays(int windowDays) =>
        windowDays >= MinWindowDays && windowDays <= MaxWindowDays;

    /// <summary>GET /dashboard clamps finishedMinutes into 1..10080 rather than refusing, so a
    /// caller always gets a usable window; the legacy windowDays still validates 1..365.</summary>
    public static int ClampFinishedMinutes(int finishedMinutes) =>
        Math.Clamp(finishedMinutes, MinFinishedMinutes, MaxFinishedMinutes);

    /// <summary>The plan-claim freshness window used when a caller does not pass one
    /// (collision-guards R1; AGENTHQ_CLAIM_TTL_MINUTES in the host).</summary>
    public static readonly TimeSpan DefaultClaimTtl =
        TimeSpan.FromMinutes(PlanClaim.DefaultTtlMinutes);

    private static long? ClaimedAtMs(BoardPlan p) =>
        p.ClaimedAt is { } at ? at.ToUnixTimeMilliseconds() : null;

    public static DashboardSnapshot Build(
        IReadOnlyList<BoardPlan> plans,
        IReadOnlyList<BoardDependency> dependencies,
        IReadOnlyList<BoardSession> sessions,
        int finishedMinutes,
        DateTimeOffset now,
        int legacyWindowDays = DefaultWindowDays,
        TimeSpan? claimTtl = null)
    {
        finishedMinutes = ClampFinishedMinutes(finishedMinutes);
        if (!IsValidWindowDays(legacyWindowDays))
            throw new ArgumentOutOfRangeException(nameof(legacyWindowDays), legacyWindowDays,
                $"windowDays must be between {MinWindowDays} and {MaxWindowDays}.");
        var ttl = claimTtl ?? DefaultClaimTtl;

        var byId = new Dictionary<string, BoardPlan>(StringComparer.Ordinal);
        foreach (var p in plans) byId.TryAdd(p.Id, p);

        var dependencyLookup = dependencies.ToLookup(d => d.PlanId, d => d.RequiresPlanId, StringComparer.Ordinal);
        // Sessions: group by id — a hub mirror row, a spoke projection and a build-active row
        // can name the same external id. A group is live when ANY row is live by its source's
        // window; the newest row supplies the timestamp and the registry row (when present)
        // supplies title/worker, since build rows carry no metadata.
        var sessionGroups = sessions
            .GroupBy(s => s.ExternalId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        bool IsGroupLive(List<BoardSession> rows) => rows.Any(s => IsSessionLive(s, now));
        BoardSession? RegistryRow(List<BoardSession> rows) => rows
            .Where(s => s.Source != "build").OrderByDescending(s => s.Updated).FirstOrDefault();
        BoardSession NewestRow(List<BoardSession> rows) =>
            rows.OrderByDescending(s => s.Updated).First();
        bool IsPlanSessionLive(BoardPlan p) =>
            !string.IsNullOrWhiteSpace(p.SessionExternalId)
            && sessionGroups.TryGetValue(p.SessionExternalId!, out var rows)
            && IsGroupLive(rows);
        bool IsPlanClaimLive(BoardPlan p) => PlanClaim.IsLive(p.ClaimedBy, p.ClaimedAt, now, ttl);
        // Liveness = a live linked session OR a live implement claim (DSH/GLM workers claim
        // without registering a session). One predicate feeds the card, the attention list and
        // the count so they cannot disagree.
        bool IsPlanLive(BoardPlan p) => IsPlanSessionLive(p) || IsPlanClaimLive(p);
        bool IsPlanStalled(BoardPlan p) =>
            IsInProgress(p.Status) && !p.IsBlocked && !IsPlanLive(p);

        BoardItem Item(BoardPlan p, bool withDependencies, int? rank = null)
        {
            BoardSessionState? sessionState = null;
            if (!string.IsNullOrWhiteSpace(p.SessionExternalId))
            {
                if (sessionGroups.TryGetValue(p.SessionExternalId, out var rows))
                {
                    var live = IsGroupLive(rows);
                    var newest = NewestRow(rows);
                    var registry = RegistryRow(rows);
                    sessionState = new BoardSessionState(p.SessionExternalId, live, live ? "active" : "idle",
                        registry?.Title ?? newest.Title, registry?.Worker ?? newest.Worker, newest.Updated);
                }
                else
                {
                    // The plan names a session neither the registry nor a build step knows
                    // (never mirrored, or aged out): it cannot be live, and the card says so
                    // instead of guessing.
                    sessionState = new BoardSessionState(p.SessionExternalId, false, "missing",
                        null, null, null);
                }
            }

            var sessionLive = sessionState?.Live ?? false;
            // Blocked is a flag, not an activity: a parked in-progress row is not "stalled"
            // (it is not expected to move) — it lives in attention.blocked with its reason.
            // A fresh claim is liveness even when the linked session is missing or idle.
            var claimLive = IsPlanClaimLive(p);
            var stalled = IsPlanStalled(p);
            var deps = withDependencies
                ? dependencyLookup[p.Id].Select(requires =>
                {
                    if (byId.TryGetValue(requires, out var dep))
                        return new BoardDependencyState(dep.Id, dep.Slug, dep.Status,
                            IsSatisfiedDependency(dep.Status));
                    return new BoardDependencyState(requires, requires, "unknown", false);
                }).ToList()
                : new List<BoardDependencyState>();
            var unmet = deps.Where(d => !d.Met).ToList();

            return new BoardItem(
                p.Id, p.Slug, p.Name, p.RepositoryId, p.Status, p.Priority,
                p.IsBlocked, p.BlockedReason,
                sessionState, sessionLive, stalled,
                p.ImplementedBySessionId, new BoardProgress((int)p.Checked, (int)p.Total), p.Version,
                p.CreatedAt, p.UpdatedAt, p.FinishedAt, p.Worker,
                rank, deps, unmet, p.Description ?? "",
                p.ClaimedBy, p.ClaimedAt, p.ClaimWorktree, p.ClaimBranch,
                claimLive,
                p.WriteScope, p.Clashes,
                string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
                p.Summary ?? "", p.UserImpact ?? "", p.Origin ?? "", p.WaitingOn,
                p.LandedSha, p.DeployedSha, p.DeployRunId, p.VerifiedBy, p.VerifiedAt, p.DoneAt,
                p.Unblocks, p.Supersedes, p.SupersededBy);
        }

        // Blocked in-progress rows are parked, not current activity: the lane and its count
        // exclude them; they stay in attention.blocked with their reason.
        var inProgressPlans = plans.Where(p => IsInProgress(p.Status) && !p.IsBlocked)
            .OrderByDescending(p => p.Priority).ThenByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        var verificationPlans = plans.Where(p => IsVerificationQueue(p.Status))
            .OrderByDescending(p => p.Priority).ThenBy(p => p.UpdatedAt)
            .ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        var queuedPlans = plans.Where(p => IsQueued(p, byId, dependencyLookup, now, ttl))
            .OrderByDescending(p => p.Priority).ThenBy(p => p.CreatedAt)
            .ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        var finishedCutoff = now.AddMinutes(-finishedMinutes);
        var finishedPlans = plans
            .Where(p => IsTerminal(p.Status) && p.FinishedAt is { } at && at >= finishedCutoff)
            .OrderByDescending(p => p.FinishedAt).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        // Legacy compatibility (R4): the old windowDays input still answers a finished-in-N-days
        // count; recentlyFinished itself is now the finishedMinutes window.
        var legacyCutoff = now.AddDays(-legacyWindowDays);
        var finishedInWindow = plans.Count(p =>
            IsTerminal(p.Status) && p.FinishedAt is { } at && at >= legacyCutoff);
        var blockedPlans = plans.Where(p => p.IsBlocked)
            .OrderByDescending(p => p.Priority).ThenByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        // A stalled in-progress plan is one with no live linked session AND no live claim:
        // the exact complement of IsPlanLive within the in-progress bucket (blocked rows are
        // already out of inProgressPlans and are never stalled). Same predicate as the card's
        // Stalled flag so the list and the count cannot disagree.
        var stalledPlans = inProgressPlans.Where(IsPlanStalled).ToList();

        var inProgress = inProgressPlans.Take(MaxInProgress).Select(p => Item(p, false)).ToList();
        var queued = queuedPlans.Take(MaxQueued)
            .Select((p, i) => Item(p, true, rank: i + 1)).ToList();
        var verificationQueue = verificationPlans.Take(MaxVerificationQueue)
            .Select(p => Item(p, false)).ToList();
        var recentlyFinished = finishedPlans.Take(MaxRecentlyFinished)
            .Select(p => Item(p, false)).ToList();
        // Attention rows carry dependencies where the plan says queued/blocked rows expose
        // them: blocked rows do; stalled and verification rows do not.
        var attentionBlocked = blockedPlans.Take(MaxAttentionBlocked)
            .Select(p => Item(p, true)).ToList();
        var attentionStalled = stalledPlans.Take(MaxAttentionStalled)
            .Select(p => Item(p, false)).ToList();
        var attentionVerification = verificationPlans.Take(MaxVerificationQueue)
            .Select(p => Item(p, false)).ToList();
        var attentionIds = blockedPlans.Select(p => p.Id)
            .Concat(stalledPlans.Select(p => p.Id))
            .Concat(verificationPlans.Select(p => p.Id))
            .ToHashSet(StringComparer.Ordinal);

        // Scope clashes (collision-guards R2): recomputed here from the board rows so the
        // snapshot is self-contained. Advisory — they never change bucket membership; each
        // clashing plan joins the attention count once and each pair is listed once.
        var clashPairs = WriteScope.FindClashes(
            plans.Select(p => (p.Id, p.Slug, p.Status, p.ClaimedBy,
                ClaimedAtMs(p),
                (IReadOnlyList<string>)(p.WriteScope ?? Array.Empty<string>()))),
            now, ttl);
        var clashList = clashPairs
            .Select(c => new BoardClashPair(c.PlanId, c.PlanSlug, c.OtherPlanId, c.OtherPlanSlug, c.Paths))
            .ToList();
        foreach (var pair in clashList)
        {
            attentionIds.Add(pair.PlanId);
            attentionIds.Add(pair.OtherPlanId);
        }

        // Active sessions: live only, recency-ordered, joined to the plan whose session of
        // record they are (prefer an in-progress plan, then the most recently updated plan).
        var planBySession = new Dictionary<string, BoardPlan>(StringComparer.Ordinal);
        foreach (var group in plans.Where(p => !string.IsNullOrWhiteSpace(p.SessionExternalId))
                     .GroupBy(p => p.SessionExternalId!, StringComparer.Ordinal))
        {
            planBySession[group.Key] = group
                .OrderByDescending(p => IsInProgress(p.Status))
                .ThenByDescending(p => p.UpdatedAt)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .First();
        }
        var activeSessions = sessionGroups
            .Where(g => IsGroupLive(g.Value))
            .Select(g =>
            {
                var newest = NewestRow(g.Value);
                var registry = RegistryRow(g.Value);
                // "build" only when the build step is what makes the session live; a fresh
                // registry row is the stronger source.
                var source = registry is not null && IsSessionLive(registry, now) ? "registry" : "build";
                planBySession.TryGetValue(g.Key, out var plan);
                return new BoardActiveSession(g.Key, registry?.Title ?? newest.Title,
                    registry?.Worker ?? newest.Worker, newest.Updated, "active",
                    plan?.Id, plan?.Slug, source);
            })
            .OrderByDescending(s => s.Updated).ThenBy(s => s.Id, StringComparer.Ordinal)
            .Take(MaxActiveSessions)
            .ToList();

        return new DashboardSnapshot(
            legacyWindowDays,
            new BoardCounts(
                inProgressPlans.Count, queuedPlans.Count, verificationPlans.Count,
                finishedPlans.Count, blockedPlans.Count, stalledPlans.Count, attentionIds.Count),
            inProgress,
            queued,
            verificationQueue,
            recentlyFinished,
            new BoardAttention(attentionBlocked, attentionStalled, attentionVerification, clashList),
            activeSessions,
            finishedMinutes,
            finishedInWindow);
    }
}
