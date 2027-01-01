using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Api.Spoke;

/// <summary>
/// Builds the bulk snapshot the spoke sends when the hub holds no state for it (first
/// pairing, or the hub was rebuilt). One snapshot = repos, plan projections AND their full
/// markdown (contract rule 5: rows and content travel together), history, sessions, lessons,
/// and the event tail. Rows serialize with the same camelCase policy the hub deserializes
/// into its Worker*Row shapes — the field names are shared by construction (both mirror the
/// same tables), which is why no mapping layer exists here.
/// </summary>
public sealed class SpokeSnapshotBuilder(IPlanStore plans, ISessionStore sessions,
    IRepositoryStore repos, IEventStore events, Func<string, string?> readFile,
    PlanProjectionService? projections = null)
{
    /// <summary>The tail rides in the snapshot so the hub's cursor lands exactly where the
    /// drain resumes. The tail and the returned watermark are cut at the same seq on
    /// purpose: the forwarder pins its drain cursor to the watermark after the hub accepts,
    /// so the accepted snapshot and the first post-snapshot batch can never overlap or gap.</summary>
    public async Task<(Snapshot Snapshot, long WatermarkSeq)> BuildAsync(string workerId, CancellationToken ct = default)
    {
        var repoRows = await repos.ListAsync();
        var planRows = await plans.ListAsync();
        // Phase 2b: effective envelopes are read from the configured repository's cache via
        // the service (startup/failure downgrade applied there); the builder never runs the
        // engine and never invents rows. Rows with no unique match stay NULL.
        var derived = projections is null
            ? null
            : await DerivedLookup.LoadAsync(projections, repoRows, ct);
        var gapsByPlan = (await plans.EvidenceGapsAsync())
            .GroupBy(g => g.PlanId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                g => JsonSerializer.Serialize(g.Select(r => new PlanEvidenceGapView(
                    r.Kind, r.Reason, r.Detail, r.Recorded, r.RecordedBy, r.ActorHarness)).ToList(),
                    Dtos.Json),
                StringComparer.Ordinal);
        var planElements = new List<SnapshotPlan>();
        foreach (var p in planRows)
        {
            var w = new WorkerPlanRow
            {
                Id = p.Id, Slug = p.Slug, Name = p.Name, Description = p.Description,
                RepositoryId = p.RepositoryId, FilePath = p.FilePath, Status = p.Status,
                Priority = p.Priority, IsBlocked = p.IsBlocked, BlockedReason = p.BlockedReason,
                SessionExternalId = p.SessionExternalId, ImplementedBySessionId = p.ImplementedBySessionId,
                ContentHash = p.ContentHash, Checked = p.Checked, Total = p.Total, Version = p.Version,
                CreatedAt = p.CreatedAt, UpdatedAt = p.UpdatedAt, FinishedAt = p.FinishedAt,
                ClaimedBy = p.ClaimedBy, ClaimedAt = p.ClaimedAt, ClaimWorktree = p.ClaimWorktree,
                ClaimBranch = p.ClaimBranch, WriteScope = p.WriteScope,
                Title = string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
                Summary = p.Summary, UserImpact = p.UserImpact, Origin = p.Origin,
                WaitingOn = p.WaitingOn, LandedSha = p.LandedSha, DeployedSha = p.DeployedSha,
                DeployRunId = p.DeployRunId, VerifiedBy = p.VerifiedBy, VerifiedAt = p.VerifiedAt,
                DoneAt = p.DoneAt, FactsBackfilled = p.FactsBackfilled,
                DependsOn = SerializeLinks(await plans.DependenciesAsync(p.Id)),
                Unblocks = SerializeLinks(await plans.DependentsAsync(p.Id)),
                Supersedes = SerializeLinks(await plans.SupersessionsAsync(p.Id)),
                SupersededBy = SerializeLinks(await plans.SupersededByAsync(p.Id)),
                EvidenceGaps = gapsByPlan.GetValueOrDefault(p.Id),
                DerivedProjection = derived?.Match(p.RepositoryId, p.Slug, p.FilePath)
            };
            planElements.Add(new SnapshotPlan(
                JsonSerializer.SerializeToElement(w, Dtos.Json), readFile(p.FilePath) ?? ""));
        }
        var history = new List<JsonElement>();
        foreach (var plan in planRows)
            foreach (var row in await plans.HistoryAsync(plan.Id))
                history.Add(JsonSerializer.SerializeToElement(row, Dtos.Json));
        var lessons = new List<JsonElement>();
        foreach (var repo in repoRows)
            foreach (var row in await plans.LessonsAsync(repo.Id))
                lessons.Add(JsonSerializer.SerializeToElement(row, Dtos.Json));

        var watermark = await events.LastSeqAsync();
        var tail = (await events.ReadSinceAsync(0))
            .Where(e => e.Seq <= watermark).ToList();

        var snapshot = new Snapshot(
            repoRows.Select(r => new SnapshotRepo(
                Path.GetFileName(r.RootPath.TrimEnd('/')), r.RootPath)).ToArray(),
            planElements.ToArray(),
            history.ToArray(),
            (await sessions.ListAsync()).Select(s => JsonSerializer.SerializeToElement(s, Dtos.Json)).ToArray(),
            lessons.ToArray(),
            tail.Select(e => new EventDelta(e.Seq, e.Type, e.At, ActorOf(e), workerId, e.Payload)).ToArray());
        return (snapshot, watermark);
    }

    private static string? SerializeLinks(IReadOnlyList<PlanRow> rows) =>
        rows.Count == 0
            ? null
            : JsonSerializer.Serialize(rows.Select(r => new { id = r.Id, slug = r.Slug, status = r.Status }).ToList(), Dtos.Json);

    private static string ActorOf(AgentHqEvent evt)
    {
        if (evt.Payload.ValueKind == JsonValueKind.Object
            && evt.Payload.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String)
            return a.GetString() ?? "";
        return "";
    }

    /// <summary>Unique-match attachment (§C.2/§D.2): path first, then plan_id against the hub
    /// row's id/slug identity, then the hub slug against the engine stem. An ambiguous match
    /// returns null (no guess). Only rows for the configured repository are eligible.</summary>
    private sealed class DerivedLookup
    {
        private readonly string _repositoryId;
        private readonly string _repoRoot;
        private readonly IReadOnlyList<PlanProjectionEffectiveRow> _rows;

        private DerivedLookup(string repositoryId, string repoRoot,
            IReadOnlyList<PlanProjectionEffectiveRow> rows)
        {
            _repositoryId = repositoryId;
            _repoRoot = repoRoot;
            _rows = rows;
        }

        public static async Task<DerivedLookup?> LoadAsync(PlanProjectionService projections,
            IReadOnlyList<RepositoryRow> repoRows, CancellationToken ct)
        {
            var rows = await projections.GetEffectiveAsync(ct);
            if (rows.Count == 0) return null;
            var repositoryId = rows[0].RepositoryId;
            if (string.IsNullOrEmpty(repositoryId)) return null;
            var repo = repoRows.FirstOrDefault(r => string.Equals(r.Id, repositoryId, StringComparison.Ordinal));
            if (repo is null || string.IsNullOrWhiteSpace(repo.RootPath)) return null;
            return new DerivedLookup(repositoryId, repo.RootPath, rows);
        }

        public string? Match(string repositoryId, string slug, string filePath)
        {
            if (!string.Equals(repositoryId, _repositoryId, StringComparison.Ordinal)) return null;
            var relative = NormalizeRepoRelative(_repoRoot, filePath);
            if (relative is not null)
            {
                var byPath = _rows.Where(r => string.Equals(NormalizeEnginePath(r.PlanFile), relative,
                    StringComparison.Ordinal)).ToList();
                if (byPath.Count == 1) return byPath[0].ProjectionJson;
                if (byPath.Count > 1) return null; // ambiguous path match: never guess
            }

            if (!string.IsNullOrEmpty(slug))
            {
                // The engine's plan_id is the Plan-Id header or unambiguous stem; the hub row's
                // slug is its stem identity. Match either against plan_id, only when unique.
                var byIdentity = _rows.Where(r =>
                    string.Equals(r.PlanId, slug, StringComparison.OrdinalIgnoreCase)).ToList();
                if (byIdentity.Count == 1) return byIdentity[0].ProjectionJson;
                if (byIdentity.Count > 1) return null;

                var byStem = _rows.Where(r => string.Equals(EngineStem(r.PlanFile), slug,
                    StringComparison.OrdinalIgnoreCase)).ToList();
                if (byStem.Count == 1) return byStem[0].ProjectionJson;
                if (byStem.Count > 1) return null;
            }
            return null;
        }

        private static string? NormalizeRepoRelative(string repoRoot, string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            try
            {
                var root = Path.GetFullPath(repoRoot).TrimEnd('/', '\\');
                var full = Path.GetFullPath(filePath);
                var relative = Path.GetRelativePath(root, full);
                if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)) return null;
                return NormalizeEnginePath(relative);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        private static string NormalizeEnginePath(string path)
        {
            var normalized = path.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
            return normalized.TrimStart('/');
        }

        private static string EngineStem(string planFile)
        {
            var normalized = NormalizeEnginePath(planFile);
            return Path.GetFileNameWithoutExtension(normalized);
        }
    }
}
