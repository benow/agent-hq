using AgentHQ.Models;
using Dapper;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>
/// The Phase 2 spoke-local cache of record (§D.1): one envelope row per current engine plan
/// and one run-metadata row per repository. SQLite-only by contract — a future PG spoke needs
/// its own twin tables and its own schema migration.
/// </summary>
public interface IPlanProjectionStore
{
    Task<IReadOnlyList<PlanProjectionCacheRow>> LoadAsync(string repositoryId, CancellationToken ct = default);
    Task<PlanProjectionRunRow?> GetRunAsync(string repositoryId, CancellationToken ct = default);
    /// <summary>Atomically replace the repository's cached rows (removing plans no longer
    /// returned) and upsert the run metadata. A successful engine run is observation evidence,
    /// including a stale/no-fetch observation; whole-run failures use <see cref="SaveRunAsync"/>
    /// and never touch the last-good rows.</summary>
    Task ReplaceAsync(string repositoryId, IReadOnlyList<PlanProjectionCacheRow> rows,
        PlanProjectionRunRow run, CancellationToken ct = default);
    /// <summary>Update only the run metadata (whole-run failure path); cached rows stay intact.</summary>
    Task SaveRunAsync(PlanProjectionRunRow run, CancellationToken ct = default);
}

public sealed class PlanProjectionStore : IPlanProjectionStore
{
    private readonly AgentHqDb _db;

    public PlanProjectionStore(AgentHqDb db) => _db = db;

    public async Task<IReadOnlyList<PlanProjectionCacheRow>> LoadAsync(string repositoryId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = _db.Open();
        return (await conn.QueryAsync<PlanProjectionCacheRow>(
            """
            SELECT repository_id AS RepositoryId, plan_id AS PlanId, plan_file AS PlanFile,
                   projection_json AS ProjectionJson, updated_at AS UpdatedAt
            FROM plan_projection WHERE repository_id = @RepositoryId ORDER BY plan_id
            """, new { RepositoryId = repositoryId })).ToList();
    }

    public async Task<PlanProjectionRunRow?> GetRunAsync(string repositoryId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = _db.Open();
        return await conn.QuerySingleOrDefaultAsync<PlanProjectionRunRow>(
            """
            SELECT repository_id AS RepositoryId, contract_version AS ContractVersion,
                   last_attempt_at AS LastAttemptAt, last_success_at AS LastSuccessAt,
                   last_engine_head AS LastEngineHead, last_fetch_state AS LastFetchState,
                   last_ok AS LastOk, last_error AS LastError, updated_at AS UpdatedAt
            FROM plan_projection_run WHERE repository_id = @RepositoryId
            """, new { RepositoryId = repositoryId });
    }

    public async Task ReplaceAsync(string repositoryId, IReadOnlyList<PlanProjectionCacheRow> rows,
        PlanProjectionRunRow run, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = _db.Open();
        await using var tx = conn.BeginTransaction();
        // One transaction: delete the old repo set and insert the new one. This is also the
        // prune path — a plan no longer returned by the engine disappears rather than lingering.
        await conn.ExecuteAsync("DELETE FROM plan_projection WHERE repository_id = @RepositoryId",
            new { RepositoryId = repositoryId }, tx);
        foreach (var row in rows)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO plan_projection
                    (repository_id, plan_id, plan_file, projection_json, updated_at)
                VALUES (@RepositoryId, @PlanId, @PlanFile, @ProjectionJson, @UpdatedAt)
                """,
                new
                {
                    RepositoryId = repositoryId, row.PlanId, row.PlanFile, row.ProjectionJson, row.UpdatedAt
                }, tx);
        }
        await UpsertRunAsync(conn, tx, run);
        tx.Commit();
    }

    public async Task SaveRunAsync(PlanProjectionRunRow run, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = _db.Open();
        await UpsertRunAsync(conn, null, run);
    }

    private static Task UpsertRunAsync(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction? tx, PlanProjectionRunRow run) =>
        conn.ExecuteAsync(
            """
            INSERT INTO plan_projection_run
                (repository_id, contract_version, last_attempt_at, last_success_at, last_engine_head,
                 last_fetch_state, last_ok, last_error, updated_at)
            VALUES (@RepositoryId, @ContractVersion, @LastAttemptAt, @LastSuccessAt, @LastEngineHead,
                    @LastFetchState, @LastOk, @LastError, @UpdatedAt)
            ON CONFLICT(repository_id) DO UPDATE SET
                contract_version = excluded.contract_version,
                last_attempt_at = excluded.last_attempt_at,
                last_success_at = excluded.last_success_at,
                last_engine_head = excluded.last_engine_head,
                last_fetch_state = excluded.last_fetch_state,
                last_ok = excluded.last_ok,
                last_error = excluded.last_error,
                updated_at = excluded.updated_at
            """, run, tx);
}
