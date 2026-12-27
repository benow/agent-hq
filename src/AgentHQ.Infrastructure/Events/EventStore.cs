using System.Text.Json;
using Dapper;
using AgentHQ.Core.Events;

namespace AgentHQ.Infrastructure.Events;

/// <summary>
/// The events table is the durable SSE log: append returns the seq; SSE replay reads rows
/// above Last-Event-ID; the poll form (sinceSeq) reads the same rows as JSON.
/// </summary>
public sealed class EventStore : IEventStore
{
    private readonly AgentHqDb _db;
    private readonly Serilog.ILogger _log;

    public EventStore(AgentHqDb db, Serilog.ILogger? logger = null)
    {
        _db = db;
        _log = (logger ?? Serilog.Log.ForContext<EventStore>()).ForContext("Subsystem", "events");
    }

    public event Func<AgentHqEvent, Task>? Published;

    public async Task<AgentHqEvent> AppendAsync(string type, object payload, CancellationToken ct = default)
    {
        var at = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(payload, AgentHqEvent.JsonOpts);
        await using var conn = _db.Open();
        var seq = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO events (type, payload, at) VALUES (@type, @payload, @at); SELECT last_insert_rowid();",
            new { type, payload = json, at = at.ToUnixTimeMilliseconds() });
        var enriched = AgentHqEvent.EnrichPayloadJson(json, seq, type, at);
        if (enriched != json)
            await conn.ExecuteAsync("UPDATE events SET payload = @payload WHERE seq = @seq",
                new { payload = enriched, seq });
        return await PublishedAfterCommitAsync(seq, type, enriched, at);
    }

    /// <summary>
    /// Appends inside the caller's transaction, so the event commits or rolls back with the row
    /// it describes (the Exchange writes item row + event atomically). Subscribers are notified
    /// after the caller commits — call <see cref="PublishedAfterCommitAsync"/> with the returned
    /// event, or accept that a rolled-back event must never reach a subscriber.
    /// </summary>
    public async Task<AgentHqEvent> AppendAsync(string type, object payload, System.Data.Common.DbTransaction tx,
        CancellationToken ct = default)
    {
        var at = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(payload, AgentHqEvent.JsonOpts);
        var seq = await tx.Connection!.ExecuteScalarAsync<long>(
            "INSERT INTO events (type, payload, at) VALUES (@type, @payload, @at); SELECT last_insert_rowid();",
            new { type, payload = json, at = at.ToUnixTimeMilliseconds() }, tx);
        var enriched = AgentHqEvent.EnrichPayloadJson(json, seq, type, at);
        if (enriched != json)
            await tx.Connection!.ExecuteAsync("UPDATE events SET payload = @payload WHERE seq = @seq",
                new { payload = enriched, seq }, tx);
        return new AgentHqEvent(seq, type, JsonSerializer.Deserialize<JsonElement>(enriched), at);
    }

    /// <summary>Announces an already-appended event to live subscribers (post-commit).</summary>
    public async Task<AgentHqEvent> PublishedAfterCommitAsync(AgentHqEvent evt)
    {
        _log.Information("event.append seq={Seq} type={Type}", evt.Seq, evt.Type);
        if (Published is not null)
            foreach (var handler in Published.GetInvocationList())
                await ((Func<AgentHqEvent, Task>)handler)(evt);
        return evt;
    }

    private Task<AgentHqEvent> PublishedAfterCommitAsync(long seq, string type, string json, DateTimeOffset at) =>
        PublishedAfterCommitAsync(new AgentHqEvent(seq, type, JsonSerializer.Deserialize<JsonElement>(json), at));

    /// <summary>
    /// Rows above <paramref name="sinceSeq"/>. The default limit is high on purpose: a catch-up
    /// read (SSE replay, sinceSeq poll) must reach the current position in one call, or a client
    /// that reconnects with a small window would silently resume far behind live.
    /// </summary>
    public async Task<IReadOnlyList<AgentHqEvent>> ReadSinceAsync(long sinceSeq, IReadOnlyList<string>? types = null, int limit = 100_000)
    {
        await using var conn = _db.Open();
        var sql = "SELECT seq, type, payload, at FROM events WHERE seq > @sinceSeq";
        if (types is { Count: > 0 })
            sql += " AND type IN @types";
        sql += " ORDER BY seq LIMIT @limit";
        var rows = await conn.QueryAsync<(long seq, string type, string payload, long at)>(
            sql, new { sinceSeq, types, limit });
        return rows.Select(r => new AgentHqEvent(r.seq, r.type,
            JsonSerializer.Deserialize<JsonElement>(r.payload),
            DateTimeOffset.FromUnixTimeMilliseconds(r.at))).ToList();
    }

    /// <summary>Events with at in the half-open window [fromMs, toMs), optionally filtered by
    /// type (plan-report-metadata R7 daily digest).</summary>
    public async Task<IReadOnlyList<AgentHqEvent>> ReadRangeAsync(long fromMs, long toMs,
        IReadOnlyList<string>? types = null, int limit = 100_000)
    {
        await using var conn = _db.Open();
        var sql = "SELECT seq, type, payload, at FROM events WHERE at >= @fromMs AND at < @toMs";
        if (types is { Count: > 0 })
            sql += " AND type IN @types";
        sql += " ORDER BY at, seq LIMIT @limit";
        var rows = await conn.QueryAsync<(long seq, string type, string payload, long at)>(
            sql, new { fromMs, toMs, types, limit });
        return rows.Select(r => new AgentHqEvent(r.seq, r.type,
            JsonSerializer.Deserialize<JsonElement>(r.payload),
            DateTimeOffset.FromUnixTimeMilliseconds(r.at))).ToList();
    }

    public async Task<long> LastSeqAsync()
    {
        await using var conn = _db.Open();
        var seq = await conn.ExecuteScalarAsync<long?>("SELECT MAX(seq) FROM events");
        return seq ?? 0;
    }

    /// <summary>The oldest event seq at or after <paramref name="atMs"/>, or null when none is that
    /// recent. A consumer whose cursor is below it has fallen out of the replay window.</summary>
    public async Task<long?> OldestSeqSinceAsync(long atMs)
    {
        await using var conn = _db.Open();
        return await conn.ExecuteScalarAsync<long?>(
            "SELECT MIN(seq) FROM events WHERE at >= @atMs", new { atMs });
    }

    public async Task<int> PruneBuildProblemsAsync(long olderThanMs, int keepPerFingerprint)
    {
        await using var conn = _db.Open();
        var removed = await conn.ExecuteAsync(
            "DELETE FROM events WHERE type = 'build.problem' AND at < @olderThanMs",
            new { olderThanMs });
        // Fingerprint is a payload field (no step column on these rows); JSON1 is built into
        // the bundled SQLite. '' groups rows whose payload carries no fingerprint.
        var fingerprints = (await conn.QueryAsync<string>(
            @"SELECT DISTINCT COALESCE(json_extract(payload, '$.fingerprint'), '')
              FROM events WHERE type = 'build.problem'")).ToList();
        foreach (var fp in fingerprints)
        {
            removed += await conn.ExecuteAsync(
                @"DELETE FROM events WHERE type = 'build.problem'
                    AND COALESCE(json_extract(payload, '$.fingerprint'), '') = @fp
                    AND seq NOT IN (
                      SELECT seq FROM events WHERE type = 'build.problem'
                        AND COALESCE(json_extract(payload, '$.fingerprint'), '') = @fp
                      ORDER BY seq DESC LIMIT @keep)",
                new { fp, keep = keepPerFingerprint });
        }
        _log.Information(
            "events.prune build.problem removed={Removed} olderThanMs={OlderThan} keepPerFingerprint={Keep}",
            removed, olderThanMs, keepPerFingerprint);
        return removed;
    }
}
