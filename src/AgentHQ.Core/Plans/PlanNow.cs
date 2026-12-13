namespace AgentHQ.Core.Plans;

/// <summary>
/// The "Now" rule (sessions-now-truth-cluster, decision 1): a plan is *now* when it is
/// moving, blocked, or was touched within the recent window — and terminal states are
/// never "now", no matter how recently they changed. The window is 7 days: long enough to
/// cover a quiet week on an active plan, short enough that stale `planned` plans cannot
/// swamp the active ones (the 14-day arm this replaces counted 275 of 292 plans as "now").
/// One definition, every surface: the state-machine rule lives here so the REST query
/// (`/plans?now=true`), the web UI's chip and any future consumer cannot drift apart.
/// </summary>
public static class PlanNow
{
    /// <summary>Statuses that mean the lifecycle is actively moving.</summary>
    public static readonly IReadOnlySet<string> ActiveStatuses =
        new HashSet<string> { "implementing", "verifying", "fixing", "in_review" };

    /// <summary>A plan touched within this window counts as recent.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromDays(7);

    /// <summary>Terminal states excluded even when touched moments ago.</summary>
    public static readonly IReadOnlySet<string> NeverNow =
        new HashSet<string> { "done", "verified" };

    public static bool IsNow(string status, bool blocked, DateTimeOffset updated, DateTimeOffset now) =>
        !NeverNow.Contains(status)
        && (ActiveStatuses.Contains(status)
            || blocked
            || now - updated <= RecentWindow);
}
