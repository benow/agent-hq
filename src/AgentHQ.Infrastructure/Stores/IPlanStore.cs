using AgentHQ.Core.Plans;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>Plan registration, content, dependencies, blocks, history and lessons index.
/// Implemented for SQLite (spoke) and PostgreSQL (hub) — the SQL is never shared.</summary>
public interface IPlanStore
{
    Task<PlanRow> InsertAsync(PlanRow plan);
    Task<PlanRow?> GetAsync(string id);
    Task<PlanRow?> GetBySlugAsync(string repositoryId, string slug);
    Task<IReadOnlyList<PlanRow>> ListAsync(string? repoId = null, string? status = null,
        bool? ready = null, bool? blocked = null, bool? now = null);
    Task<bool> SlugTakenAsync(string repositoryId, string slug);
    Task<PlanRow?> FindBySlugAsync(string repositoryId, string slug);
    Task<PlanRow?> FindByFilePathAsync(string repositoryId, string filePath);
    Task<PlanRow?> RepointAsync(string id, string filePath, string contentHash, PlanProgress progress);
    Task DeleteAsync(string id);
    Task<IReadOnlyList<PlanRow>> DependentsAsync(string planId);
    Task<IReadOnlyList<PlanRow>> ResolveFileArgAsync(RepositoryRow repo, string fileArg);
    Task<PlanRow?> UpdateContentAsync(string id, string contentHash, PlanProgress progress, bool externalEdit);
    /// <summary>
    /// First-index bootstrap: records content_hash/progress on a row whose content_hash is
    /// still empty WITHOUT touching updated_at or version (and the watcher emits no
    /// plan.updated event) — indexing an existing file is not an external edit. Compare-and-set
    /// on the empty hash; returns the row as indexed, or null when the row already had a hash.
    /// </summary>
    Task<PlanRow?> IndexContentAsync(string id, string contentHash, PlanProgress progress);
    /// <summary>
    /// Re-index a drifted content_hash/progress WITHOUT touching updated_at or version (the
    /// caller emits no event): a stale hash whose visible progress is unchanged is bookkeeping,
    /// not an edit. Compare-and-set on the current hash; returns the row, or null when the hash
    /// already matches.
    /// </summary>
    Task<PlanRow?> ReindexContentAsync(string id, string contentHash, PlanProgress progress);
    Task UpdateMetaAsync(string id, long? priority = null, string? sessionExternalId = null);
    /// <summary>Fills a plan's terse description only while it is empty/null (dashboard-evidence-
    /// and-filters R1): creation and re-index may derive a fallback, but an explicit description
    /// is never overwritten. Compare-and-set on emptiness; returns the row when it wrote.</summary>
    Task<PlanRow?> SetDescriptionIfEmptyAsync(string id, string description);
    /// <summary>Applies an explicit metadata patch (plan-report-metadata R2-R4): only supplied
    /// fields change; empty values clear. Does not bump updated_at (metadata is not an edit).</summary>
    Task<PlanRow?> UpdateMetadataAsync(string id, PlanMetadataPatch patch);
    /// <summary>Records supplied done-state facts (R5). Null arguments leave the existing value
    /// untouched; leaving verified/done clears the terminal-only facts in SetStatusAsync.</summary>
    Task<PlanRow?> SetOutcomeAsync(string id, string? verifiedBy, long? verifiedAtMs,
        string? landedSha, string? deployedSha, string? deployRunId, long? doneAtMs);
    /// <summary>Marks whether the plan's done-state facts were backfilled after done
    /// (report-evidence). A native done transition resets it to false; a post-done outcome
    /// call sets it true.</summary>
    Task SetFactsBackfilledAsync(string id, bool backfilled);
    Task SetStatusAsync(string id, string status);

    /// <summary>Records deterministic evidence gaps detected at done time (report-evidence).
    /// Idempotent per (plan_id, kind): an existing row is left unchanged.</summary>
    Task RecordEvidenceGapsAsync(string planId, IReadOnlyList<PlanEvidenceGapInfo> gaps,
        string? recordedBy, string actorHarness);
    /// <summary>Clears a plan's evidence gaps: a reopened plan (leaving done) drops the
    /// previous done state's gaps, and a fresh done transition re-detects them.</summary>
    Task ClearEvidenceGapsAsync(string planId);
    /// <summary>Evidence gaps for one plan, or for every plan when planId is null. Ordered
    /// deterministically by plan id then kind.</summary>
    Task<IReadOnlyList<PlanEvidenceGapRow>> EvidenceGapsAsync(string? planId = null);
    /// <summary>
    /// Takes the implement claim (agent-hq-collision-guards R1), first writer wins: the
    /// write lands only when there is no live claim, the claim is already this holder's
    /// (re-entry refreshes it), or the existing claim is stale (claimed_at at or before
    /// <paramref name="staleBeforeMs"/>). Returns false when another session holds a live
    /// claim — the caller reads the row to name the holder in the refusal.
    /// </summary>
    Task<bool> ClaimAsync(string id, string claimedBy, long claimedAtMs, string? worktree,
        string? branch, long staleBeforeMs);
    /// <summary>
    /// Releases the claim: allowed for the holder, when no claim exists, or when the claim
    /// is stale (anyone may release it with a note). Returns false when a fresh claim is
    /// held by someone else.
    /// </summary>
    Task<bool> ReleaseClaimAsync(string id, string? claimedBy, long staleBeforeMs);
    /// <summary>Replaces the declared write scope (canonical JSON array or null = undeclared).</summary>
    Task<PlanRow?> SetWriteScopeAsync(string id, string? writeScopeJson);
    /// <summary>Adoption bootstrap: backdate a freshly registered row to its file's mtime
    /// (created_at keeps the earlier value; no history row — adoption is not a transition).</summary>
    Task StampTimesAsync(string id, long mtimeMs);
    Task SetBlockedAsync(string id, bool blocked, string? reason, string? waitingOn);
    Task SetImplementedByAsync(string id, string? sessionId);
    Task AddBlockAsync(string planId, string reason, string actor);
    Task ResolveOpenBlockAsync(string planId, string? resolution);
    Task AddHistoryAsync(HistoryRow row);
    Task<IReadOnlyList<HistoryRow>> HistoryAsync(string planId);
    Task<bool> AddDependencyAsync(string planId, string requiresPlanId);
    Task<IReadOnlyList<PlanRow>> DependenciesAsync(string planId);
    Task ClearDependenciesAsync(string planId);
    Task<IReadOnlyList<DependencyEdgeRow>> ListDependenciesAsync();
    Task<IReadOnlyList<PlanRow>> SupersessionsAsync(string planId);
    Task<IReadOnlyList<PlanRow>> SupersededByAsync(string planId);
    Task ReplaceSupersessionsAsync(string planId, IReadOnlyList<string> supersedesPlanIds);
    Task ReplaceSupersededByAsync(string planId, IReadOnlyList<string> supersederPlanIds);
    Task<IReadOnlyList<SupersessionRow>> ListSupersessionsAsync();
    Task UpsertLessonsAsync(string repositoryId, IReadOnlyList<LessonEntry> entries, string contentHash);
    Task<IReadOnlyList<LessonRow>> LessonsAsync(string repositoryId);
}
