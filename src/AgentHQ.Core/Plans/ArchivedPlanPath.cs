namespace AgentHQ.Core.Plans;

/// <summary>
/// Pure path rules for the archived-plan close. A finished plan file lives under
/// <c>done/</c> or <c>archive/</c> directly below the repository's plans directory
/// (archive may nest). Live plans, <c>todo/</c>, and <c>lessons.md</c> are never finished.
/// </summary>
public static class ArchivedPlanPath
{
    /// <summary>Statuses a close may mark <c>done</c>: inactive work, plus already-done
    /// (re-point only). Active work and abandoned rows are refused.</summary>
    public static bool CanMarkDone(PlanStatus status) =>
        status is PlanStatus.Submitted or PlanStatus.Refining or PlanStatus.InReview
            or PlanStatus.Deferred or PlanStatus.Done;

    public static bool IsActiveWork(PlanStatus status) =>
        status is PlanStatus.Implementing or PlanStatus.Implemented or PlanStatus.Verifying
            or PlanStatus.Fixing or PlanStatus.Verified;

    /// <summary>True when <paramref name="relativeToPlansDir"/> sits under <c>done/</c> or
    /// <c>archive/</c>. Separators are normalised; the check is case-insensitive.</summary>
    public static bool IsArchivedRelativeToPlansDir(string? relativeToPlansDir)
    {
        var rel = Normalize(relativeToPlansDir);
        if (rel.Length == 0) return false;
        if (rel.Equals("lessons.md", StringComparison.OrdinalIgnoreCase)) return false;
        return rel.StartsWith("done/", StringComparison.OrdinalIgnoreCase)
            || rel.StartsWith("archive/", StringComparison.OrdinalIgnoreCase);
    }

    public static string Normalize(string? path) =>
        (path ?? "").Replace('\\', '/').Trim().Trim('/');
}
