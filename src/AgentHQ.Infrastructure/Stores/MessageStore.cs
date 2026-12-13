using Dapper;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>SQLite implementation (the hub runs PostgreSQL behind the same interface —
/// see MessageStorePg). Parameter names are case-sensitive; column aliases in
/// Columns.PlanMessage.</summary>
public sealed class MessageStore : IMessageStore
{
    private readonly AgentHqDb _db;

    public MessageStore(AgentHqDb db) => _db = db;

    public async Task<PlanMessageRow> InsertAsync(PlanMessageRow row)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            """
            INSERT INTO plan_messages (id, plan_id, repository_id, author_type, author,
            body, created_at) VALUES (@Id, @PlanId, @RepositoryId, @AuthorType, @Author,
            @Body, @CreatedAt)
            """, row);
        return row;
    }

    public async Task<IReadOnlyList<PlanMessageRow>> ForPlanAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanMessageRow>(
            "SELECT " + Columns.PlanMessage + " FROM plan_messages WHERE plan_id = @planId ORDER BY created_at",
            new { planId })).ToList();
    }

    public async Task<IReadOnlyList<PlanMessageRow>> PendingForRepositoryAsync(string repositoryId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanMessageRow>(
            "SELECT " + Columns.PlanMessage + " FROM plan_messages " +
            "WHERE repository_id = @repositoryId AND delivered_at IS NULL ORDER BY created_at",
            new { repositoryId })).ToList();
    }

    public async Task<bool> MarkDeliveredAsync(string messageId, string via)
    {
        await using var conn = _db.Open();
        var n = await conn.ExecuteAsync(
            "UPDATE plan_messages SET delivered_at = @at, delivered_via = @via " +
            "WHERE id = @id AND delivered_at IS NULL",
            new { at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), via, id = messageId });
        return n > 0;
    }

    public async Task<bool> MarkRepliedAsync(string messageId, DateTimeOffset at)
    {
        await using var conn = _db.Open();
        var n = await conn.ExecuteAsync(
            "UPDATE plan_messages SET replied_at = @at WHERE id = @id AND replied_at IS NULL",
            new { at = at.ToUnixTimeMilliseconds(), id = messageId });
        return n > 0;
    }

    public async Task<IReadOnlyList<PlanMessageRow>> ThreadForPlanAsync(string planId)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanMessageRow>(
            "SELECT " + Columns.PlanMessage + " FROM plan_messages WHERE plan_id = @planId ORDER BY created_at",
            new { planId })).ToList();
    }
}
