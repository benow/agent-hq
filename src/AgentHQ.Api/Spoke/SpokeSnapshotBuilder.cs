using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Stores;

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
            planRows.Select(p => new SnapshotPlan(
                JsonSerializer.SerializeToElement(p, Dtos.Json), readFile(p.FilePath) ?? "")).ToArray(),
            history.ToArray(),
            (await sessions.ListAsync()).Select(s => JsonSerializer.SerializeToElement(s, Dtos.Json)).ToArray(),
            lessons.ToArray(),
            tail.Select(e => new EventDelta(e.Seq, e.Type, e.At, ActorOf(e), workerId, e.Payload)).ToArray());
        return (snapshot, watermark);
    }

    private static string ActorOf(AgentHqEvent evt)
    {
        if (evt.Payload.ValueKind == JsonValueKind.Object
            && evt.Payload.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String)
            return a.GetString() ?? "";
        return "";
    }
}
