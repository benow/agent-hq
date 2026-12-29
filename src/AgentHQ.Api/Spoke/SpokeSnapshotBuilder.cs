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
    IRepositoryStore repos, IEventStore events, Func<string, string?> readFile)
{
    /// <summary>The tail rides in the snapshot so the hub's cursor lands exactly where the
    /// drain resumes. The tail and the returned watermark are cut at the same seq on
    /// purpose: the forwarder pins its drain cursor to the watermark after the hub accepts,
    /// so the accepted snapshot and the first post-snapshot batch can never overlap or gap.</summary>
    public async Task<(Snapshot Snapshot, long WatermarkSeq)> BuildAsync(string workerId, CancellationToken ct = default)
    {
        var repoRows = await repos.ListAsync();
        var planRows = await plans.ListAsync();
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
                EvidenceGaps = gapsByPlan.GetValueOrDefault(p.Id)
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
}
