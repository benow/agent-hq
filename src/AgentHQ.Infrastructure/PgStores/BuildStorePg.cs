using Dapper;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.PgStores;

/// <summary>PostgreSQL build-system store. Dialect ports: COALESCE, LIMIT/OFFSET prune.</summary>
public sealed class BuildStorePg : IBuildStore
{
    private readonly AgentHqPgDb _db;
    public BuildStorePg(AgentHqPgDb db) => _db = db;

    private const string EventCols = """
        id AS Id, step AS Step, phase AS Phase, session AS Session, sha AS Sha, host AS Host,
        resource AS Resource, ts AS Ts, duration_ms AS DurationMs, skipped AS Skipped, payload AS Payload
        """;
    private const string ProblemCols = """
        fingerprint AS Fingerprint, title AS Title, detail AS Detail, seen AS Seen,
        first_seen AS FirstSeen, last_seen AS LastSeen, resolved_at AS ResolvedAt
        """;

    public async Task UpsertSnapshotAsync(string payload, long collectedAt)
    {
        await using var conn = await _db.OpenAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO build_snapshot (id, payload, collected_at) VALUES (1, @payload, @collectedAt)
            ON CONFLICT(id) DO UPDATE SET payload = excluded.payload, collected_at = excluded.collected_at
            """,
            new { payload, collectedAt });
    }

    public async Task<BuildSnapshotRow?> GetSnapshotAsync()
    {
        await using var conn = await _db.OpenAsync();
        return await conn.QuerySingleOrDefaultAsync<BuildSnapshotRow>(
            "SELECT payload AS Payload, collected_at AS CollectedAt FROM build_snapshot WHERE id = 1");
    }

    public async Task InsertEventAsync(BuildStepEventRow row)
    {
        await using var conn = await _db.OpenAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO build_step_events (step, phase, session, sha, host, resource, ts, duration_ms, skipped, payload)
            VALUES (@Step, @Phase, @Session, @Sha, @Host, @Resource, @Ts, @DurationMs, @Skipped, @Payload)
            """, row);
    }

    public async Task<IReadOnlyList<BuildStepEventRow>> ListEventsAsync(string? step = null, int limit = 2000)
    {
        await using var conn = await _db.OpenAsync();
        var sql = "SELECT " + EventCols + " FROM build_step_events";
        if (!string.IsNullOrEmpty(step)) sql += " WHERE step = @step";
        sql += " ORDER BY ts DESC, id DESC LIMIT @limit";
        return (await conn.QueryAsync<BuildStepEventRow>(sql, new { step, limit })).ToList();
    }

    public async Task<IReadOnlyList<BuildStepEventRow>> ListOpenStartsAsync()
    {
        await using var conn = await _db.OpenAsync();
        // Same FIFO walk as SQLite BuildStore. Do not restore NOT EXISTS.
        var rows = await conn.QueryAsync<BuildStepEventRow>(
            "SELECT " + EventCols + @" FROM build_step_events
             WHERE phase IN ('start','end','fail')
             ORDER BY ts ASC, id ASC");
        return AgentHQ.Infrastructure.Services.BuildStartPairing.OpenStarts(rows.ToList());
    }

    public async Task ResolveFingerprintAsync(string fingerprint, long now)
    {
        await using var conn = await _db.OpenAsync();
        await conn.ExecuteAsync(
            "UPDATE build_problems SET resolved_at = @NowMs WHERE fingerprint = @fingerprint AND resolved_at IS NULL",
            new { NowMs = now, fingerprint });
    }

    public async Task<IReadOnlyList<long>> SuccessfulDurationsAsync(string step, int take)
    {
        await using var conn = await _db.OpenAsync();
        var rows = await conn.QueryAsync<long>(
            """
            SELECT duration_ms FROM build_step_events
            WHERE step = @step AND phase = 'end' AND skipped = 0 AND duration_ms IS NOT NULL
            ORDER BY ts DESC, id DESC LIMIT @take
            """,
            new { step, take });
        return rows.ToList();
    }

    public async Task<int> CountEventsForStepAsync(string step)
    {
        await using var conn = await _db.OpenAsync();
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM build_step_events WHERE step = @step", new { step });
    }

    public async Task PruneEventsAsync(long olderThanMs, int keepPerStep)
    {
        await using var conn = await _db.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM build_step_events WHERE ts < @olderThanMs", new { olderThanMs });
        var steps = (await conn.QueryAsync<string>("SELECT DISTINCT step FROM build_step_events")).ToList();
        foreach (var step in steps)
        {
            await conn.ExecuteAsync(
                """
                DELETE FROM build_step_events WHERE step = @step AND id NOT IN (
                  SELECT id FROM (
                    SELECT id FROM build_step_events WHERE step = @step
                    ORDER BY ts DESC, id DESC LIMIT @keepPerStep
                  ) keep)
                """,
                new { step, keepPerStep });
        }
    }

    public async Task<IReadOnlyList<BuildSessionActivityRow>> ListSessionActivitySinceAsync(long sinceMs)
    {
        await using var conn = await _db.OpenAsync();
        var rows = await conn.QueryAsync<BuildSessionActivityRow>(
            """
            SELECT session AS Session, MAX(ts) AS LastTs FROM build_step_events
            WHERE ts >= @sinceMs AND session IS NOT NULL AND session <> ''
            GROUP BY session
            """,
            new { sinceMs });
        return rows.ToList();
    }

    public async Task<bool> UpsertProblemAsync(string fingerprint, string title, string detail, long now)
    {
        await using var conn = await _db.OpenAsync();
        // Same contract as the SQLite store: emit only for a newly opened/re-opened problem
        // or a title change. NULL = no existing row.
        var change = await conn.ExecuteScalarAsync<int?>(
            """
            SELECT CASE WHEN resolved_at IS NOT NULL OR title <> @title THEN 1 ELSE 0 END
            FROM build_problems WHERE fingerprint = @fingerprint
            """,
            new { fingerprint, title });
        await conn.ExecuteAsync(
            """
            INSERT INTO build_problems (fingerprint, title, detail, seen, first_seen, last_seen, resolved_at)
            VALUES (@fingerprint, @title, @detail, 1, @now, @now, NULL)
            ON CONFLICT(fingerprint) DO UPDATE SET
              title = excluded.title,
              detail = excluded.detail,
              seen = build_problems.seen + 1,
              last_seen = excluded.last_seen,
              resolved_at = NULL
            """,
            new { fingerprint, title, detail, now });
        return change is null or 1;
    }

    public async Task ResolveMissingAsync(IReadOnlyCollection<string> liveFingerprints, long now)
    {
        await using var conn = await _db.OpenAsync();
        var open = (await conn.QueryAsync<string>(
            "SELECT fingerprint FROM build_problems WHERE resolved_at IS NULL")).ToList();
        foreach (var fp in open)
        {
            if (liveFingerprints.Contains(fp)) continue;
            await conn.ExecuteAsync(
                "UPDATE build_problems SET resolved_at = @now WHERE fingerprint = @fp AND resolved_at IS NULL",
                new { now, fp });
        }
    }

    public async Task<IReadOnlyList<BuildProblemRow>> ListProblemsAsync(bool openOnly)
    {
        await using var conn = await _db.OpenAsync();
        var sql = "SELECT " + ProblemCols + " FROM build_problems";
        if (openOnly) sql += " WHERE resolved_at IS NULL";
        sql += " ORDER BY last_seen DESC";
        return (await conn.QueryAsync<BuildProblemRow>(sql)).ToList();
    }

    public async Task PruneResolvedProblemsAsync(long olderThanMs)
    {
        await using var conn = await _db.OpenAsync();
        await conn.ExecuteAsync(
            "DELETE FROM build_problems WHERE resolved_at IS NOT NULL AND resolved_at < @olderThanMs",
            new { olderThanMs });
    }

    public async Task SetMetaAsync(string key, string value)
    {
        await using var conn = await _db.OpenAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO build_meta (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """,
            new { key, value });
    }

    public async Task<string?> GetMetaAsync(string key)
    {
        await using var conn = await _db.OpenAsync();
        return await conn.ExecuteScalarAsync<string?>(
            "SELECT value FROM build_meta WHERE key = @key", new { key });
    }

    public async Task<(int Events, int Problems, int OpenProblems)> CountsAsync()
    {
        await using var conn = await _db.OpenAsync();
        var events = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM build_step_events");
        var problems = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM build_problems");
        var open = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM build_problems WHERE resolved_at IS NULL");
        return (events, problems, open);
    }
}
