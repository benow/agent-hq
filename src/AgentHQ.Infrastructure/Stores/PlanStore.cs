using AgentHQ.Models;
using Dapper;
using AgentHQ.Core.Plans;

namespace AgentHQ.Infrastructure.Stores;

public sealed class PlanStore : IPlanStore
{
    private readonly AgentHqDb _db;

    public PlanStore(AgentHqDb db) => _db = db;

    public async Task<PlanRow> InsertAsync(PlanRow plan)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            @"INSERT INTO plans (id, slug, name, description, repository_id, file_path, status, priority, is_blocked,
                  content_hash, checked, total, version, created_at, updated_at, finished_at,
                  claimed_by, claimed_at, claim_worktree, claim_branch, write_scope,
                  title, summary, user_impact, origin, waiting_on, landed_sha, deployed_sha,
                  deploy_run_id, verified_by, verified_at, done_at)
              VALUES (@Id, @Slug, @Name, @Description, @RepositoryId, @FilePath, @Status, @Priority, @IsBlocked,
                  @ContentHash, @Checked, @Total, @Version, @CreatedAt, @UpdatedAt, @FinishedAt,
                  @ClaimedBy, @ClaimedAt, @ClaimWorktree, @ClaimBranch, @WriteScope,
                  @Title, @Summary, @UserImpact, @Origin, @WaitingOn, @LandedSha, @DeployedSha,
                  @DeployRunId, @VerifiedBy, @VerifiedAt, @DoneAt)",
            new
            {
                plan.Id, plan.Slug, plan.Name, Description = plan.Description ?? "",
                plan.RepositoryId, plan.FilePath, plan.Status,
                plan.Priority, plan.IsBlocked, plan.ContentHash, plan.Checked, plan.Total,
                plan.Version, plan.CreatedAt, plan.UpdatedAt, plan.FinishedAt,
                plan.ClaimedBy, plan.ClaimedAt, plan.ClaimWorktree, plan.ClaimBranch, plan.WriteScope,
                plan.Title, plan.Summary, plan.UserImpact, plan.Origin, plan.WaitingOn,
                plan.LandedSha, plan.DeployedSha, plan.DeployRunId, plan.VerifiedBy,
                plan.VerifiedAt, plan.DoneAt
            });
        return plan;
    }

    public async Task<PlanRow?> GetAsync(string id)
    {
        await using var conn = _db.Open();
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @id", new { id });
    }

    public async Task<PlanRow?> GetBySlugAsync(string repositoryId, string slug)
    {
        await using var conn = _db.Open();
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE repository_id = @repositoryId AND slug = @slug",
            new { repositoryId, slug });
    }

    public async Task<IReadOnlyList<PlanRow>> ListAsync(string? repoId = null, string? status = null,
        bool? ready = null, bool? blocked = null, bool? now = null)
    {
        await using var conn = _db.Open();
        var sql = "SELECT " + Columns.Plan + " FROM plans WHERE 1=1";
        if (repoId is not null) sql += " AND repository_id = @repoId";
        if (status is not null) sql += " AND status = @status";
        if (blocked is not null) sql += " AND is_blocked = @blockedVal";
        sql += " ORDER BY priority DESC, updated_at DESC";
        var rows = (await conn.QueryAsync<PlanRow>(sql,
            new { repoId, status, blockedVal = blocked == true ? 1 : 0 })).ToList();

        if (ready == true)
        {
            var deps = (await conn.QueryAsync<(string planId, string requires)>(
                "SELECT plan_id, requires_plan_id FROM plan_dependencies")).ToLookup(d => d.planId);
            rows = rows.Where(p =>
                    p.Status == PlanStatusCodes.FromCode("in_review").Code() &&
                    !p.IsBlockedBool &&
                    deps[p.Id].All(d =>
                        conn.ExecuteScalar<string>("SELECT status FROM plans WHERE id = @id", new { id = d.requires })
                            is "verified" or "done"))
                .ToList();
        }
        if (now == true)
        {
            // One rule, from Core: the web UI's Now chip asks the server so the answer is
            // the live, testable definition — not a client-side re-derivation.
            var at = DateTimeOffset.UtcNow;
            rows = rows.Where(p => PlanNow.IsNow(p.Status, p.IsBlockedBool, p.Updated, at)).ToList();
        }
        return rows;
    }

    public async Task<bool> SlugTakenAsync(string repositoryId, string slug)
    {
        await using var conn = _db.Open();
        return await conn.ExecuteScalarAsync<bool>(
            "SELECT COUNT(1) FROM plans WHERE repository_id = @repositoryId AND slug = @slug",
            new { repositoryId, slug });
    }

    public async Task<PlanRow?> FindBySlugAsync(string repositoryId, string slug)
    {
        await using var conn = _db.Open();
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE repository_id = @repositoryId AND slug = @slug",
            new { repositoryId, slug });
    }

    public async Task<PlanRow?> FindByFilePathAsync(string repositoryId, string filePath)
    {
        await using var conn = _db.Open();
        var rows = (await conn.QueryAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE repository_id = @repositoryId",
            new { repositoryId })).ToList();
        var holders = rows.Where(r => PlanPathHolders.Same(r.FilePath, filePath)).ToList();
        return PlanPathHolders.Canonical(holders);
    }

    /// <summary>
    /// D11: moves the registration to another file. The slug is kept (it is the plan's identity
    /// in commands and history) and the content index is re-derived from the new file, without a
    /// version bump — this is identity bookkeeping, not an external edit.
    /// </summary>
    public async Task<PlanRow?> RepointAsync(string id, string filePath, string contentHash, PlanProgress progress)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            @"UPDATE plans SET file_path = @filePath, content_hash = @Hash, checked = @Checked,
                  total = @Total, updated_at = @Now
              WHERE id = @Id",
            new
            {
                Id = id,
                filePath,
                Hash = contentHash,
                Checked = progress.Checked,
                Total = progress.Total,
                Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    /// <summary>
    /// D11: removes a registration and everything keyed to it — history, dependencies (both
    /// directions), blocks — in one transaction. The plan file on disk is not touched.
    /// </summary>
    public async Task DeleteAsync(string id)
    {
        await using var conn = _db.Open();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("DELETE FROM plan_status_history WHERE plan_id = @id", new { id }, tx);
        await conn.ExecuteAsync("DELETE FROM plan_dependencies WHERE plan_id = @id OR requires_plan_id = @id",
            new { id }, tx);
        await conn.ExecuteAsync("DELETE FROM plan_blocks WHERE plan_id = @id", new { id }, tx);
        await conn.ExecuteAsync("DELETE FROM plan_supersessions WHERE plan_id = @id OR supersedes_plan_id = @id",
            new { id }, tx);
        await conn.ExecuteAsync("DELETE FROM plan_evidence_gaps WHERE plan_id = @id", new { id }, tx);
        await conn.ExecuteAsync("DELETE FROM plans WHERE id = @id", new { id }, tx);
        await tx.CommitAsync();
    }

    /// <summary>Plans that declare this one as a requirement (they will lose a resolution).</summary>
    public async Task<IReadOnlyList<PlanRow>> DependentsAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanRow>(
            "SELECT " + Columns.WithPrefix(Columns.Plan, "p.") + @" FROM plans p
              JOIN plan_dependencies d ON d.plan_id = p.id WHERE d.requires_plan_id = @planId",
            new { planId })).ToList();
    }

    /// <summary>Resolves the &lt;file&gt; argument of a /plan command against a repository:
    /// slug, then repo-relative path, then absolute path.</summary>
    public async Task<IReadOnlyList<PlanRow>> ResolveFileArgAsync(RepositoryRow repo, string fileArg)
    {
        await using var conn = _db.Open();
        var results = new List<PlanRow>();

        var bySlug = await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE repository_id = @repoId AND slug = @slug",
            new { repoId = repo.Id, slug = fileArg });
        if (bySlug is not null) results.Add(bySlug);

        var absCandidates = new List<string>();
        if (!Path.IsPathRooted(fileArg))
        {
            absCandidates.Add(Path.GetFullPath(Path.Combine(repo.RootPath, fileArg)));
            absCandidates.Add(Path.GetFullPath(Path.Combine(repo.RootPath, repo.PlansDir, fileArg)));
        }
        else
        {
            absCandidates.Add(Path.GetFullPath(fileArg));
        }
        foreach (var abs in absCandidates.Where(File.Exists).Distinct())
        {
            var byPath = await conn.QueryAsync<PlanRow>(
                "SELECT " + Columns.Plan + " FROM plans WHERE repository_id = @repoId AND file_path = @fp",
                new { repoId = repo.Id, fp = abs });
            results.AddRange(byPath);
        }

        return results.DistinctBy(p => p.Id).ToList();
    }

    /// <summary>
    /// Records the hash of the content the caller just wrote. Compare-and-set on the current
    /// hash: a burst of watcher events for one edit has the same hash every time, so only the
    /// first updates and bumps the version (self-writes pass externalEdit=false and never bump).
    /// Returns the row as updated (new version and progress), or null when nothing changed.
    /// </summary>
    public async Task<PlanRow?> UpdateContentAsync(string id, string contentHash, PlanProgress progress, bool externalEdit)
    {
        await using var conn = _db.Open();
        var updated = await conn.ExecuteAsync(
            @"UPDATE plans SET content_hash = @Hash, checked = @Checked, total = @Total,
                  version = version + @Bump, updated_at = @Now
              WHERE id = @Id AND content_hash != @Hash",
            new
            {
                Id = id,
                Hash = contentHash,
                Checked = progress.Checked,
                Total = progress.Total,
                Bump = externalEdit ? 1 : 0,
                Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
        if (updated == 0) return null;
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    public async Task<PlanRow?> IndexContentAsync(string id, string contentHash, PlanProgress progress)
    {
        await using var conn = _db.Open();
        var updated = await conn.ExecuteAsync(
            @"UPDATE plans SET content_hash = @Hash, checked = @Checked, total = @Total
              WHERE id = @Id AND (content_hash IS NULL OR content_hash = '')",
            new { Id = id, Hash = contentHash, Checked = progress.Checked, Total = progress.Total });
        if (updated == 0) return null;
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    public async Task<PlanRow?> ReindexContentAsync(string id, string contentHash, PlanProgress progress)
    {
        await using var conn = _db.Open();
        var updated = await conn.ExecuteAsync(
            @"UPDATE plans SET content_hash = @Hash, checked = @Checked, total = @Total
              WHERE id = @Id AND content_hash != @Hash",
            new { Id = id, Hash = contentHash, Checked = progress.Checked, Total = progress.Total });
        if (updated == 0) return null;
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    public async Task UpdateMetaAsync(string id, long? priority = null, string? sessionExternalId = null)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            @"UPDATE plans SET
                  priority = COALESCE(@priority, priority),
                  session_external_id = COALESCE(@sessionExternalId, session_external_id),
                  updated_at = @now
              WHERE id = @id",
            new { id, priority, sessionExternalId, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public async Task<PlanRow?> SetDescriptionIfEmptyAsync(string id, string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        await using var conn = _db.Open();
        var updated = await conn.ExecuteAsync(
            @"UPDATE plans SET description = @description
              WHERE id = @id AND (description IS NULL OR description = '')",
            new { id, description });
        if (updated == 0) return null;
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @id", new { id });
    }

    public async Task SetStatusAsync(string id, string status)
    {
        await using var conn = _db.Open();
        // finished_at is the activity dashboard's recently-finished clock: entering verified
        // or done records now; leaving either status clears it. The implement claim
        // (collision-guards R1) clears when the plan reaches done or abandoned — the holder
        // is finished or gone, so the ready queue must see the plan again without a stale
        // owner. One SQL shape, every caller.
        await conn.ExecuteAsync(
            @"UPDATE plans SET status = @status,
                  finished_at = CASE WHEN @status IN ('verified', 'done') THEN @now ELSE NULL END,
                  claimed_by = CASE WHEN @status IN ('done', 'abandoned') THEN NULL ELSE claimed_by END,
                  claimed_at = CASE WHEN @status IN ('done', 'abandoned') THEN NULL ELSE claimed_at END,
                  claim_worktree = CASE WHEN @status IN ('done', 'abandoned') THEN NULL ELSE claim_worktree END,
                  claim_branch = CASE WHEN @status IN ('done', 'abandoned') THEN NULL ELSE claim_branch END,
                  verified_by = CASE WHEN @status IN ('verified', 'done') THEN verified_by ELSE NULL END,
                  verified_at = CASE WHEN @status IN ('verified', 'done') THEN verified_at ELSE NULL END,
                  landed_sha = CASE WHEN @status = 'done' THEN landed_sha ELSE NULL END,
                  deployed_sha = CASE WHEN @status = 'done' THEN deployed_sha ELSE NULL END,
                  deploy_run_id = CASE WHEN @status = 'done' THEN deploy_run_id ELSE NULL END,
                  done_at = CASE WHEN @status = 'done' THEN done_at ELSE NULL END,
                  facts_backfilled = CASE WHEN @status = 'done' THEN facts_backfilled ELSE 0 END,
                  updated_at = @now
              WHERE id = @id",
            new { id, status, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public async Task SetFactsBackfilledAsync(string id, bool backfilled)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE plans SET facts_backfilled = @backfilled WHERE id = @id",
            new { id, backfilled = backfilled ? 1 : 0 });
    }

    public async Task RecordEvidenceGapsAsync(string planId, IReadOnlyList<PlanEvidenceGapInfo> gaps,
        string? recordedBy, string actorHarness)
    {
        if (gaps.Count == 0) return;
        await using var conn = _db.Open();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var gap in gaps)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO plan_evidence_gaps
                    (plan_id, kind, reason, detail, recorded_at, recorded_by, actor_harness)
                VALUES (@planId, @kind, @reason, @detail, @recordedAt, @recordedBy, @actorHarness)
                ON CONFLICT(plan_id, kind) DO NOTHING
                """,
                new
                {
                    planId, kind = gap.Kind, reason = gap.Reason, detail = gap.Detail,
                    recordedAt = now, recordedBy, actorHarness
                });
        }
    }

    public async Task ClearEvidenceGapsAsync(string planId)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync("DELETE FROM plan_evidence_gaps WHERE plan_id = @planId", new { planId });
    }

    public async Task<IReadOnlyList<PlanEvidenceGapRow>> EvidenceGapsAsync(string? planId = null)
    {
        await using var conn = _db.Open();
        var sql = "SELECT " + Columns.EvidenceGap + " FROM plan_evidence_gaps";
        if (planId is not null) sql += " WHERE plan_id = @planId";
        sql += " ORDER BY plan_id, kind";
        return (await conn.QueryAsync<PlanEvidenceGapRow>(sql, new { planId })).ToList();
    }

    /// <summary>First-writer-wins claim (collision-guards R1). The conditional UPDATE is the
    /// concurrency rule: two concurrent callers can both run the statement, but only the one
    /// whose predicate holds (no live claim / own claim / stale claim) writes, so exactly one
    /// of two racing sessions wins and the loser reads the holder from the row. Time params
    /// carry unit suffixes (@AtMs/@StaleBeforeMs) per the keyword-column binding trap.</summary>
    public async Task<bool> ClaimAsync(string id, string claimedBy, long claimedAtMs,
        string? worktree, string? branch, long staleBeforeMs)
    {
        await using var conn = _db.Open();
        var written = await conn.ExecuteAsync(
            @"UPDATE plans SET claimed_by = @By, claimed_at = @AtMs, claim_worktree = @Worktree,
                  claim_branch = @Branch, updated_at = @NowMs
              WHERE id = @Id
                AND (claimed_by IS NULL OR claimed_by = '' OR claimed_by = @By
                     OR claimed_at IS NULL OR claimed_at <= @StaleBeforeMs)",
            new
            {
                Id = id, By = claimedBy, AtMs = claimedAtMs, Worktree = worktree, Branch = branch,
                NowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), StaleBeforeMs = staleBeforeMs
            });
        return written > 0;
    }

    public async Task<bool> ReleaseClaimAsync(string id, string? claimedBy, long staleBeforeMs)
    {
        await using var conn = _db.Open();
        var written = await conn.ExecuteAsync(
            @"UPDATE plans SET claimed_by = NULL, claimed_at = NULL, claim_worktree = NULL,
                  claim_branch = NULL, updated_at = @NowMs
              WHERE id = @Id
                AND (claimed_by IS NULL OR claimed_by = @By
                     OR claimed_at IS NULL OR claimed_at <= @StaleBeforeMs)",
            new
            {
                Id = id, By = claimedBy,
                NowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), StaleBeforeMs = staleBeforeMs
            });
        return written > 0;
    }

    public async Task<PlanRow?> SetWriteScopeAsync(string id, string? writeScopeJson)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE plans SET write_scope = @Scope, updated_at = @NowMs WHERE id = @Id",
            new { Id = id, Scope = writeScopeJson, NowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    /// <summary>The adopt CLI's mtime backdate, shared with the watcher adoption path
    /// (one SQL shape, both callers): created_at keeps the earlier value, updated_at becomes
    /// the file's mtime.</summary>
    public async Task StampTimesAsync(string id, long mtimeMs)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE plans SET created_at = MIN(created_at, @mtimeMs), updated_at = @mtimeMs WHERE id = @id",
            new { id, mtimeMs });
    }

    public async Task SetBlockedAsync(string id, bool blocked, string? reason, string? waitingOn)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE plans SET is_blocked = @blocked, blocked_reason = @reason, waiting_on = @waitingOn, updated_at = @now WHERE id = @id",
            new { id, blocked = blocked ? 1 : 0, reason, waitingOn, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public async Task SetImplementedByAsync(string id, string? sessionId)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE plans SET implemented_by_session_id = @sessionId, updated_at = @now WHERE id = @id",
            new { id, sessionId, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public async Task AddBlockAsync(string planId, string reason, string actor)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "INSERT INTO plan_blocks (plan_id, reason, blocked_at, actor) VALUES (@planId, @reason, @at, @actor)",
            new { planId, reason, actor, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public async Task ResolveOpenBlockAsync(string planId, string? resolution)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            @"UPDATE plan_blocks SET unblocked_at = @at, resolution = @resolution
              WHERE plan_id = @planId AND unblocked_at IS NULL",
            new { planId, resolution, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public async Task AddHistoryAsync(HistoryRow row)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            @"INSERT INTO plan_status_history (plan_id, from_status, to_status, actor_type, actor_session_id,
                  actor_harness, command, git_head, note, separation_of_duties_warning, via_shortcut, at)
              VALUES (@PlanId, @FromStatus, @ToStatus, @ActorType, @ActorSessionId, @ActorHarness,
                  @Command, @GitHead, @Note, @SodWarning, @ViaShortcut, @At)",
            new
            {
                row.PlanId, row.FromStatus, row.ToStatus, row.ActorType, row.ActorSessionId,
                ActorHarness = string.IsNullOrWhiteSpace(row.ActorHarness) ? "unknown" : row.ActorHarness,
                row.Command, row.GitHead, row.Note,
                SodWarning = row.SodWarning ? 1 : 0,
                ViaShortcut = row.ViaShortcutBool ? 1 : 0,
                At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
    }

    public async Task<IReadOnlyList<HistoryRow>> HistoryAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<HistoryRow>(
            "SELECT " + Columns.History + " FROM plan_status_history WHERE plan_id = @planId ORDER BY seq", new { planId })).ToList();
    }

    public async Task<bool> AddDependencyAsync(string planId, string requiresPlanId)
    {
        if (planId == requiresPlanId) return false;
        await using var conn = _db.Open();
        // Cycle check: does requiresPlanId (transitively) require planId already? Adding
        // planId → requiresPlanId would then close the chain into a loop.
        var cycle = await conn.ExecuteScalarAsync<long>(
            @"WITH RECURSIVE chain(x) AS (
                  SELECT @requiresPlanId
                  UNION
                  SELECT pd.requires_plan_id FROM plan_dependencies pd JOIN chain ON pd.plan_id = chain.x
              )
              SELECT COUNT(1) FROM chain WHERE x = @planId", new { planId, requiresPlanId });
        if (cycle > 0) return false;
        var inserted = await conn.ExecuteAsync(
            "INSERT OR IGNORE INTO plan_dependencies (plan_id, requires_plan_id) VALUES (@planId, @requiresPlanId)",
            new { planId, requiresPlanId });
        return inserted > 0;
    }

    public async Task<IReadOnlyList<PlanRow>> DependenciesAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanRow>(
            "SELECT " + Columns.WithPrefix(Columns.Plan, "p.") + @" FROM plans p JOIN plan_dependencies d ON d.requires_plan_id = p.id
              WHERE d.plan_id = @planId", new { planId })).ToList();
    }

    public async Task<PlanRow?> UpdateMetadataAsync(string id, PlanMetadataPatch patch)
    {
        await using var conn = _db.Open();
        var sets = new List<string>();
        var p = new DynamicParameters();
        p.Add("Id", id);
        void Add(string column, string param, object? value)
        {
            sets.Add($"{column} = @{param}");
            p.Add(param, value);
        }
        if (patch.HasTitle) Add("title", "Title", string.IsNullOrWhiteSpace(patch.Title) ? null : patch.Title.Trim());
        if (patch.HasSummary) Add("summary", "Summary", string.IsNullOrWhiteSpace(patch.Summary) ? null : patch.Summary.Trim());
        if (patch.HasUserImpact) Add("user_impact", "UserImpact", string.IsNullOrWhiteSpace(patch.UserImpact) ? null : patch.UserImpact.Trim());
        if (patch.HasOrigin) Add("origin", "Origin", string.IsNullOrWhiteSpace(patch.Origin) ? null : patch.Origin.Trim());
        if (patch.HasWaitingOn) Add("waiting_on", "WaitingOn", string.IsNullOrWhiteSpace(patch.WaitingOn) ? null : patch.WaitingOn.Trim());
        if (sets.Count > 0)
            await conn.ExecuteAsync($"UPDATE plans SET {string.Join(", ", sets)} WHERE id = @Id", p);
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    public async Task<PlanRow?> SetOutcomeAsync(string id, string? verifiedBy, long? verifiedAtMs,
        string? landedSha, string? deployedSha, string? deployRunId, long? doneAtMs)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            @"UPDATE plans SET
                  verified_by = COALESCE(@VerifiedBy, verified_by),
                  verified_at = COALESCE(@VerifiedAtMs, verified_at),
                  landed_sha = COALESCE(@LandedSha, landed_sha),
                  deployed_sha = COALESCE(@DeployedSha, deployed_sha),
                  deploy_run_id = COALESCE(@DeployRunId, deploy_run_id),
                  done_at = COALESCE(@DoneAtMs, done_at)
              WHERE id = @Id",
            new
            {
                Id = id, VerifiedBy = verifiedBy, VerifiedAtMs = verifiedAtMs,
                LandedSha = landedSha, DeployedSha = deployedSha, DeployRunId = deployRunId,
                DoneAtMs = doneAtMs
            });
        return await conn.QuerySingleOrDefaultAsync<PlanRow>(
            "SELECT " + Columns.Plan + " FROM plans WHERE id = @Id", new { Id = id });
    }

    public async Task ClearDependenciesAsync(string planId)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync("DELETE FROM plan_dependencies WHERE plan_id = @planId", new { planId });
    }

    public async Task<IReadOnlyList<DependencyEdgeRow>> ListDependenciesAsync()
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<DependencyEdgeRow>(
            "SELECT plan_id AS PlanId, requires_plan_id AS RequiresPlanId FROM plan_dependencies")).ToList();
    }

    public async Task<IReadOnlyList<PlanRow>> SupersessionsAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanRow>(
            "SELECT " + Columns.WithPrefix(Columns.Plan, "p.") + @" FROM plans p
              JOIN plan_supersessions s ON s.supersedes_plan_id = p.id WHERE s.plan_id = @planId",
            new { planId })).ToList();
    }

    public async Task<IReadOnlyList<PlanRow>> SupersededByAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanRow>(
            "SELECT " + Columns.WithPrefix(Columns.Plan, "p.") + @" FROM plans p
              JOIN plan_supersessions s ON s.plan_id = p.id WHERE s.supersedes_plan_id = @planId",
            new { planId })).ToList();
    }

    public async Task ReplaceSupersessionsAsync(string planId, IReadOnlyList<string> supersedesPlanIds)
    {
        await using var conn = _db.Open();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("DELETE FROM plan_supersessions WHERE plan_id = @planId", new { planId }, tx);
        foreach (var id in supersedesPlanIds.Distinct(StringComparer.Ordinal))
        {
            if (id == planId) continue;
            await conn.ExecuteAsync(
                "INSERT OR IGNORE INTO plan_supersessions (plan_id, supersedes_plan_id) VALUES (@planId, @supersedesPlanId)",
                new { planId, supersedesPlanId = id }, tx);
        }
        await tx.CommitAsync();
    }

    public async Task ReplaceSupersededByAsync(string planId, IReadOnlyList<string> supersederPlanIds)
    {
        await using var conn = _db.Open();
        await using var tx = await conn.BeginTransactionAsync();
        // Edge convention: (plan_id = the superseder, supersedes_plan_id = the superseded).
        // Replacing "this plan is superseded by X" therefore deletes edges pointing AT this
        // plan and inserts X -> this plan (the old code inserted this plan -> X, reversing
        // the relation and leaving supersededBy empty).
        await conn.ExecuteAsync("DELETE FROM plan_supersessions WHERE supersedes_plan_id = @planId", new { planId }, tx);
        foreach (var id in supersederPlanIds.Distinct(StringComparer.Ordinal))
        {
            if (id == planId) continue;
            await conn.ExecuteAsync(
                "INSERT OR IGNORE INTO plan_supersessions (plan_id, supersedes_plan_id) VALUES (@supersedesPlanId, @planId)",
                new { planId, supersedesPlanId = id }, tx);
        }
        await tx.CommitAsync();
    }

    public async Task<IReadOnlyList<SupersessionRow>> ListSupersessionsAsync()
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<SupersessionRow>(
            "SELECT plan_id AS PlanId, supersedes_plan_id AS SupersedesPlanId FROM plan_supersessions")).ToList();
    }

    public async Task UpsertLessonsAsync(string repositoryId, IReadOnlyList<AgentHQ.Core.Plans.LessonEntry> entries, string contentHash)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync("DELETE FROM lessons WHERE repository_id = @RepoId", new { RepoId = repositoryId });
        foreach (var e in entries)
        {
            await conn.ExecuteAsync(
                @"INSERT INTO lessons (repository_id, entry_id, title, category, source_plan_id, content_hash, first_seen_at)
                  VALUES (@RepoId, @EntryId, @Title, @Category, @SourcePlanId, @Hash, @Now)",
                Params(
                    ("RepoId", repositoryId), ("EntryId", e.EntryId), ("Title", e.Title),
                    ("Category", e.Category), ("SourcePlanId", e.SourcePlanId),
                    ("Hash", contentHash),
                    ("Now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
        }
    }

    private static DynamicParameters Params(params (string Name, object? Value)[] pairs)
    {
        var p = new DynamicParameters();
        var sqlite = p;
        foreach (var (name, value) in pairs) sqlite.Add(name, value);
        return sqlite;
    }

    public async Task<IReadOnlyList<LessonRow>> LessonsAsync(string repositoryId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<LessonRow>(
            "SELECT " + Columns.Lesson + " FROM lessons WHERE repository_id = @RepoId ORDER BY entry_id",
            new { RepoId = repositoryId })).ToList();
    }

}
