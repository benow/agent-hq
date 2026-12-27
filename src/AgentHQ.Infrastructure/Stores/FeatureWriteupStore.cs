using Dapper;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>SQLite feature write-up store. Column aliases keep Dapper bound to the row model.</summary>
public sealed class FeatureWriteupStore : IFeatureWriteupStore
{
    private readonly AgentHqDb _db;
    public FeatureWriteupStore(AgentHqDb db) => _db = db;

    internal const string Cols = """
        id AS Id, title AS Title, body AS Body, audience AS Audience, video_key AS VideoKey,
        video_bytes AS VideoBytes, video_content_type AS VideoContentType, recorded_at AS RecordedAt,
        published_at AS PublishedAt, notified_at AS NotifiedAt, created_by AS CreatedBy,
        plan_id AS PlanId, how_to_view AS HowToView
        """;

    public async Task InsertAsync(FeatureWriteupRow row)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            """
            INSERT INTO feature_writeups (id, title, body, audience, recorded_at, created_by, plan_id, how_to_view)
            VALUES (@Id, @Title, @Body, @Audience, @RecordedAt, @CreatedBy, @PlanId, @HowToView)
            """, row);
    }

    public async Task<FeatureWriteupRow?> GetAsync(string id)
    {
        await using var conn = _db.Open();
        return await conn.QuerySingleOrDefaultAsync<FeatureWriteupRow>(
            "SELECT " + Cols + " FROM feature_writeups WHERE id = @id", new { id });
    }

    public async Task UpdateVideoAsync(string id, string videoKey, long bytes, string contentType)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            """
            UPDATE feature_writeups
            SET video_key = @videoKey, video_bytes = @bytes, video_content_type = @contentType
            WHERE id = @id
            """, new { id, videoKey, bytes, contentType });
    }

    public async Task SetPublishedAsync(string id, long publishedAt)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE feature_writeups SET published_at = @publishedAt WHERE id = @id",
            new { id, publishedAt });
    }

    public async Task SetNotifiedAsync(string id, long notifiedAt)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE feature_writeups SET notified_at = @notifiedAt WHERE id = @id",
            new { id, notifiedAt });
    }

    public async Task<IReadOnlyList<FeatureWriteupRow>> ListPublishedAsync()
    {
        await using var conn = _db.Open();
        var rows = await conn.QueryAsync<FeatureWriteupRow>(
            "SELECT " + Cols + " FROM feature_writeups WHERE published_at IS NOT NULL ORDER BY published_at DESC");
        return rows.ToList();
    }

    public async Task MarkSeenAsync(string username, string writeupId, long seenAt)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            """
            INSERT INTO feature_writeup_seen (username, writeup_id, seen_at)
            VALUES (@username, @writeupId, @seenAt)
            ON CONFLICT(username, writeup_id) DO UPDATE SET seen_at = excluded.seen_at
            """, new { username, writeupId, seenAt });
    }

    public async Task<bool> IsSeenAsync(string username, string writeupId)
    {
        await using var conn = _db.Open();
        var n = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(1) FROM feature_writeup_seen WHERE username = @username AND writeup_id = @writeupId",
            new { username, writeupId });
        return n > 0;
    }

    public async Task<IReadOnlyList<string>> ListSeenIdsAsync(string username)
    {
        await using var conn = _db.Open();
        var rows = await conn.QueryAsync<string>(
            "SELECT writeup_id FROM feature_writeup_seen WHERE username = @username",
            new { username });
        return rows.ToList();
    }

    public async Task SetMetaAsync(string key, string value)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            """
            INSERT INTO feature_writeup_meta (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """, new { key, value });
    }

    public async Task<string?> GetMetaAsync(string key)
    {
        await using var conn = _db.Open();
        return await conn.ExecuteScalarAsync<string?>(
            "SELECT value FROM feature_writeup_meta WHERE key = @key", new { key });
    }

    public async Task ClearVideoAsync(string id)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE feature_writeups SET video_key = NULL, video_bytes = NULL, video_content_type = NULL WHERE id = @id",
            new { id });
    }
    public async Task<IReadOnlyList<FeatureWriteupRow>> ListByPlanAsync(string planId)
    {
        await using var conn = _db.Open();
        var rows = await conn.QueryAsync<FeatureWriteupRow>(
            "SELECT " + Cols + " FROM feature_writeups WHERE plan_id = @planId ORDER BY recorded_at DESC",
            new { planId });
        return rows.ToList();
    }

    public async Task<IReadOnlyList<FeatureWriteupRow>> ListUnlinkedAsync()
    {
        await using var conn = _db.Open();
        var rows = await conn.QueryAsync<FeatureWriteupRow>(
            "SELECT " + Cols + " FROM feature_writeups WHERE plan_id IS NULL OR plan_id = '' ORDER BY recorded_at");
        return rows.ToList();
    }

    public async Task<bool> SetPlanLinkIfEmptyAsync(string id, string planId)
    {
        await using var conn = _db.Open();
        var updated = await conn.ExecuteAsync(
            "UPDATE feature_writeups SET plan_id = @planId WHERE id = @id AND (plan_id IS NULL OR plan_id = '')",
            new { id, planId });
        return updated > 0;
    }

    public async Task UpdateLinkAsync(string id, string? planId, string? howToView)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            "UPDATE feature_writeups SET plan_id = @planId, how_to_view = @howToView WHERE id = @id",
            new { id, planId, howToView });
    }
}
